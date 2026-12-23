using System.Globalization;
using Biktal.Domain.Crm;
using Biktal.Domain.Finance;
using Biktal.Domain.Repairs;
using Biktal.Infrastructure.Finance;
using Biktal.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Biktal.WebMVC.Services;

/// <summary>
/// Keeps a repair ticket's recorded Debit amount on the customer's Debit account
/// as soon as the payment is recorded, the same way a POS debit sale does.
/// </summary>
public sealed class RepairDebitAccountService
{
    private const string RepairRevenueCode = "4100";
    private const string ArCode = "1200";

    private readonly ApplicationDbContext _db;
    private readonly RepairTicketPaymentExtrasStore _extras;

    public RepairDebitAccountService(ApplicationDbContext db, RepairTicketPaymentExtrasStore extras)
    {
        _db = db;
        _extras = extras;
    }

    public static string NoteFor(string ticketNumber) => $"Debit from repair {ticketNumber}";

    public async Task BackfillAsync(CancellationToken cancellationToken = default)
    {
        await _extras.EnsureSchemaAsync(cancellationToken);

        var pending = await _db.Database
            .SqlQuery<Guid>($"""
                SELECT "Id" AS "Value"
                FROM "RepairTickets"
                WHERE COALESCE("AmountPaidDebit", 0) > 0
                  AND "PaymentCrmCustomerId" IS NOT NULL
                  AND "DebitPlanId" IS NULL
                  AND "Status" <> {(int)RepairTicketStatus.Cancelled}
                """)
            .ToListAsync(cancellationToken);

        foreach (var ticketId in pending)
        {
            var ticket = await _db.RepairTickets.FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
            if (ticket is null)
                continue;

            var extras = await _extras.LoadAsync(ticketId, cancellationToken);
            await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                var result = await SyncAsync(
                    ticket,
                    extras.AmountPaidDebit,
                    extras.PaymentCrmCustomerId,
                    cancellationToken);
                if (!result.Success)
                {
                    await tx.RollbackAsync(cancellationToken);
                    _db.ChangeTracker.Clear();
                    continue;
                }

                await _db.SaveChangesAsync(cancellationToken);
                await _extras.SaveDebitLinkAsync(
                    ticketId,
                    result.PlanId,
                    result.ScheduleItemId,
                    result.JournalEntryId,
                    result.JournalStandalone,
                    cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }
            catch
            {
                await tx.RollbackAsync(cancellationToken);
                _db.ChangeTracker.Clear();
                throw;
            }
        }
    }

