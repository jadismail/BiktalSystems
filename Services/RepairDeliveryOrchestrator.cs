using System.Globalization;
using Biktal.Domain.Crm;
using Biktal.Domain.Finance;
using Biktal.Domain.Repairs;
using Biktal.Infrastructure.Finance;
using Biktal.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Biktal.WebMVC.Services;

/// <summary>
/// Delivers a repair with Cash / Whish / Debit splits. Cash+Whish-only deliveries
/// delegate to <see cref="RepairDeliveryPostingService"/>. Debit portions post AR on the
/// repair journal (account 4100) and open a customer installment plan without a second sales journal.
/// </summary>
public sealed class RepairDeliveryOrchestrator
{
    private const decimal MaxMoney = 999_999.99m;
    private const string RepairRevenueCode = "4100";
    private const string CashCode = "1010";
    private const string WhishCode = "1030";
    private const string ArCode = "1200";

    private readonly ApplicationDbContext _db;
    private readonly RepairDeliveryPostingService _cashWhishDelivery;
    private readonly RepairTicketPaymentExtrasStore _extras;
    private readonly RepairDebitAccountService _repairDebits;

    public RepairDeliveryOrchestrator(
        ApplicationDbContext db,
        RepairDeliveryPostingService cashWhishDelivery,
        RepairTicketPaymentExtrasStore extras,
        RepairDebitAccountService repairDebits)
    {
        _db = db;
        _cashWhishDelivery = cashWhishDelivery;
        _extras = extras;
        _repairDebits = repairDebits;
    }

    public async Task<RepairDeliveryOrchestratorResult> DeliverAsync(
        Guid ticketId,
        decimal amountPaidCash,
        decimal amountPaidWhish,
        decimal amountPaidDebit,
        Guid? crmCustomerId,
        CancellationToken cancellationToken = default)
    {
        var cash = RoundMoney(amountPaidCash);
        var whish = RoundMoney(amountPaidWhish);
        var debit = RoundMoney(amountPaidDebit);

        if (cash < 0m || cash > MaxMoney)
            return RepairDeliveryOrchestratorResult.Fail("Cash amount must be between 0 and 999,999.99.");
        if (whish < 0m || whish > MaxMoney)
            return RepairDeliveryOrchestratorResult.Fail("Whish amount must be between 0 and 999,999.99.");
        if (debit < 0m || debit > MaxMoney)
            return RepairDeliveryOrchestratorResult.Fail("Debit amount must be between 0 and 999,999.99.");

        if (debit <= 0m)
        {
            var previousSessionId = await _db.RepairTickets.AsNoTracking()
                .Where(t => t.Id == ticketId)
                .Select(t => t.CashboxSessionId)
                .FirstOrDefaultAsync(cancellationToken);

            var debitTicket = await _db.RepairTickets.FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
            var previousExtras = await _extras.LoadAsync(ticketId, cancellationToken);
            var clearedDebit = false;
            if (debitTicket is not null && (previousExtras.DebitPlanId is not null || previousExtras.AmountPaidDebit > 0m))
            {
                var cleared = await _repairDebits.SyncAsync(debitTicket, 0m, null, cancellationToken);
                if (!cleared.Success)
                    return RepairDeliveryOrchestratorResult.Fail(cleared.Error ?? "Could not clear the repair debit.");
                await _db.SaveChangesAsync(cancellationToken);
                await _extras.SaveDebitLinkAsync(ticketId, null, null, null, false, cancellationToken);
                clearedDebit = true;
            }

            var plain = await _cashWhishDelivery.DeliverAsync(ticketId, cash, whish, cancellationToken);
            if (!plain.Success)
            {
                if (clearedDebit && debitTicket is not null && previousExtras.AmountPaidDebit > 0m)
                {
                    var restored = await _repairDebits.SyncAsync(
                        debitTicket,
                        previousExtras.AmountPaidDebit,
                        previousExtras.PaymentCrmCustomerId,
                        cancellationToken);
                    if (restored.Success)
                    {
                        await _db.SaveChangesAsync(cancellationToken);
                        await _extras.SaveDebitLinkAsync(
                            ticketId,
                            restored.PlanId,
                            restored.ScheduleItemId,
                            restored.JournalEntryId,
                            restored.JournalStandalone,
                            cancellationToken);
                    }
                }

                return RepairDeliveryOrchestratorResult.Fail(plain.Error ?? "Could not deliver repair.");
            }

            await _extras.SaveAsync(ticketId, 0m, null, cancellationToken);
            await StampPaidAtIfNeededAsync(ticketId, cancellationToken);
            await RestorePaymentCashboxSessionAsync(ticketId, previousSessionId, cancellationToken);
            return RepairDeliveryOrchestratorResult.Ok(
                plain.JournalReference,
                plain.JournalEntryId,
                plain.AmountPaidCash,
                plain.AmountPaidWhish,
                0m,
                null,
                null,
                plain.LinkedToCashboxSession);
        }

        if (crmCustomerId is null || crmCustomerId == Guid.Empty)
            return RepairDeliveryOrchestratorResult.Fail("Choose a registered customer for the debit portion.");

        var ticket = await _db.RepairTickets.FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
        if (ticket is null)
            return RepairDeliveryOrchestratorResult.Fail("Repair ticket not found.");

        if (ticket.Status == RepairTicketStatus.Delivered && ticket.JournalEntryId is not null)
            return RepairDeliveryOrchestratorResult.Fail("This repair was already delivered and posted to Accounts.");

        if (ticket.EstimatedPrice is not decimal quoteRaw || quoteRaw <= 0m)
            return RepairDeliveryOrchestratorResult.Fail("Set the customer quote before marking the repair as delivered.");

        var quote = RoundMoney(quoteRaw);
        var paid = RoundMoney(cash + whish + debit);
        if (Math.Abs(paid - quote) > 0.01m)
            return RepairDeliveryOrchestratorResult.Fail(
                $"Cash + Whish + Debit ({paid:C}) must equal the customer quote ({quote:C}).");

        var customer = await _db.CrmCustomers.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == crmCustomerId && c.IsActive, cancellationToken);
        if (customer is null)
            return RepairDeliveryOrchestratorResult.Fail("Customer not found or inactive.");

