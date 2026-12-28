using System.Globalization;
using System.Text.RegularExpressions;
using Biktal.WebMVC.Models;

namespace Biktal.WebMVC.Services;

public sealed record DebitPosSaleRef(
    Guid Id,
    string SaleNumber,
    DateTimeOffset CompletedAtUtc,
    decimal DebitAmount);

public sealed record DebitScheduleRef(
    int Sequence,
    DateOnly DueDate,
    decimal AmountDue);

public sealed record DebitPaymentRef(
    DateTimeOffset ReceivedAtUtc,
    decimal Amount,
    string Method,
    string? Notes);

public sealed class DebitStatementResult
{
    public string? UserNotes { get; init; }

    public decimal DiscountAmount { get; init; }

    public decimal OpenedAmount { get; init; }

    public decimal LaterChargesAmount { get; init; }

    public int LaterChargeCount { get; init; }

    public IReadOnlyList<DebitHistoryRowViewModel> History { get; init; } =
        Array.Empty<DebitHistoryRowViewModel>();
}

public static class DebitStatement
{
    private static readonly CultureInfo Money = CultureInfo.GetCultureInfo("en-US");
    private static readonly Regex DebitLinesTag = new(
        @"\s*·?\s*\[debit-lines:[^\]]+\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DiscountPattern = new(
        @"Discount:\s*\$?\s*([0-9]+(?:\.[0-9]{1,2})?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PosSalePattern = new(
        @"(?:Debit from POS sale|POS sale)\s+(POS-\d{8}-\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RepairPattern = new(
        @"Debit from repair\s+(RT-\d{8}-\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SourceLinePattern = new(
        @"(?:Debit from POS sale|POS sale)\s+(?<pos>POS-\d{8}-\d+)|Debit from repair\s+(?<repair>RT-\d{8}-\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static DebitNotes ParseNotes(string? notes, string? description)
    {
        var cleaned = DebitLinesTag.Replace(notes ?? string.Empty, string.Empty).Trim();
        var saleNumbers = new List<string>();
        foreach (Match match in PosSalePattern.Matches(cleaned))
            AddSaleNumber(saleNumbers, match.Groups[1].Value);

        if (!string.IsNullOrWhiteSpace(description))
        {
            foreach (Match match in PosSalePattern.Matches(description))
                AddSaleNumber(saleNumbers, match.Groups[1].Value);
        }

        decimal discount = 0m;
        var discountMatch = DiscountPattern.Match(cleaned);
        if (discountMatch.Success)
            decimal.TryParse(discountMatch.Groups[1].Value, NumberStyles.Number, Money, out discount);

        var sources = new List<DebitSourceRef>();
        foreach (Match match in SourceLinePattern.Matches(cleaned))
        {
            if (match.Groups["pos"].Success)
                sources.Add(new DebitSourceRef(match.Groups["pos"].Value, null));
            else if (match.Groups["repair"].Success)
                sources.Add(new DebitSourceRef(null, match.Groups["repair"].Value));
        }

        var leftover = DiscountPattern.Replace(cleaned, string.Empty);
        leftover = PosSalePattern.Replace(leftover, string.Empty);
        leftover = RepairPattern.Replace(leftover, string.Empty);
        leftover = leftover.Replace("·", "\n", StringComparison.Ordinal);
        var userNotes = string.Join(
            " ",
            leftover
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => line.Length > 0));

        return new DebitNotes(
            string.IsNullOrWhiteSpace(userNotes) ? null : userNotes,
            RoundMoney(discount),
            saleNumbers,
            sources);
    }