    /// <summary>
    /// Makes the customer's Debit account carry <paramref name="debit"/> for this ticket.
    /// The caller owns the transaction and must persist the returned link.
    /// </summary>
    public async Task<RepairDebitSyncResult> SyncAsync(
        RepairTicket ticket,
        decimal debit,
        Guid? customerId,
        CancellationToken cancellationToken = default)
    {
        debit = RoundMoney(Math.Max(0m, debit));
        var extras = await _extras.LoadAsync(ticket.Id, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var note = NoteFor(ticket.TicketNumber);

        CustomerInstallmentPlan? plan = null;
        InstallmentScheduleItem? item = null;
        if (extras.DebitPlanId is Guid linkedPlanId)
        {
            plan = await _db.CustomerInstallmentPlans
                .Include(p => p.Schedule)
                .FirstOrDefaultAsync(p => p.Id == linkedPlanId, cancellationToken);
            if (plan is not null && extras.DebitScheduleItemId is Guid linkedItemId)
                item = plan.Schedule.FirstOrDefault(s => s.Id == linkedItemId);
        }

        if (plan is null)
        {
            var legacy = await FindLegacyPlanAsync(ticket.TicketNumber, cancellationToken);
            if (legacy is not null)
            {
                plan = legacy;
                item = FindLegacyItem(legacy, ticket.TicketNumber, extras.AmountPaidDebit);
            }
        }

        var alreadyPostedByDelivery = ticket.JournalEntryId is not null && !extras.DebitJournalStandalone;

        if (debit <= 0m || customerId is null || customerId == Guid.Empty)
        {
            if (plan is not null && item is not null)
            {
                var removed = await RemoveChargeAsync(plan, item, ticket, cancellationToken);
                if (removed is not null)
                    return RepairDebitSyncResult.Fail(removed);
            }

            await ClearStandaloneJournalAsync(ticket, extras, cancellationToken);
            return RepairDebitSyncResult.Cleared();
        }

        var customer = await _db.CrmCustomers.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == customerId, cancellationToken);
        if (customer is null)
            return RepairDebitSyncResult.Fail("Customer not found.");

        if (plan is not null && (plan.CrmCustomerId != customer.Id || plan.Status == InstallmentPlanStatus.Cancelled))
        {
            if (item is not null)
            {
                var removed = await RemoveChargeAsync(plan, item, ticket, cancellationToken);
                if (removed is not null)
                    return RepairDebitSyncResult.Fail(removed);
            }

            plan = null;
            item = null;
        }

        Guid? journalId = extras.DebitJournalEntryId;
        var standalone = extras.DebitJournalStandalone;

        if (alreadyPostedByDelivery)
        {
            journalId = ticket.JournalEntryId;
            standalone = false;
        }
        else
        {
            var ledger = await EnsureStandaloneJournalAsync(ticket, debit, extras, now, today, cancellationToken);
            if (ledger.Error is not null)
                return RepairDebitSyncResult.Fail(ledger.Error);
            journalId = ledger.JournalEntryId;
            standalone = true;
        }

        if (plan is not null && item is not null)
        {
            var current = RoundMoney(item.AmountDue);
            var delta = RoundMoney(debit - current);
            if (delta < 0m && debit + 0.009m < item.AmountPaid)
            {
                return RepairDebitSyncResult.Fail(
                    $"Debit {plan.PlanNumber} already received {item.AmountPaid:C} for this repair, so the debit cannot be lowered to {debit:C}.");
            }

            if (delta != 0m)
            {
                item.AmountDue = debit;
                plan.TotalAmount = RoundMoney(plan.TotalAmount + delta);
                plan.FinancedAmount = RoundMoney(plan.FinancedAmount + delta);
                plan.ModifiedAtUtc = now;
                if (plan.Status == InstallmentPlanStatus.PaidOff && plan.TotalAmount - plan.AmountPaid > 0.009m)
                    plan.Status = InstallmentPlanStatus.Active;
                if (!ContainsNote(plan.Notes, note))
                    plan.Notes = AppendNote(plan.Notes, note);
                InstallmentPlanService.RefreshScheduleStatuses(plan, today);
            }

            return RepairDebitSyncResult.Ok(plan.Id, plan.PlanNumber, item.Id, journalId, standalone);
        }

        if (plan is not null && item is null)
        {
            // The plan is still there, but this repair's charge was removed from it.
            // Fall through and attach a fresh charge to the customer's active debit account.
            if (plan.CrmCustomerId != customer.Id || plan.Status != InstallmentPlanStatus.Active)
                plan = null;
        }

        if (plan is null)
        {
            plan = await _db.CustomerInstallmentPlans
                .Include(p => p.Schedule)
                .Where(p => p.CrmCustomerId == customer.Id && p.Status == InstallmentPlanStatus.Active)
                .OrderByDescending(p => p.CreatedAtUtc)
                .FirstOrDefaultAsync(cancellationToken);
        }

        var description = $"Repair {ticket.TicketNumber}" +
                          (string.IsNullOrWhiteSpace(ticket.DeviceSummary) ? "" : $" — {ticket.DeviceSummary.Trim()}");
        if (description.Length > 512)
            description = description[..509] + "...";

        if (plan is not null)
        {
            plan.TotalAmount = RoundMoney(plan.TotalAmount + debit);
            plan.FinancedAmount = RoundMoney(plan.FinancedAmount + debit);
            plan.InstallmentCount++;
            plan.ModifiedAtUtc = now;
            plan.Notes = ContainsNote(plan.Notes, note) ? plan.Notes : AppendNote(plan.Notes, note);
            var nextSequence = plan.Schedule.Count == 0 ? 1 : plan.Schedule.Max(s => s.Sequence) + 1;
            item = new InstallmentScheduleItem
            {
                Id = Guid.NewGuid(),
                PlanId = plan.Id,
                Sequence = nextSequence,
                DueDate = today,
                AmountDue = debit,
                AmountPaid = 0m,
                Status = InstallmentScheduleItemStatus.Pending
            };
            plan.Schedule.Add(item);
            InstallmentPlanService.RefreshScheduleStatuses(plan, today);
            return RepairDebitSyncResult.Ok(plan.Id, plan.PlanNumber, item.Id, journalId, standalone);
        }

        var planId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var planNumber = await AllocatePlanNumberAsync(cancellationToken);
        plan = new CustomerInstallmentPlan
        {
            Id = planId,
            PlanNumber = planNumber,
            CrmCustomerId = customer.Id,
            Description = description,
            TotalAmount = debit,
            DownPayment = 0m,
            FinancedAmount = debit,
            AmountPaid = 0m,
            Status = InstallmentPlanStatus.Active,
            StartDate = today,
            InstallmentCount = 1,
            Notes = note,
            OpeningJournalEntryId = journalId,
            CreatedAtUtc = now,
            Schedule =
            [
                new InstallmentScheduleItem
                {
                    Id = itemId,
                    PlanId = planId,
                    Sequence = 1,
                    DueDate = today,
                    AmountDue = debit,
                    AmountPaid = 0m,
                    Status = InstallmentScheduleItemStatus.Pending
                }
            ]
        };
        InstallmentPlanService.RefreshScheduleStatuses(plan, today);
        _db.CustomerInstallmentPlans.Add(plan);
        return RepairDebitSyncResult.Ok(plan.Id, plan.PlanNumber, itemId, journalId, standalone);
    }

