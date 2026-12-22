using System.Globalization;
using Biktal.Domain.Finance;
using Biktal.Domain.Repairs;
using Biktal.Infrastructure.Finance;
using Biktal.Infrastructure.Identity;
using Biktal.Infrastructure.Persistence;
using Biktal.WebMVC.Models;
using Biktal.WebMVC.Security;
using Biktal.WebMVC.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Biktal.WebMVC.Controllers;

[Authorize(Roles = AppRoleGroups.Cashbox)]
public sealed class AccountsController : Controller
{
    // Match Accounts / POS UI (USD). Do not use the server OS culture (e.g. PLN).
    private static readonly CultureInfo MoneyCulture = CultureInfo.GetCultureInfo("en-US");

    private readonly ApplicationDbContext _db;
    private readonly CashboxSessionService _cashbox;
    private readonly WhishSaleHistoryStore _whishSales;
    private readonly RepairTicketPaymentExtrasStore _repairPayments;
    private readonly UserManager<ApplicationUser> _userManager;

    public AccountsController(
        ApplicationDbContext db,
        CashboxSessionService cashbox,
        WhishSaleHistoryStore whishSales,
        RepairTicketPaymentExtrasStore repairPayments,
        UserManager<ApplicationUser> userManager)
    {
        _db = db;
        _cashbox = cashbox;
        _whishSales = whishSales;
        _repairPayments = repairPayments;
        _userManager = userManager;
    }

