using Biktal.Domain.Repairs;
using Biktal.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Biktal.WebMVC.Services;

/// <summary>
/// Removes cancelled repair tickets one week after they were marked cancelled.
/// </summary>
public sealed class CancelledRepairCleanupService
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private readonly ApplicationDbContext _db;
    private readonly RepairTicketPartsService _repairParts;
    private readonly RepairDebitAccountService _repairDebits;
    private readonly ILogger<CancelledRepairCleanupService> _logger;

    public CancelledRepairCleanupService(
        ApplicationDbContext db,
        RepairTicketPartsService repairParts,
        RepairDebitAccountService repairDebits,
        ILogger<CancelledRepairCleanupService> logger)
    {
        _db = db;
        _repairParts = repairParts;
        _repairDebits = repairDebits;
        _logger = logger;
    }

    public async Task<int> PurgeExpiredAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now - Retention;
        var cancelled = await _db.RepairTickets
            .Where(t => t.Status == RepairTicketStatus.Cancelled)
            .ToListAsync(cancellationToken);

        if (cancelled.Count == 0)
            return 0;

        var expired = new List<RepairTicket>();
        var stamped = false;
        foreach (var ticket in cancelled)
        {
            if (ticket.ModifiedAtUtc is not DateTimeOffset cancelledAt)
            {
                ticket.ModifiedAtUtc = now;
                stamped = true;
                continue;
            }

            if (cancelledAt <= cutoff)
                expired.Add(ticket);
        }

        if (expired.Count == 0)
        {
            if (stamped)
                await _db.SaveChangesAsync(cancellationToken);
            return 0;
        }

        foreach (var ticket in expired.ToList())
        {
            var restored = await _repairParts.RestoreConsumedStockAsync(
                ticket.Id,
                $"Cancelled repair {ticket.TicketNumber} expired",
                cancellationToken);
            if (!restored.Success)
            {
                _logger.LogWarning(
                    "Skipped purge of cancelled repair {TicketNumber}: {Error}",
                    ticket.TicketNumber,
                    restored.Message);
                expired.Remove(ticket);
                continue;
            }

            var debitSync = await _repairDebits.SyncAsync(ticket, 0m, null, cancellationToken);
            if (!debitSync.Success)
            {
                _logger.LogWarning(
                    "Skipped purge of cancelled repair {TicketNumber}: {Error}",
                    ticket.TicketNumber,
                    debitSync.Error);
                expired.Remove(ticket);
            }
        }

        if (expired.Count == 0)
        {
            if (stamped)
                await _db.SaveChangesAsync(cancellationToken);
            return 0;
        }

        _db.RepairTickets.RemoveRange(expired);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation(
            "Removed {Count} cancelled repair ticket(s) older than {Days} days.",
            expired.Count,
            Retention.TotalDays);
        return expired.Count;
    }
}
