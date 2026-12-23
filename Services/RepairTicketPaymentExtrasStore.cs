using Biktal.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Biktal.WebMVC.Services;

/// <summary>
/// Persists repair payment fields that are not yet on the domain <c>RepairTicket</c> type.
/// Columns live on <c>RepairTickets</c>; EF ignores them because they are unmapped.
/// </summary>
public sealed class RepairTicketPaymentExtrasStore
{
    private readonly ApplicationDbContext _db;

    public RepairTicketPaymentExtrasStore(ApplicationDbContext db)
    {
        _db = db;
    }

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        await _db.Database.ExecuteSqlRawAsync(
            """
            ALTER TABLE "RepairTickets" ADD COLUMN IF NOT EXISTS "AmountPaidDebit" numeric NOT NULL DEFAULT 0;
            ALTER TABLE "RepairTickets" ADD COLUMN IF NOT EXISTS "PaymentCrmCustomerId" uuid NULL;
            ALTER TABLE "RepairTickets" ADD COLUMN IF NOT EXISTS "PaidAtUtc" timestamp with time zone NULL;
            ALTER TABLE "RepairTickets" ADD COLUMN IF NOT EXISTS "DebitPlanId" uuid NULL;
            ALTER TABLE "RepairTickets" ADD COLUMN IF NOT EXISTS "DebitScheduleItemId" uuid NULL;
            ALTER TABLE "RepairTickets" ADD COLUMN IF NOT EXISTS "DebitJournalEntryId" uuid NULL;
            ALTER TABLE "RepairTickets" ADD COLUMN IF NOT EXISTS "DebitJournalStandalone" boolean NOT NULL DEFAULT FALSE;
            """,
            cancellationToken);

        await _db.Database.ExecuteSqlRawAsync(
            """
            UPDATE "RepairTickets"
            SET "PaidAtUtc" = COALESCE("ModifiedAtUtc", "CreatedAtUtc")
            WHERE "PaidAtUtc" IS NULL
              AND "EstimatedPrice" IS NOT NULL
              AND "EstimatedPrice" > 0
              AND ("AmountPaidCash" + "AmountPaidWhish" + COALESCE("AmountPaidDebit", 0)) + 0.009 >= "EstimatedPrice";

            UPDATE "RepairTickets"
            SET "PaidAtUtc" = NULL
            WHERE "PaidAtUtc" IS NOT NULL
              AND (
                    "EstimatedPrice" IS NULL
                    OR "EstimatedPrice" <= 0
                    OR ("AmountPaidCash" + "AmountPaidWhish" + COALESCE("AmountPaidDebit", 0)) + 0.009 < "EstimatedPrice"
                  );
            """,
            cancellationToken);
    }

    public async Task<RepairTicketPaymentExtras> LoadAsync(Guid ticketId, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);

        var rows = await _db.Database
            .SqlQuery<RepairTicketPaymentExtrasRow>($"""
                SELECT "AmountPaidDebit" AS "AmountPaidDebit",
                       "PaymentCrmCustomerId" AS "PaymentCrmCustomerId",
                       "PaidAtUtc" AS "PaidAtUtc",
                       "DebitPlanId" AS "DebitPlanId",
                       "DebitScheduleItemId" AS "DebitScheduleItemId",
                       "DebitJournalEntryId" AS "DebitJournalEntryId",
                       "DebitJournalStandalone" AS "DebitJournalStandalone"
                FROM "RepairTickets"
                WHERE "Id" = {ticketId}
                """)
            .ToListAsync(cancellationToken);

        var row = rows.FirstOrDefault();
        if (row is null)
            return RepairTicketPaymentExtras.Empty;

        return new RepairTicketPaymentExtras(
            row.AmountPaidDebit,
            row.PaymentCrmCustomerId,
            row.PaidAtUtc,
            row.DebitPlanId,
            row.DebitScheduleItemId,
            row.DebitJournalEntryId,
            row.DebitJournalStandalone);
    }

    public async Task<IReadOnlyDictionary<Guid, RepairTicketPaymentExtras>> LoadAllAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);

        var rows = await _db.Database
            .SqlQuery<RepairTicketPaymentExtrasAllRow>($"""
                SELECT "Id" AS "Id",
                       "AmountPaidDebit" AS "AmountPaidDebit",
                       "PaymentCrmCustomerId" AS "PaymentCrmCustomerId",
                       "PaidAtUtc" AS "PaidAtUtc"
                FROM "RepairTickets"
                """)
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(
            r => r.Id,
            r => new RepairTicketPaymentExtras(r.AmountPaidDebit, r.PaymentCrmCustomerId, r.PaidAtUtc));
    }

    public async Task SaveAsync(
        Guid ticketId,
        decimal amountPaidDebit,
        Guid? paymentCrmCustomerId,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);

        var debit = Math.Round(Math.Max(0m, amountPaidDebit), 2, MidpointRounding.AwayFromZero);
        await _db.Database.ExecuteSqlAsync(
            $"""
            UPDATE "RepairTickets"
            SET "AmountPaidDebit" = {debit},
                "PaymentCrmCustomerId" = {paymentCrmCustomerId}
            WHERE "Id" = {ticketId}
            """,
            cancellationToken);
    }

    public async Task SaveDebitLinkAsync(
        Guid ticketId,
        Guid? debitPlanId,
        Guid? debitScheduleItemId,
        Guid? debitJournalEntryId,
        bool debitJournalStandalone,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);

        await _db.Database.ExecuteSqlAsync(
            $"""
            UPDATE "RepairTickets"
            SET "DebitPlanId" = {debitPlanId},
                "DebitScheduleItemId" = {debitScheduleItemId},
                "DebitJournalEntryId" = {debitJournalEntryId},
                "DebitJournalStandalone" = {debitJournalStandalone}
            WHERE "Id" = {ticketId}
            """,
            cancellationToken);
    }

    public async Task StampPaidAtAsync(
        Guid ticketId,
        DateTimeOffset? paidAtUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);

        await _db.Database.ExecuteSqlAsync(
            $"""
            UPDATE "RepairTickets"
            SET "PaidAtUtc" = {paidAtUtc}
            WHERE "Id" = {ticketId}
            """,
            cancellationToken);
    }

    private sealed class RepairTicketPaymentExtrasRow
    {
        public decimal AmountPaidDebit { get; set; }
        public Guid? PaymentCrmCustomerId { get; set; }
        public DateTimeOffset? PaidAtUtc { get; set; }
        public Guid? DebitPlanId { get; set; }
        public Guid? DebitScheduleItemId { get; set; }
        public Guid? DebitJournalEntryId { get; set; }
        public bool DebitJournalStandalone { get; set; }
    }

    private sealed class RepairTicketPaymentExtrasAllRow
    {
        public Guid Id { get; set; }
        public decimal AmountPaidDebit { get; set; }
        public Guid? PaymentCrmCustomerId { get; set; }
        public DateTimeOffset? PaidAtUtc { get; set; }
    }
}

public readonly record struct RepairTicketPaymentExtras(
    decimal AmountPaidDebit,
    Guid? PaymentCrmCustomerId,
    DateTimeOffset? PaidAtUtc,
    Guid? DebitPlanId = null,
    Guid? DebitScheduleItemId = null,
    Guid? DebitJournalEntryId = null,
    bool DebitJournalStandalone = false)
{
    public static RepairTicketPaymentExtras Empty => new(0m, null, null);
}
