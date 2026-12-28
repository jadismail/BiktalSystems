using Biktal.Domain.Crm;
using Biktal.Infrastructure.Persistence;
using Biktal.WebMVC.Models;
using Microsoft.EntityFrameworkCore;

namespace Biktal.WebMVC.Services;

/// <summary>
/// Builds the customer-facing debit account statement for the current open
/// account: settled and cancelled plans stay off the printed totals and history.
/// </summary>
public sealed class DebitAccountStatementService
{
    private readonly ApplicationDbContext _db;

    public DebitAccountStatementService(ApplicationDbContext db)
    {
        _db = db;
    }

    public async Task<DebitAccountStatementViewModel?> BuildAsync(
        Guid customerId,
        CancellationToken cancellationToken = default)
    {
        var customer = await _db.CrmCustomers.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == customerId, cancellationToken);
        if (customer is null)
            return null;

        var settings = await _db.TenantSettings.AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);

        var plans = await _db.CustomerInstallmentPlans.AsNoTracking()
            .AsSplitQuery()
            .Include(p => p.Schedule)
            .Include(p => p.Payments)
            .Where(p => p.CrmCustomerId == customerId
                        && (p.Status == InstallmentPlanStatus.Active
                            || p.Status == InstallmentPlanStatus.Defaulted)
                        && p.TotalAmount - p.AmountPaid > 0.009m)
            .OrderBy(p => p.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        var saleNumbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var linkedSaleIds = new HashSet<Guid>();
        foreach (var plan in plans)
        {
            foreach (var number in DebitStatement.ParseNotes(plan.Notes, plan.Description).PosSaleNumbers)
                saleNumbers.Add(number);
            if (plan.PosSaleId is { } saleId)
                linkedSaleIds.Add(saleId);
        }

        var posSales = saleNumbers.Count == 0 && linkedSaleIds.Count == 0
            ? []
            : await _db.PosSales.AsNoTracking()
                .Include(s => s.Payments)
                .Where(s => saleNumbers.Contains(s.SaleNumber) || linkedSaleIds.Contains(s.Id))
                .ToListAsync(cancellationToken);

        var saleIds = posSales.Select(s => s.Id).ToList();
        var saleLines = saleIds.Count == 0
            ? []
            : await _db.PosSaleLines.AsNoTracking()
                .Where(l => saleIds.Contains(l.PosSaleId))
                .OrderBy(l => l.SortOrder)
                .Select(l => new SaleLineRef(l.PosSaleId, l.ProductName, l.Quantity, l.LineTotal))
                .ToListAsync(cancellationToken);

        var tickets = await _db.RepairTickets.AsNoTracking()
            .Select(t => new RepairTicketRef(t.TicketNumber, t.DeviceSummary, t.IssueDescription))
            .ToListAsync(cancellationToken);
        var ticketsByNumber = tickets
            .Where(t => !string.IsNullOrWhiteSpace(t.TicketNumber))
            .GroupBy(t => t.TicketNumber, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var salesByNumber = posSales
            .Where(s => !string.IsNullOrWhiteSpace(s.SaleNumber))
            .GroupBy(s => s.SaleNumber, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => new PosSaleInfo(g.First().Id, g.First().SaleNumber, g.First().TotalAmount),
                StringComparer.OrdinalIgnoreCase);
        var linesBySale = saleLines
            .GroupBy(l => l.PosSaleId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var entries = new List<LedgerEntry>();
        foreach (var plan in plans)
        {
            var planSaleNumbers = DebitStatement.ParseNotes(plan.Notes, plan.Description).PosSaleNumbers;
            var planSales = posSales
                .Where(s => planSaleNumbers.Contains(s.SaleNumber, StringComparer.OrdinalIgnoreCase)
                            || (plan.PosSaleId != null && s.Id == plan.PosSaleId))
                .ToList();

            var statement = DebitStatement.Build(
                plan.CreatedAtUtc,
                plan.Description,
                plan.Notes,
                plan.TotalAmount,
                plan.PosSaleId,
                plan.Schedule
                    .Select(s => new DebitScheduleRef(s.Sequence, s.DueDate, s.AmountDue))
                    .ToList(),
                plan.Payments
                    .Select(p => new DebitPaymentRef(p.ReceivedAtUtc, p.Amount, p.Method, p.Notes))
                    .ToList(),
                planSales
                    .Select(s => new DebitPosSaleRef(
                        s.Id,
                        s.SaleNumber,
                        s.CompletedAtUtc,
                        s.Payments
                            .Where(p => string.Equals(p.Method, "Debit", StringComparison.OrdinalIgnoreCase))
                            .Sum(p => p.Amount)))
                    .ToList());

            foreach (var row in statement.History)
            {
                entries.Add(new LedgerEntry(
                    row,
                    plan.PlanNumber,
                    plan.CreatedAtUtc,
                    Describe(row, salesByNumber, linesBySale, ticketsByNumber)));
            }
        }

        var ordered = entries
            .OrderBy(e => e.Row.OccurredAtUtc)
            .ThenBy(e => e.PlanCreatedAtUtc)
            .ThenBy(e => e.Row.SortOrder)
            .ThenBy(e => e.Row.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var lines = new List<DebitAccountStatementLineViewModel>(ordered.Count);
        decimal running = 0m;
        foreach (var entry in ordered)
        {
            var signed = entry.Row.SignedAmount;
            running = RoundMoney(running + signed);

            lines.Add(new DebitAccountStatementLineViewModel
            {
                OccurredAtUtc = entry.Row.OccurredAtUtc,
                PlanNumber = entry.PlanNumber,
                Title = entry.Row.Title,
                Detail = entry.Description.Detail,
                Items = entry.Description.Items,
                Note = entry.Description.Note,
                Charge = signed > 0m ? signed : 0m,
                Credit = signed < 0m ? -signed : 0m,
                BalanceAfter = running
            });
        }

        lines.Reverse();

        var currentCharged = RoundMoney(plans.Sum(p => p.TotalAmount));
        var currentPaid = RoundMoney(plans.Sum(p => p.AmountPaid));
        var currentBalance = RoundMoney(currentCharged - currentPaid);

        return new DebitAccountStatementViewModel
        {
            CustomerId = customer.Id,
            CustomerName = customer.FullName,
            CustomerPhone = customer.Phone,
            CustomerEmail = customer.Email,
            StoreName = string.IsNullOrWhiteSpace(settings?.StoreDisplayName)
                ? "Khulasa Retail"
                : settings!.StoreDisplayName!,
            ReceiptFooter = settings?.ReceiptFooter,
            PrintedAtLocal = DateTime.Now,
            TotalCharged = currentCharged,
            TotalPaid = currentPaid,
            BalanceDue = currentBalance,
            Lines = lines,
            DebitCount = plans.Count
        };
    }

    private static LineDescription Describe(
        DebitHistoryRowViewModel row,
        IReadOnlyDictionary<string, PosSaleInfo> salesByNumber,
        IReadOnlyDictionary<Guid, List<SaleLineRef>> linesBySale,
        IReadOnlyDictionary<string, RepairTicketRef> ticketsByNumber)
    {
        if (!string.IsNullOrWhiteSpace(row.SaleNumber)
            && salesByNumber.TryGetValue(row.SaleNumber, out var sale))
        {
            var items = linesBySale.TryGetValue(sale.Id, out var saleLines)
                ? saleLines.Select(FormatItem).ToList()
                : [];
            string? note = null;
            if (sale.TotalAmount - row.ChargeAmount > 0.009m)
                note = $"Sale total {Money(sale.TotalAmount)} · {Money(row.ChargeAmount)} placed on this account";

            return new LineDescription(sale.SaleNumber, items, note);
        }

        if (string.Equals(row.Title, "Repair", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(row.Detail)
            && ticketsByNumber.TryGetValue(row.Detail, out var ticket))
        {
            var items = new List<string>();
            if (!string.IsNullOrWhiteSpace(ticket.DeviceSummary))
                items.Add(ticket.DeviceSummary.Trim());
            if (!string.IsNullOrWhiteSpace(ticket.IssueDescription))
                items.Add(ticket.IssueDescription.Trim());
            return new LineDescription(ticket.TicketNumber, items, null);
        }

        return new LineDescription(row.Detail, [], null);
    }

    private static string FormatItem(SaleLineRef line)
    {
        var name = string.IsNullOrWhiteSpace(line.ProductName) ? "Item" : line.ProductName.Trim();
        if (line.Quantity > 1m)
        {
            var qty = line.Quantity == Math.Truncate(line.Quantity)
                ? ((int)line.Quantity).ToString()
                : line.Quantity.ToString("0.##");
            return $"{qty} × {name}  {Money(line.LineTotal)}";
        }

        return $"{name}  {Money(line.LineTotal)}";
    }

    private static string Money(decimal value) =>
        value.ToString("C", System.Globalization.CultureInfo.GetCultureInfo("en-US"));

    private static decimal RoundMoney(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private sealed record LedgerEntry(
        DebitHistoryRowViewModel Row,
        string PlanNumber,
        DateTimeOffset PlanCreatedAtUtc,
        LineDescription Description);

    private sealed record LineDescription(
        string? Detail,
        IReadOnlyList<string> Items,
        string? Note);

    private sealed record SaleLineRef(
        Guid PosSaleId,
        string? ProductName,
        decimal Quantity,
        decimal LineTotal);

    private sealed record RepairTicketRef(
        string TicketNumber,
        string? DeviceSummary,
        string? IssueDescription);

    private sealed record PosSaleInfo(
        Guid Id,
        string SaleNumber,
        decimal TotalAmount);
}
