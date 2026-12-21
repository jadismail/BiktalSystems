using Biktal.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Biktal.WebMVC.Services;

/// <summary>
/// Persists repair debit draft fields that are not yet on the domain <c>RepairTicket</c> type.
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
            """,
            cancellationToken);
    }

    public async Task<RepairTicketPaymentExtras> LoadAsync(Guid ticketId, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);

        var rows = await _db.Database
            .SqlQuery<RepairTicketPaymentExtrasRow>($"""
                SELECT "AmountPaidDebit" AS "AmountPaidDebit", "PaymentCrmCustomerId" AS "PaymentCrmCustomerId"
                FROM "RepairTickets"
                WHERE "Id" = {ticketId}
                """)
            .ToListAsync(cancellationToken);

        var row = rows.FirstOrDefault();
        if (row is null)
            return RepairTicketPaymentExtras.Empty;

        return new RepairTicketPaymentExtras(row.AmountPaidDebit, row.PaymentCrmCustomerId);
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

    private sealed class RepairTicketPaymentExtrasRow
    {
        public decimal AmountPaidDebit { get; set; }
        public Guid? PaymentCrmCustomerId { get; set; }
    }
}

public readonly record struct RepairTicketPaymentExtras(decimal AmountPaidDebit, Guid? PaymentCrmCustomerId)
{
    public static RepairTicketPaymentExtras Empty => new(0m, null);
}