    private async Task<CustomerInstallmentPlan?> FindLegacyPlanAsync(string ticketNumber, CancellationToken cancellationToken)
    {
        var note = NoteFor(ticketNumber);
        var candidates = await _db.CustomerInstallmentPlans
            .Include(p => p.Schedule)
            .Where(p => p.Notes != null && p.Notes.Contains(note))
            .OrderByDescending(p => p.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        return candidates.FirstOrDefault(p => ContainsNote(p.Notes, note));
    }

    private static InstallmentScheduleItem? FindLegacyItem(CustomerInstallmentPlan plan, string ticketNumber, decimal debit)
    {
        var note = NoteFor(ticketNumber);
        var ordered = plan.Schedule.OrderBy(s => s.Sequence).ToList();
        if (ordered.Count == 1)
            return ordered[0];

        var lines = (plan.Notes ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith("Debit from ", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var index = lines.FindIndex(line => string.Equals(line, note, StringComparison.OrdinalIgnoreCase));
        if (index >= 0 && index < ordered.Count && Math.Abs(ordered[index].AmountDue - debit) <= 0.01m)
            return ordered[index];

        var matches = ordered.Where(s => Math.Abs(s.AmountDue - debit) <= 0.01m).ToList();
        if (matches.Count == 1)
            return matches[0];

        return null;
    }

    private async Task<string?> RemoveChargeAsync(
        CustomerInstallmentPlan plan,
        InstallmentScheduleItem item,
        RepairTicket ticket,
        CancellationToken cancellationToken)
    {
        if (item.AmountPaid > 0.009m)
        {
            return $"Debit {plan.PlanNumber} already received {item.AmountPaid:C} for repair {ticket.TicketNumber}, so this debit cannot be removed.";
        }

        var amount = RoundMoney(item.AmountDue);
        var note = NoteFor(ticket.TicketNumber);
        plan.Schedule.Remove(item);
        _db.InstallmentScheduleItems.Remove(item);

        if (plan.Schedule.Count == 0)
        {
            var hasPayments = await _db.InstallmentPayments.AnyAsync(p => p.PlanId == plan.Id, cancellationToken);
            if (hasPayments)
                return $"Debit {plan.PlanNumber} already has payments, so repair {ticket.TicketNumber} cannot be removed from it.";

            _db.CustomerInstallmentPlans.Remove(plan);
            return null;
        }

        plan.TotalAmount = RoundMoney(Math.Max(0m, plan.TotalAmount - amount));
        plan.FinancedAmount = RoundMoney(Math.Max(0m, plan.FinancedAmount - amount));
        plan.InstallmentCount = Math.Max(1, plan.InstallmentCount - 1);
        plan.ModifiedAtUtc = DateTimeOffset.UtcNow;
        plan.Notes = RemoveNote(plan.Notes, note);
        if (plan.Status == InstallmentPlanStatus.Active && plan.TotalAmount - plan.AmountPaid <= 0.009m)
            plan.Status = InstallmentPlanStatus.PaidOff;
        return null;
    }

    private async Task<(Guid? JournalEntryId, string? Error)> EnsureStandaloneJournalAsync(
        RepairTicket ticket,
        decimal debit,
        RepairTicketPaymentExtras extras,
        DateTimeOffset now,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        await FinanceDataSeeder.EnsurePosPaymentAccountsAsync(_db, cancellationToken);

        var revenueAccount = await _db.GeneralLedgerAccounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.AccountCode == RepairRevenueCode && a.IsActive, cancellationToken);
        if (revenueAccount is null)
            return (null, "Chart of accounts is missing active account 4100 (Repair service revenue).");

        var arAccount = await _db.GeneralLedgerAccounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.AccountCode == ArCode && a.IsActive, cancellationToken);
        if (arAccount is null)
            return (null, "Chart of accounts is missing active AR account 1200.");

        if (extras.DebitJournalStandalone && extras.DebitJournalEntryId is Guid existingId)
        {
            var existing = await _db.JournalEntries
                .Include(j => j.Lines)
                .FirstOrDefaultAsync(j => j.Id == existingId, cancellationToken);
            if (existing is not null)
            {
                foreach (var line in existing.Lines)
                {
                    if (line.GeneralLedgerAccountId == arAccount.Id)
                    {
                        line.DebitAmount = debit;
                        line.CreditAmount = 0m;
                    }
                    else if (line.GeneralLedgerAccountId == revenueAccount.Id)
                    {
                        line.DebitAmount = 0m;
                        line.CreditAmount = debit;
                    }
                }

                existing.ModifiedAtUtc = now;
                return (existing.Id, null);
            }
        }

        var journalId = Guid.NewGuid();
        var journal = new JournalEntry
        {
            Id = journalId,
            EntryDate = today,
            Reference = await AllocateDebitJournalReferenceAsync(cancellationToken),
            Memo = $"Repair {ticket.TicketNumber} · Debit · {ticket.CustomerName}",
            CreatedAtUtc = now,
            Lines =
            [
                new JournalEntryLine
                {
                    Id = Guid.NewGuid(),
                    JournalEntryId = journalId,
                    GeneralLedgerAccountId = arAccount.Id,
                    SortOrder = 0,
                    LineMemo = "Debit — " + ticket.TicketNumber,
                    DebitAmount = debit,
                    CreditAmount = 0m
                },
                new JournalEntryLine
                {
                    Id = Guid.NewGuid(),
                    JournalEntryId = journalId,
                    GeneralLedgerAccountId = revenueAccount.Id,
                    SortOrder = 1,
                    LineMemo = ticket.TicketNumber,
                    DebitAmount = 0m,
                    CreditAmount = debit
                }
            ]
        };
        _db.JournalEntries.Add(journal);
        return (journalId, null);
    }

    private async Task ClearStandaloneJournalAsync(
        RepairTicket ticket,
        RepairTicketPaymentExtras extras,
        CancellationToken cancellationToken)
    {
        if (!extras.DebitJournalStandalone || extras.DebitJournalEntryId is not Guid journalId)
            return;
        if (ticket.JournalEntryId == journalId)
            return;

        var journal = await _db.JournalEntries
            .Include(j => j.Lines)
            .FirstOrDefaultAsync(j => j.Id == journalId, cancellationToken);
        if (journal is null)
            return;

        var referenced = await _db.CustomerInstallmentPlans
            .Where(p => p.OpeningJournalEntryId == journalId)
            .ToListAsync(cancellationToken);
        foreach (var plan in referenced)
        {
            if (_db.Entry(plan).State != EntityState.Deleted)
                plan.OpeningJournalEntryId = null;
        }

        _db.JournalEntries.Remove(journal);
    }

    private async Task<string> AllocateDebitJournalReferenceAsync(CancellationToken cancellationToken)
    {
        var prefix = $"JN-RPD-{DateTime.UtcNow:yyyyMMdd}-";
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
            throw new InvalidOperationException("Daily repair debit journal sequence exhausted.");

        return $"{prefix}{next:D4}";
    }

    private async Task<string> AllocatePlanNumberAsync(CancellationToken cancellationToken)
    {
        var prefix = $"PLAN-{DateTime.UtcNow:yyyyMMdd}-";
        var last = await _db.CustomerInstallmentPlans.AsNoTracking()
            .Where(p => p.PlanNumber.StartsWith(prefix))
            .OrderByDescending(p => p.PlanNumber)
            .Select(p => p.PlanNumber)
            .FirstOrDefaultAsync(cancellationToken);

        var next = 1;
        if (!string.IsNullOrWhiteSpace(last) && last.Length >= prefix.Length + 4)
        {
            var suffix = last.AsSpan(prefix.Length);
            if (suffix.Length == 4 && int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var i))
                next = i + 1;
        }

        return $"{prefix}{next:D4}";
    }