    [HttpGet]
    public async Task<IActionResult> Index(DateOnly? date, CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Accounts";
        return View(await BuildPageAsync(date, cancellationToken));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> OpenSession(
        [Bind(Prefix = nameof(CashboxPageViewModel.OpenForm))] OpenCashboxSessionFormModel model,
        CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Accounts";
        var today = DateOnly.FromDateTime(DateTime.Now);

        if (!ModelState.IsValid)
            return View("Index", await BuildPageAsync(today, cancellationToken, model, null));

        var actor = await ResolveActorDisplayAsync();
        var notes = CashboxSessionActorNotes.Stamp("Opened", actor, model.Notes);

        var openingCash = model.OpeningCashFloat ?? 0m;
        var openingWhish = model.OpeningWhishBalance ?? 0m;

        var result = await _cashbox.OpenSessionAsync(
            openingCash,
            openingWhish,
            notes,
            cancellationToken);

        if (!result.Success)
        {
            TempData["AccountsError"] = result.Error;
            return View("Index", await BuildPageAsync(today, cancellationToken, model, null));
        }

        TempData["AccountsMessage"] =
            $"Session opened by {actor} with {openingCash.ToString("C", MoneyCulture)} cash and {openingWhish.ToString("C", MoneyCulture)} Whish.";
        return RedirectToAction(nameof(Index), new { date = today.ToString("yyyy-MM-dd") });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CloseSession(
        [Bind(Prefix = nameof(CashboxPageViewModel.CloseForm))] CloseCashboxSessionFormModel model,
        CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Accounts";
        var today = DateOnly.FromDateTime(DateTime.Now);

        if (!ModelState.IsValid)
            return View("Index", await BuildPageAsync(today, cancellationToken, null, model));

        var actor = await ResolveActorDisplayAsync();
        var notes = CashboxSessionActorNotes.Stamp("Closed", actor, model.Notes);

        var result = await _cashbox.CloseSessionAsync(
            model.SessionId,
            model.CountedCash ?? 0m,
            model.CountedWhish ?? 0m,
            notes,
            cancellationToken);

        if (!result.Success)
        {
            TempData["AccountsError"] = result.Error;
            return View("Index", await BuildPageAsync(today, cancellationToken, null, model));
        }

        var expectedCash = result.ExpectedCash;
        var expectedWhish = result.ExpectedWhish;
        var cashVariance = result.CashVariance;
        var whishVariance = result.WhishVariance;

        // Fold Whish and debit Cash/Whish into the closed session snapshot
        // (cashbox service only sees POS/repairs).
        var adjusted = await ApplyWhishToClosedSessionAsync(model.SessionId, cancellationToken);
        var debitAdjusted = await ApplyDebitPaymentsToClosedSessionAsync(model.SessionId, cancellationToken);
        var repairAdjusted = await ApplyUndeliveredRepairPaymentsToClosedSessionAsync(model.SessionId, cancellationToken);
        var snapshot = repairAdjusted ?? debitAdjusted ?? adjusted;
        if (snapshot is not null)
        {
            expectedCash = snapshot.ExpectedCash;
            expectedWhish = snapshot.ExpectedWhish;
            cashVariance = snapshot.CashVariance;
            whishVariance = snapshot.WhishVariance;
        }

        var cashMsg = FormatVarianceMessage("Cash", cashVariance);
        var whishMsg = FormatVarianceMessage("Whish", whishVariance);
        TempData["AccountsMessage"] =
            $"Day closed by {actor}. Expected cash {expectedCash.ToString("C", MoneyCulture)}, Whish {expectedWhish.ToString("C", MoneyCulture)}. {cashMsg} {whishMsg}";
        return RedirectToAction(nameof(Index), new { date = today.ToString("yyyy-MM-dd") });
    }

    private async Task<CashboxPageViewModel> BuildPageAsync(
        DateOnly? date,
        CancellationToken cancellationToken,
        OpenCashboxSessionFormModel? openForm = null,
        CloseCashboxSessionFormModel? closeForm = null)
    {
        await FinanceDataSeeder.EnsureCashboxAccountDisplayNamesAsync(_db, cancellationToken);

        var today = DateOnly.FromDateTime(DateTime.Now);
        var selectedDate = date ?? today;
        var isToday = selectedDate == today;
        var periodLabel = selectedDate.ToString("dddd, MMM d, yyyy", CultureInfo.GetCultureInfo("en-US"));

        var openSession = await _cashbox.GetOpenSessionAsync(cancellationToken);
        CashboxActiveSessionViewModel? active = null;
        CashboxSessionTotals? totals = null;

        // Only surface an open session when browsing that session's day (usually today).
        if (openSession is not null && openSession.SessionDate == selectedDate)
        {
            totals = await _cashbox.GetSessionPaymentTotalsAsync(openSession.Id, cancellationToken);
            var whish = await GetWhishContributionAsync(openSession.Id, cancellationToken);
            var debits = await GetDebitContributionAsync(openSession.OpenedAtUtc, openSession.ClosedAtUtc, cancellationToken);
            var repairs = await GetUndeliveredRepairContributionAsync(
                openSession.Id,
                openSession.OpenedAtUtc,
                openSession.ClosedAtUtc,
                cancellationToken);
            var cashSales = CashboxSessionService.RoundMoney(totals.CashTotal + whish.CashUsd + debits.CashUsd + repairs.CashUsd);
            var whishSales = CashboxSessionService.RoundMoney(totals.WhishTotal + whish.WhishUsd + debits.WhishUsd + repairs.WhishUsd);
            active = new CashboxActiveSessionViewModel
            {
                Id = openSession.Id,
                SessionDate = openSession.SessionDate,
                OpenedAtUtc = openSession.OpenedAtUtc,
                OpenedBy = CashboxSessionActorNotes.ExtractActor(openSession.OpenNotes) ?? "—",
                OpeningCashFloat = openSession.OpeningCashFloat,
                OpeningWhishBalance = openSession.OpeningWhishBalance,
                CashSalesTotal = cashSales,
                WhishSalesTotal = whishSales,
                ExpectedCash = CashboxSessionService.RoundMoney(openSession.OpeningCashFloat + cashSales),
                ExpectedWhish = CashboxSessionService.RoundMoney(openSession.OpeningWhishBalance + whishSales),
                SaleCount = totals.SaleCount + whish.SaleCount + repairs.TicketCount,
                OpenNotes = CashboxSessionActorNotes.ExtractUserNotes(openSession.OpenNotes)
            };
        }

        var dayClosed = await _db.CashboxSessions.AsNoTracking()
            .Where(s => s.Status == CashboxSessionStatus.Closed && s.SessionDate == selectedDate)
            .OrderByDescending(s => s.ClosedAtUtc)
            .ToListAsync(cancellationToken);

        var latestClosed = dayClosed.FirstOrDefault();

        decimal overviewCash;
        decimal overviewWhish;
        decimal overviewCashSales;
        decimal overviewWhishSales;
        string cashLabel;
        string whishLabel;
        string cashHint;
        string whishHint;

        if (active is not null)
        {
            overviewCash = active.ExpectedCash;
            overviewWhish = active.ExpectedWhish;
            overviewCashSales = active.CashSalesTotal;
            overviewWhishSales = active.WhishSalesTotal;
            cashLabel = "Expected Cash Amount";
            whishLabel = "Expected Whish Amount";
            cashHint = "Open session (until close)";
            whishHint = cashHint;
        }
        else if (latestClosed is not null)
        {
            overviewCash = latestClosed.CountedCash;
            overviewWhish = latestClosed.CountedWhish;
            overviewCashSales = latestClosed.CashSalesTotal;
            overviewWhishSales = latestClosed.WhishSalesTotal;
            cashLabel = "Closed Cash Amount";
            whishLabel = "Closed Whish Amount";
            cashHint = latestClosed.ClosedAtUtc is { } closedAt
                ? $"Closed at {closedAt.ToLocalTime():t}"
                : "Closed for this day";
            whishHint = cashHint;
        }
        else
        {
            overviewCash = 0m;
            overviewWhish = 0m;
            overviewCashSales = 0m;
            overviewWhishSales = 0m;
            cashLabel = "Closed Cash Amount";
            whishLabel = "Closed Whish Amount";
            cashHint = "No session closed on this day";
            whishHint = cashHint;
        }

        var accountRows = new List<CashboxPaymentAccountViewModel>
        {
            new()
            {
                AccountCode = FinanceDataSeeder.CashOnHandCode,
                Name = cashLabel,
                PostedBalance = overviewCash,
                SessionSales = overviewCashSales,
                Hint = cashHint
            },
            new()
            {
                AccountCode = FinanceDataSeeder.WhishWalletCode,
                Name = whishLabel,
                PostedBalance = overviewWhish,
                SessionSales = overviewWhishSales,
                Hint = whishHint
            }
        };

        var sessionIds = dayClosed.Select(s => s.Id).ToList();
        var repairCounts = sessionIds.Count == 0
            ? new Dictionary<Guid, int>()
            : await _db.RepairTickets.AsNoTracking()
                .Where(t => t.CashboxSessionId != null && sessionIds.Contains(t.CashboxSessionId.Value))
                .GroupBy(t => t.CashboxSessionId!.Value)
                .Select(g => new { SessionId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.SessionId, x => x.Count, cancellationToken);

        var dayCloses = dayClosed.Select(s => new CashboxClosedSessionRowViewModel
        {
            Id = s.Id,
            SessionDate = s.SessionDate,
            OpenedAtUtc = s.OpenedAtUtc,
            ClosedAtUtc = s.ClosedAtUtc!.Value,
            OpenedBy = CashboxSessionActorNotes.ExtractActor(s.OpenNotes) ?? "—",
            ClosedBy = CashboxSessionActorNotes.ExtractActor(s.CloseNotes) ?? "—",
            OpeningCashFloat = s.OpeningCashFloat,
            OpeningWhishBalance = s.OpeningWhishBalance,
            ExpectedCash = s.ExpectedCash,
            ExpectedWhish = s.ExpectedWhish,
            CountedCash = s.CountedCash,
            CountedWhish = s.CountedWhish,
            CashVariance = s.CashVariance,
            WhishVariance = s.WhishVariance,
            SaleCount = s.SaleCount,
            RepairCount = repairCounts.GetValueOrDefault(s.Id)
        }).ToList();

        // Same as before the day picker: on today, show Open when nothing is currently open.
        var canOpenSession = isToday && active is null && openSession is null;

        var close = closeForm ?? new CloseCashboxSessionFormModel();
        if (active is not null)
            close.SessionId = active.Id;

        return new CashboxPageViewModel
        {
            SelectedDate = selectedDate,
            PeriodLabel = periodLabel,
            IsToday = isToday,
            CanOpenSession = canOpenSession,
            ActiveSession = active,
            PaymentAccounts = accountRows,
            DayCloses = dayCloses,
            OpenForm = openForm ?? new OpenCashboxSessionFormModel(),
            CloseForm = close
        };
    }

    private async Task<decimal> GetLbpPerUsdAsync(CancellationToken cancellationToken)
    {
        var settings = await _db.TenantSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        return settings?.LbpPerUsd ?? 89_500m;
    }

    private async Task<WhishCashboxContribution> GetWhishContributionAsync(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var lbpPerUsd = await GetLbpPerUsdAsync(cancellationToken);
        return await _whishSales.GetCashboxContributionAsync(sessionId, lbpPerUsd, cancellationToken);
    }

    private async Task<DebitCashboxContribution> GetDebitContributionAsync(
        DateTimeOffset openedAtUtc,
        DateTimeOffset? closedAtUtc,
        CancellationToken cancellationToken)
    {
        var query = _db.InstallmentPayments.AsNoTracking()
            .Where(p => p.ReceivedAtUtc >= openedAtUtc);
        if (closedAtUtc is { } closed)
            query = query.Where(p => p.ReceivedAtUtc <= closed);

        var rows = await query
            .Select(p => new { p.Method, p.Amount })
            .ToListAsync(cancellationToken);

        decimal cash = 0m;
        decimal whish = 0m;
        var count = 0;
        foreach (var row in rows)
        {
            if (string.Equals(row.Method, "Whish", StringComparison.OrdinalIgnoreCase))
            {
                whish += row.Amount;
                count++;
            }
            else if (string.Equals(row.Method, "Cash", StringComparison.OrdinalIgnoreCase))
            {
                cash += row.Amount;
                count++;
            }
        }

        return new DebitCashboxContribution(
            CashboxSessionService.RoundMoney(cash),
            CashboxSessionService.RoundMoney(whish),
            count);
    }

    private async Task<CashboxSession?> ApplyWhishToClosedSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var whish = await GetWhishContributionAsync(sessionId, cancellationToken);
        if (whish.SaleCount == 0 && whish.CashUsd == 0m && whish.WhishUsd == 0m)
            return null;

        var session = await _db.CashboxSessions.FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken);
        if (session is null || session.Status != CashboxSessionStatus.Closed)
            return null;

        session.CashSalesTotal = CashboxSessionService.RoundMoney(session.CashSalesTotal + whish.CashUsd);
        session.WhishSalesTotal = CashboxSessionService.RoundMoney(session.WhishSalesTotal + whish.WhishUsd);
        session.ExpectedCash = CashboxSessionService.RoundMoney(session.OpeningCashFloat + session.CashSalesTotal);
        session.ExpectedWhish = CashboxSessionService.RoundMoney(session.OpeningWhishBalance + session.WhishSalesTotal);
        session.CashVariance = CashboxSessionService.RoundMoney(session.CountedCash - session.ExpectedCash);
        session.WhishVariance = CashboxSessionService.RoundMoney(session.CountedWhish - session.ExpectedWhish);
        session.SaleCount += whish.SaleCount;
        session.ModifiedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return session;
    }

    private sealed record RepairCashboxContribution(decimal CashUsd, decimal WhishUsd, int TicketCount);

    private async Task<RepairCashboxContribution> GetUndeliveredRepairContributionAsync(
        Guid sessionId,
        DateTimeOffset openedAtUtc,
        DateTimeOffset? closedAtUtc,
        CancellationToken cancellationToken)
    {
        var tickets = await _db.RepairTickets.AsNoTracking()
            .Where(t => t.Status != RepairTicketStatus.Delivered
                        && t.Status != RepairTicketStatus.Cancelled
                        && (t.AmountPaidCash > 0m || t.AmountPaidWhish > 0m))
            .Select(t => new
            {
                t.Id,
                t.CashboxSessionId,
                t.AmountPaidCash,
                t.AmountPaidWhish,
                t.ModifiedAtUtc,
                t.CreatedAtUtc
            })
            .ToListAsync(cancellationToken);

        if (tickets.Count == 0)
            return new RepairCashboxContribution(0m, 0m, 0);

        var extras = await _repairPayments.LoadAllAsync(cancellationToken);
        decimal cash = 0m;
        decimal whish = 0m;
        var count = 0;

        foreach (var ticket in tickets)
        {
            extras.TryGetValue(ticket.Id, out var extra);
            var paidAt = extra.PaidAtUtc ?? ticket.ModifiedAtUtc ?? ticket.CreatedAtUtc;
            var linkedToSession = ticket.CashboxSessionId == sessionId;
            var paidDuringSession = ticket.CashboxSessionId is null
                && paidAt >= openedAtUtc
                && (closedAtUtc is not DateTimeOffset closed || paidAt <= closed);
            if (!linkedToSession && !paidDuringSession)
                continue;

            cash += ticket.AmountPaidCash;
            whish += ticket.AmountPaidWhish;
            count++;
        }

        return new RepairCashboxContribution(
            CashboxSessionService.RoundMoney(cash),
            CashboxSessionService.RoundMoney(whish),
            count);
    }

    private async Task<CashboxSession?> ApplyUndeliveredRepairPaymentsToClosedSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var session = await _db.CashboxSessions.FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken);
        if (session is null || session.Status != CashboxSessionStatus.Closed)
            return null;