        await FinanceDataSeeder.EnsurePosPaymentAccountsAsync(_db, cancellationToken);

        var revenueAccount = await RequireActiveAccountAsync(RepairRevenueCode, cancellationToken);
        if (revenueAccount is null)
            return RepairDeliveryOrchestratorResult.Fail("Chart of accounts is missing active account 4100 (Repair service revenue).");

        var arAccount = await RequireActiveAccountAsync(ArCode, cancellationToken);
        if (arAccount is null)
            return RepairDeliveryOrchestratorResult.Fail("Chart of accounts is missing active AR account 1200.");

        GeneralLedgerAccount? cashAccount = null;
        if (cash > 0m)
        {
            cashAccount = await RequireActiveAccountAsync(CashCode, cancellationToken);
            if (cashAccount is null)
                return RepairDeliveryOrchestratorResult.Fail("Chart of accounts is missing an active Current Cash account.");
        }

        GeneralLedgerAccount? whishAccount = null;
        if (whish > 0m)
        {
            whishAccount = await RequireActiveAccountAsync(WhishCode, cancellationToken);
            if (whishAccount is null)
                return RepairDeliveryOrchestratorResult.Fail("Chart of accounts is missing an active Whish account.");
        }

        var openSession = await _db.CashboxSessions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Status == CashboxSessionStatus.Open, cancellationToken);
        var paymentSessionId = ticket.CashboxSessionId;

        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var journalId = Guid.NewGuid();
        var journalReference = await AllocateRepairJournalReferenceAsync(cancellationToken);
        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
        var debitSync = await _repairDebits.SyncAsync(ticket, debit, customer.Id, cancellationToken);
        if (!debitSync.Success || debitSync.PlanId is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return RepairDeliveryOrchestratorResult.Fail(debitSync.Error ?? "Could not add this debit to the Debit account.");
        }

        var planId = debitSync.PlanId.Value;
        var planNumber = debitSync.PlanNumber ?? string.Empty;
        var debitAlreadyJournaled = debitSync.JournalStandalone && debitSync.JournalEntryId is not null;

        var journalLines = new List<JournalEntryLine>();
        var sort = 0;

        if (cash > 0m && cashAccount is not null)
        {
            journalLines.Add(new JournalEntryLine
            {
                Id = Guid.NewGuid(),
                JournalEntryId = journalId,
                GeneralLedgerAccountId = cashAccount.Id,
                SortOrder = sort++,
                LineMemo = "Cash — " + ticket.TicketNumber,
                DebitAmount = cash,
                CreditAmount = 0m
            });
        }

        if (whish > 0m && whishAccount is not null)
        {
            journalLines.Add(new JournalEntryLine
            {
                Id = Guid.NewGuid(),
                JournalEntryId = journalId,
                GeneralLedgerAccountId = whishAccount.Id,
                SortOrder = sort++,
                LineMemo = "Whish — " + ticket.TicketNumber,
                DebitAmount = whish,
                CreditAmount = 0m
            });
        }

        if (!debitAlreadyJournaled)
        {
            journalLines.Add(new JournalEntryLine
            {
                Id = Guid.NewGuid(),
                JournalEntryId = journalId,
                GeneralLedgerAccountId = arAccount.Id,
                SortOrder = sort++,
                LineMemo = "Debit — " + ticket.TicketNumber,
                DebitAmount = debit,
                CreditAmount = 0m
            });
        }

        var deliveryRevenue = debitAlreadyJournaled ? RoundMoney(cash + whish) : paid;
        if (deliveryRevenue > 0m)
        {
            journalLines.Add(new JournalEntryLine
            {
                Id = Guid.NewGuid(),
                JournalEntryId = journalId,
                GeneralLedgerAccountId = revenueAccount.Id,
                SortOrder = sort,
                LineMemo = ticket.TicketNumber,
                DebitAmount = 0m,
                CreditAmount = deliveryRevenue
            });
        }

        var paymentLabel = BuildPaymentLabel(cash, whish, debit);
        var journal = new JournalEntry
        {
            Id = journalId,
            EntryDate = today,
            Reference = journalReference,
            Memo = $"Repair {ticket.TicketNumber} · {paymentLabel} · {ticket.CustomerName}",
            CreatedAtUtc = now,
            Lines = journalLines
        };

        var postedJournalId = journalId;
        var postedReference = journalReference;
        try
        {
            if (journalLines.Count > 0)
            {
                _db.JournalEntries.Add(journal);
            }
            else
            {
                postedJournalId = debitSync.JournalEntryId ?? journalId;
                var existingJournal = _db.JournalEntries.Local.FirstOrDefault(j => j.Id == postedJournalId)
                    ?? await _db.JournalEntries.FirstOrDefaultAsync(j => j.Id == postedJournalId, cancellationToken);
                postedReference = existingJournal?.Reference ?? journalReference;
                if (existingJournal is null)
                    _db.JournalEntries.Add(journal);
            }

            ticket.AmountPaidCash = cash;
            ticket.AmountPaidWhish = whish;
            ticket.CashboxSessionId = paymentSessionId ?? openSession?.Id;
            ticket.JournalEntryId = postedJournalId;
            ticket.Status = RepairTicketStatus.Delivered;
            ticket.ModifiedAtUtc = now;

            await _db.SaveChangesAsync(cancellationToken);
            await _extras.SaveAsync(ticketId, debit, customer.Id, cancellationToken);
            await _extras.SaveDebitLinkAsync(
                ticketId,
                planId,
                debitSync.ScheduleItemId,
                debitSync.JournalEntryId,
                debitSync.JournalStandalone,
                cancellationToken);
            await StampPaidAtIfNeededAsync(ticketId, cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }

        return RepairDeliveryOrchestratorResult.Ok(
            postedReference,
            postedJournalId,
            cash,
            whish,
            debit,
            planId,
            planNumber,
            openSession is not null);
    }

    private async Task StampPaidAtIfNeededAsync(Guid ticketId, CancellationToken cancellationToken)
    {
        var extras = await _extras.LoadAsync(ticketId, cancellationToken);
        if (extras.PaidAtUtc is not null)
            return;

        await _extras.StampPaidAtAsync(ticketId, DateTimeOffset.UtcNow, cancellationToken);
    }

    private async Task RestorePaymentCashboxSessionAsync(
        Guid ticketId,
        Guid? previousSessionId,
        CancellationToken cancellationToken)
    {
        var extras = await _extras.LoadAsync(ticketId, cancellationToken);
        var sessionId = previousSessionId ?? await FindSessionCoveringAsync(extras.PaidAtUtc, cancellationToken);
        if (sessionId is null)
            return;

        var ticket = await _db.RepairTickets.FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
        if (ticket is null || ticket.CashboxSessionId == sessionId)
            return;

        ticket.CashboxSessionId = sessionId;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task<Guid?> FindSessionCoveringAsync(DateTimeOffset? paidAtUtc, CancellationToken cancellationToken)
    {
        if (paidAtUtc is not DateTimeOffset paidAt)
            return null;

        return await _db.CashboxSessions.AsNoTracking()
            .Where(s => s.OpenedAtUtc <= paidAt && (s.ClosedAtUtc == null || s.ClosedAtUtc >= paidAt))
            .OrderByDescending(s => s.OpenedAtUtc)
            .Select(s => (Guid?)s.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<GeneralLedgerAccount?> RequireActiveAccountAsync(string code, CancellationToken cancellationToken)
    {
        return await _db.GeneralLedgerAccounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.AccountCode == code && a.IsActive, cancellationToken);
    }

    private async Task<string> AllocateRepairJournalReferenceAsync(CancellationToken cancellationToken)
    {
        var prefix = $"JN-RPR-{DateTime.UtcNow:yyyyMMdd}-";
        var last = await _db.JournalEntries.AsNoTracking()
            .Where(j => j.Reference.StartsWith(prefix))
            .OrderByDescending(j => j.Reference)
            .Select(j => j.Reference)
            .FirstOrDefaultAsync(cancellationToken);

        var next = 1;
        if (!string.IsNullOrWhiteSpace(last) && last.Length >= prefix.Length + 4)
        {
            var suffix = last.AsSpan(prefix.Length);
            if (suffix.Length == 4 && int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var i))
                next = i + 1;
        }

        if (next > 9999)
            throw new InvalidOperationException("Daily repair journal sequence exhausted.");

        return $"{prefix}{next:D4}";
    }

    private static string BuildPaymentLabel(decimal cash, decimal whish, decimal debit)
    {
        var parts = new List<string>(3);
        if (cash > 0m) parts.Add("Cash");
        if (whish > 0m) parts.Add("Whish");
        if (debit > 0m) parts.Add("Debit");
        return parts.Count == 0 ? "—" : string.Join(" + ", parts);
    }

    private static decimal RoundMoney(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero);
}

public sealed class RepairDeliveryOrchestratorResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string? JournalReference { get; init; }
    public Guid? JournalEntryId { get; init; }
    public decimal AmountPaidCash { get; init; }
    public decimal AmountPaidWhish { get; init; }
    public decimal AmountPaidDebit { get; init; }
    public Guid? DebitPlanId { get; init; }
    public string? DebitPlanNumber { get; init; }
    public bool LinkedToCashboxSession { get; init; }

    public static RepairDeliveryOrchestratorResult Ok(
        string? journalReference,
        Guid? journalEntryId,
        decimal cash,
        decimal whish,
        decimal debit,
        Guid? planId,
        string? planNumber,
        bool linkedToCashboxSession) => new()
    {
        Success = true,
        JournalReference = journalReference,
        JournalEntryId = journalEntryId,
        AmountPaidCash = cash,
        AmountPaidWhish = whish,
        AmountPaidDebit = debit,
        DebitPlanId = planId,
        DebitPlanNumber = planNumber,
        LinkedToCashboxSession = linkedToCashboxSession
    };

    public static RepairDeliveryOrchestratorResult Fail(string error) => new()
    {
        Success = false,
        Error = error
    };
}