    private static bool ContainsNote(string? notes, string note) =>
        !string.IsNullOrWhiteSpace(notes)
        && notes.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(line => string.Equals(line, note, StringComparison.OrdinalIgnoreCase));

    private static string AppendNote(string? notes, string note)
    {
        var text = string.IsNullOrWhiteSpace(notes) ? note : notes.TrimEnd() + "\n" + note;
        return text.Length <= 2000 ? text : text[..2000];
    }

    private static string? RemoveNote(string? notes, string note)
    {
        if (string.IsNullOrWhiteSpace(notes))
            return notes;

        var kept = notes
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !string.Equals(line, note, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return kept.Count == 0 ? null : string.Join("\n", kept);
    }

    private static decimal RoundMoney(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero);
}

public sealed class RepairDebitSyncResult
{
    public bool Success { get; private init; }
    public string? Error { get; private init; }
    public Guid? PlanId { get; private init; }
    public string? PlanNumber { get; private init; }
    public Guid? ScheduleItemId { get; private init; }
    public Guid? JournalEntryId { get; private init; }
    public bool JournalStandalone { get; private init; }

    public static RepairDebitSyncResult Ok(
        Guid planId,
        string planNumber,
        Guid scheduleItemId,
        Guid? journalEntryId,
        bool journalStandalone) => new()
    {
        Success = true,
        PlanId = planId,
        PlanNumber = planNumber,
        ScheduleItemId = scheduleItemId,
        JournalEntryId = journalEntryId,
        JournalStandalone = journalStandalone
    };

    public static RepairDebitSyncResult Cleared() => new() { Success = true };

    public static RepairDebitSyncResult Fail(string error) => new() { Success = false, Error = error };
}