    public static DebitStatementResult Build(
        DateTimeOffset openedAtUtc,
        string description,
        string? notes,
        decimal totalAmount,
        Guid? linkedPosSaleId,
        IReadOnlyList<DebitScheduleRef> schedule,
        IReadOnlyList<DebitPaymentRef> payments,
        IReadOnlyList<DebitPosSaleRef> posSales)
    {
        var parsed = ParseNotes(notes, description);
        var salesByNumber = posSales
            .Where(s => !string.IsNullOrWhiteSpace(s.SaleNumber))
            .GroupBy(s => s.SaleNumber, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var salesById = posSales
            .GroupBy(s => s.Id)
            .ToDictionary(g => g.Key, g => g.First());

        var orderedSchedule = schedule.OrderBy(s => s.Sequence).ToList();
        var charges = BuildCharges(
            openedAtUtc,
            description,
            totalAmount,
            linkedPosSaleId,
            parsed,
            orderedSchedule,
            salesByNumber,
            salesById);

        var events = new List<DebitHistoryRowViewModel>();
        foreach (var charge in charges)
            events.Add(charge);

        if (parsed.DiscountAmount > 0m)
        {
            var discountAt = charges.Count > 0 ? charges[0].OccurredAtUtc : openedAtUtc;
            events.Add(new DebitHistoryRowViewModel
            {
                OccurredAtUtc = discountAt,
                Kind = DebitHistoryKind.Discount,
                Title = "Discount",
                Detail = "Applied when this debit was opened",
                ChargeAmount = -parsed.DiscountAmount,
                SortOrder = 1
            });
        }

        foreach (var payment in payments.OrderBy(p => p.ReceivedAtUtc))
        {
            events.Add(new DebitHistoryRowViewModel
            {
                OccurredAtUtc = payment.ReceivedAtUtc,
                Kind = DebitHistoryKind.Payment,
                Title = "Payment",
                Detail = string.IsNullOrWhiteSpace(payment.Notes)
                    ? payment.Method
                    : $"{payment.Method} · {payment.Notes.Trim()}",
                Method = payment.Method,
                PaymentAmount = payment.Amount,
                SortOrder = 3
            });
        }

        var chronological = events
            .OrderBy(e => e.OccurredAtUtc)
            .ThenBy(e => e.SortOrder)
            .ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        decimal running = 0m;
        foreach (var row in chronological)
        {
            running = RoundMoney(running + row.ChargeAmount - row.PaymentAmount);
            row.BalanceAfter = running;
        }

        chronological.Reverse();

        var laterCharges = charges.Skip(1).ToList();
        var openedAmount = charges.Count > 0
            ? charges[0].ChargeAmount
            : RoundMoney(totalAmount + parsed.DiscountAmount);

        return new DebitStatementResult
        {
            UserNotes = parsed.UserNotes,
            DiscountAmount = parsed.DiscountAmount,
            OpenedAmount = openedAmount,
            LaterChargesAmount = laterCharges.Sum(c => c.ChargeAmount),
            LaterChargeCount = laterCharges.Count,
            History = chronological
        };
    }

    private static List<DebitHistoryRowViewModel> BuildCharges(
        DateTimeOffset openedAtUtc,
        string description,
        decimal totalAmount,
        Guid? linkedPosSaleId,
        DebitNotes parsed,
        IReadOnlyList<DebitScheduleRef> schedule,
        IReadOnlyDictionary<string, DebitPosSaleRef> salesByNumber,
        IReadOnlyDictionary<Guid, DebitPosSaleRef> salesById)
    {
        var saleQueue = new List<DebitPosSaleRef>();
        foreach (var number in parsed.PosSaleNumbers)
        {
            if (salesByNumber.TryGetValue(number, out var sale))
                saleQueue.Add(sale);
        }

        if (linkedPosSaleId is { } linkedId &&
            salesById.TryGetValue(linkedId, out var linkedSale) &&
            saleQueue.All(s => s.Id != linkedSale.Id))
        {
            saleQueue.Insert(0, linkedSale);
        }

        var openedFromPos = IsPosOrigin(description, parsed, saleQueue, schedule);
        var charges = new List<DebitHistoryRowViewModel>();
        var usedSaleIds = new HashSet<Guid>();
        var scheduleIndex = 0;
        var repairQueue = parsed.Sources
            .Where(s => !string.IsNullOrWhiteSpace(s.RepairTicketNumber))
            .Select(s => s.RepairTicketNumber!)
            .ToList();
        var sourceQueue = parsed.Sources.ToList();

        if (openedFromPos && saleQueue.Count > 0)
        {
            var openingSale = saleQueue[0];
            usedSaleIds.Add(openingSale.Id);
            var amount = FirstPositive(
                openingSale.DebitAmount,
                schedule.Count > 0 ? schedule[0].AmountDue : 0m,
                totalAmount);
            charges.Add(PosCharge(openingSale, amount, sortOrder: 0));
            scheduleIndex = schedule.Count > 0 ? 1 : 0;
            saleQueue.RemoveAt(0);
            if (sourceQueue.Count > 0 && sourceQueue[0].PosSaleNumber is not null)
                sourceQueue.RemoveAt(0);
        }
        else if (sourceQueue.Count > 0
                 && sourceQueue[0].RepairTicketNumber is string openingRepair
                 && description.StartsWith("Repair " + openingRepair, StringComparison.OrdinalIgnoreCase))
        {
            var netOpened = schedule.Count > 0
                ? schedule[0].AmountDue
                : RoundMoney(Math.Max(0m, totalAmount));
            charges.Add(RepairCharge(openingRepair, openedAtUtc, netOpened, sortOrder: 0));
            scheduleIndex = schedule.Count > 0 ? 1 : 0;
            sourceQueue.RemoveAt(0);
            repairQueue.RemoveAt(0);
        }
        else
        {
            var netOpened = schedule.Count > 0
                ? schedule[0].AmountDue
                : RoundMoney(Math.Max(0m, totalAmount));
            var openedAmount = parsed.DiscountAmount > 0m
                ? RoundMoney(netOpened + parsed.DiscountAmount)
                : netOpened;
            charges.Add(new DebitHistoryRowViewModel
            {
                OccurredAtUtc = openedAtUtc,
                Kind = DebitHistoryKind.Charge,
                Title = "Debit opened",
                Detail = OpeningDetail(description, parsed.UserNotes),
                ChargeAmount = openedAmount,
                SortOrder = 0
            });
            scheduleIndex = schedule.Count > 0 ? 1 : 0;
        }

        while (scheduleIndex < schedule.Count || saleQueue.Count > 0 || repairQueue.Count > 0)
        {
            var nextSource = sourceQueue.Count > 0 ? sourceQueue[0] : null;
            if (nextSource?.RepairTicketNumber is string nextRepair)
            {
                sourceQueue.RemoveAt(0);
                repairQueue.RemoveAt(0);
                DebitScheduleRef? repairSchedule = scheduleIndex < schedule.Count
                    ? schedule[scheduleIndex]
                    : null;
                charges.Add(RepairCharge(
                    nextRepair,
                    ChargeOccurredAt(repairSchedule, openedAtUtc),
                    repairSchedule?.AmountDue ?? 0m,
                    sortOrder: 20 + (repairSchedule?.Sequence ?? 0)));
                if (repairSchedule is not null)
                    scheduleIndex++;
                continue;
            }

            if (nextSource?.PosSaleNumber is not null)
                sourceQueue.RemoveAt(0);

            var nextSale = saleQueue.FirstOrDefault(s => !usedSaleIds.Contains(s.Id));
            DebitScheduleRef? nextSchedule = scheduleIndex < schedule.Count
                ? schedule[scheduleIndex]
                : null;

            if (nextSale is not null &&
                (nextSchedule is null || AmountsMatch(nextSale.DebitAmount, nextSchedule.AmountDue) || nextSale.DebitAmount <= 0m))
            {
                usedSaleIds.Add(nextSale.Id);
                saleQueue.Remove(nextSale);
                var amount = FirstPositive(nextSale.DebitAmount, nextSchedule?.AmountDue ?? 0m);
                charges.Add(PosCharge(nextSale, amount, sortOrder: 20 + (nextSchedule?.Sequence ?? 0)));
                if (nextSchedule is not null)
                    scheduleIndex++;
                continue;
            }

            if (nextSchedule is not null)
            {
                charges.Add(new DebitHistoryRowViewModel
                {
                    OccurredAtUtc = ChargeOccurredAt(nextSchedule, openedAtUtc),
                    Kind = DebitHistoryKind.Charge,
                    Title = "Debit added",
                    Detail = $"Charge {nextSchedule.Sequence}",
                    ChargeAmount = nextSchedule.AmountDue,
                    SortOrder = 20 + nextSchedule.Sequence
                });
                scheduleIndex++;
                continue;
            }

            if (nextSale is not null)
            {
                usedSaleIds.Add(nextSale.Id);
                saleQueue.Remove(nextSale);
                charges.Add(PosCharge(nextSale, FirstPositive(nextSale.DebitAmount), sortOrder: 40));
            }
        }

        if (charges.Count == 1 && charges[0].ChargeAmount <= 0m && totalAmount > 0m)
            charges[0].ChargeAmount = totalAmount;

        return charges;
    }

    private static bool IsPosOrigin(
        string description,
        DebitNotes parsed,
        IReadOnlyList<DebitPosSaleRef> saleQueue,
        IReadOnlyList<DebitScheduleRef> schedule)
    {
        if (saleQueue.Count == 0)
            return false;

        var firstSale = saleQueue[0];
        var descriptionLooksLikePos = description.StartsWith("POS sale ", StringComparison.OrdinalIgnoreCase)
            || description.StartsWith("POS debit", StringComparison.OrdinalIgnoreCase);
        var notesStartWithPos = parsed.PosSaleNumbers.Count > 0
            && string.Equals(parsed.PosSaleNumbers[0], firstSale.SaleNumber, StringComparison.OrdinalIgnoreCase)
            && parsed.DiscountAmount <= 0m
            && string.IsNullOrWhiteSpace(parsed.UserNotes);

        if (!descriptionLooksLikePos && !notesStartWithPos)
            return false;

        if (schedule.Count == 0)
            return true;

        return firstSale.DebitAmount <= 0m || AmountsMatch(firstSale.DebitAmount, schedule[0].AmountDue);
    }

    private static DebitHistoryRowViewModel RepairCharge(
        string ticketNumber,
        DateTimeOffset occurredAtUtc,
        decimal amount,
        int sortOrder) =>
        new()
        {
            OccurredAtUtc = occurredAtUtc,
            Kind = DebitHistoryKind.Charge,
            Title = "Repair",
            Detail = ticketNumber,
            ChargeAmount = RoundMoney(amount),
            SortOrder = sortOrder
        };

    private static DebitHistoryRowViewModel PosCharge(DebitPosSaleRef sale, decimal amount, int sortOrder) =>
        new()
        {
            OccurredAtUtc = sale.CompletedAtUtc,
            Kind = DebitHistoryKind.Charge,
            Title = "POS sale",
            Detail = sale.SaleNumber,
            SaleNumber = sale.SaleNumber,
            ChargeAmount = amount,
            SortOrder = sortOrder
        };

    private static string? OpeningDetail(string description, string? userNotes)
    {
        if (!string.IsNullOrWhiteSpace(userNotes))
            return userNotes;
        if (string.IsNullOrWhiteSpace(description))
            return null;
        if (string.Equals(description.Trim(), "Customer debit", StringComparison.OrdinalIgnoreCase))
            return null;
        if (description.StartsWith("POS sale ", StringComparison.OrdinalIgnoreCase))
            return null;
        return description.Trim();
    }

    private static DateTimeOffset ChargeOccurredAt(DebitScheduleRef? schedule, DateTimeOffset openedAtUtc)
    {
        if (schedule is null)
            return openedAtUtc;

        var fromDueDate = DateFromDueDate(schedule.DueDate, openedAtUtc);
        return fromDueDate < openedAtUtc ? openedAtUtc : fromDueDate;
    }

    private static DateTimeOffset DateFromDueDate(DateOnly dueDate, DateTimeOffset fallback)
    {
        var local = dueDate.ToDateTime(TimeOnly.MinValue);
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        try
        {
            return new DateTimeOffset(unspecified, TimeZoneInfo.Local.GetUtcOffset(unspecified));
        }
        catch (ArgumentException)
        {
            return fallback;
        }
    }

    private static void AddSaleNumber(List<string> saleNumbers, string saleNumber)
    {
        if (saleNumbers.Any(s => string.Equals(s, saleNumber, StringComparison.OrdinalIgnoreCase)))
            return;
        saleNumbers.Add(saleNumber);
    }

    private static bool AmountsMatch(decimal left, decimal right) =>
        Math.Abs(RoundMoney(left) - RoundMoney(right)) <= 0.009m;

    private static decimal FirstPositive(params decimal[] values)
    {
        foreach (var value in values)
        {
            if (value > 0m)
                return RoundMoney(value);
        }

        return 0m;
    }

    private static decimal RoundMoney(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero);
}

public sealed record DebitSourceRef(string? PosSaleNumber, string? RepairTicketNumber);

public sealed record DebitNotes(
    string? UserNotes,
    decimal DiscountAmount,
    IReadOnlyList<string> PosSaleNumbers,
    IReadOnlyList<DebitSourceRef> Sources);