        var repairs = await GetUndeliveredRepairContributionAsync(
            session.Id,
            session.OpenedAtUtc,
            session.ClosedAtUtc,
            cancellationToken);
        if (repairs.TicketCount == 0 && repairs.CashUsd == 0m && repairs.WhishUsd == 0m)
            return session;

        session.CashSalesTotal = CashboxSessionService.RoundMoney(session.CashSalesTotal + repairs.CashUsd);
        session.WhishSalesTotal = CashboxSessionService.RoundMoney(session.WhishSalesTotal + repairs.WhishUsd);
        session.ExpectedCash = CashboxSessionService.RoundMoney(session.OpeningCashFloat + session.CashSalesTotal);
        session.ExpectedWhish = CashboxSessionService.RoundMoney(session.OpeningWhishBalance + session.WhishSalesTotal);
        session.CashVariance = CashboxSessionService.RoundMoney(session.CountedCash - session.ExpectedCash);
        session.WhishVariance = CashboxSessionService.RoundMoney(session.CountedWhish - session.ExpectedWhish);
        session.ModifiedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return session;
    }

    private async Task<CashboxSession?> ApplyDebitPaymentsToClosedSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var session = await _db.CashboxSessions.FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken);
        if (session is null || session.Status != CashboxSessionStatus.Closed)
            return null;

        var debits = await GetDebitContributionAsync(session.OpenedAtUtc, session.ClosedAtUtc, cancellationToken);
        if (debits.PaymentCount == 0 && debits.CashUsd == 0m && debits.WhishUsd == 0m)
            return null;

        session.CashSalesTotal = CashboxSessionService.RoundMoney(session.CashSalesTotal + debits.CashUsd);
        session.WhishSalesTotal = CashboxSessionService.RoundMoney(session.WhishSalesTotal + debits.WhishUsd);
        session.ExpectedCash = CashboxSessionService.RoundMoney(session.OpeningCashFloat + session.CashSalesTotal);
        session.ExpectedWhish = CashboxSessionService.RoundMoney(session.OpeningWhishBalance + session.WhishSalesTotal);
        session.CashVariance = CashboxSessionService.RoundMoney(session.CountedCash - session.ExpectedCash);
        session.WhishVariance = CashboxSessionService.RoundMoney(session.CountedWhish - session.ExpectedWhish);
        session.ModifiedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return session;
    }

    private async Task<string> ResolveActorDisplayAsync()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is not null)
        {
            var display = string.IsNullOrWhiteSpace(user.DisplayName)
                ? null
                : user.DisplayName.Trim();
            var email = user.Email?.Trim();
            if (!string.IsNullOrWhiteSpace(display) && !string.IsNullOrWhiteSpace(email))
                return $"{display} ({email})";
            if (!string.IsNullOrWhiteSpace(display))
                return display;
            if (!string.IsNullOrWhiteSpace(email))
                return email;
            if (!string.IsNullOrWhiteSpace(user.UserName))
                return user.UserName.Trim();
        }

        return User.Identity?.Name?.Trim() is { Length: > 0 } name
            ? name
            : "Unknown user";
    }

    private static string FormatVarianceMessage(string label, decimal variance)
    {
        if (variance == 0m)
            return $"{label} balanced.";

        return variance > 0m
            ? $"{label} over by {variance.ToString("C", MoneyCulture)}."
            : $"{label} short by {Math.Abs(variance).ToString("C", MoneyCulture)}.";
    }

    private sealed record DebitCashboxContribution(decimal CashUsd, decimal WhishUsd, int PaymentCount);
}
