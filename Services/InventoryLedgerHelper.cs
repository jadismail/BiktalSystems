using Biktal.Domain.Inventory;
using Biktal.Infrastructure.Inventory;
using Biktal.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Biktal.WebMVC.Services;

/// <summary>
/// Web-layer guards around inventory movements: retry on number collisions,
/// atomic PO receive, and stock changes that must stay on the movement ledger.
/// </summary>
public sealed class InventoryLedgerHelper
{
    private readonly ApplicationDbContext _db;
    private readonly InventoryMovementService _movements;

    public InventoryLedgerHelper(ApplicationDbContext db, InventoryMovementService movements)
    {
        _db = db;
        _movements = movements;
    }

    public async Task<InventoryMovementResult> RecordWithRetryAsync(
        InventoryMovementCommand command,
        CancellationToken cancellationToken = default)
    {
        const int maxAttempts = 5;
        InventoryMovementResult? last = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                last = await _movements.RecordAsync(command, cancellationToken);
                if (last.Success || attempt == maxAttempts)
                    return last;

                // Non-transient business failure — do not retry.
                _db.ChangeTracker.Clear();
                return last;
            }
            catch (DbUpdateException) when (attempt < maxAttempts)
            {
                _db.ChangeTracker.Clear();
            }
        }

        return last ?? InventoryMovementResult.Fail("Could not record movement after retries.");
    }

    public Task<InventoryMovementResult> RecordAdjustmentWithRetryAsync(
        Guid catalogProductId,
        int previousQuantity,
        int newQuantity,
        string? notes,
        CancellationToken cancellationToken = default)
    {
        var delta = newQuantity - previousQuantity;
        if (delta == 0)
            return Task.FromResult(InventoryMovementResult.Fail("Quantity unchanged — no movement recorded."));

        return RecordWithRetryAsync(new InventoryMovementCommand
        {
            Type = InventoryMovementType.Adjustment,
            CatalogProductId = catalogProductId,
            Quantity = Math.Abs(delta),
            AdjustmentIncrease = delta > 0,
            Notes = notes ?? $"Count adjustment {previousQuantity:N0} → {newQuantity:N0}"
        }, cancellationToken);
    }

    /// <summary>
    /// Atomically claims receive quantity on a PO line, then posts a Purchase movement.
    /// Rolls back the claim if the movement fails.
    /// </summary>
    public async Task<(bool Success, string? Error, InventoryMovementResult? Movement, PurchaseOrder? Po)>
        ReceivePurchaseOrderLineAtomicAsync(
            Guid lineId,
            int quantity,
            CancellationToken cancellationToken = default)
    {
        if (quantity <= 0 || quantity > 99_999_999)
            return (false, "Receive quantity must be between 1 and 99,999,999.", null, null);

        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var claimed = await _db.PurchaseOrderLines
                .Where(l => l.Id == lineId && l.QuantityReceived + quantity <= l.QuantityOrdered)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(l => l.QuantityReceived, l => l.QuantityReceived + quantity),
                    cancellationToken);

            if (claimed != 1)
            {
                await tx.RollbackAsync(cancellationToken);
                return (false, "Cannot receive that quantity — remaining qty may have changed. Refresh and try again.", null, null);
            }

            // ExecuteUpdate writes the received qty without refreshing entities already tracked
            // by this request. Clear them so the completion check sees the saved quantities.
            _db.ChangeTracker.Clear();

            var line = await _db.PurchaseOrderLines
                .Include(l => l.PurchaseOrder)
                .ThenInclude(p => p.Lines)
                .Include(l => l.CatalogProduct)
                .FirstOrDefaultAsync(l => l.Id == lineId, cancellationToken);

            if (line is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return (false, "PO line not found.", null, null);
            }

            var po = line.PurchaseOrder;
            if (po.Status != PurchaseOrderStatus.Open)
            {
                await tx.RollbackAsync(cancellationToken);
                return (false, "Receiving is only allowed while the PO is open.", null, null);
            }

            po.ModifiedAtUtc = DateTimeOffset.UtcNow;
            if (po.Lines.All(l => l.QuantityReceived >= l.QuantityOrdered))
                po.Status = PurchaseOrderStatus.Received;

            await _db.SaveChangesAsync(cancellationToken);

            var move = await RecordWithRetryAsync(new InventoryMovementCommand
            {
                Type = InventoryMovementType.Purchase,
                CatalogProductId = line.CatalogProductId,
                Quantity = quantity,
                UnitCost = line.UnitCost,
                SourceReference = po.PoNumber,
                Notes = $"PO line receive · line {line.Id:N} · {line.CatalogProduct.Sku}"
            }, cancellationToken);

            if (!move.Success)
            {
                await tx.RollbackAsync(cancellationToken);
                _db.ChangeTracker.Clear();
                return (false, move.Error, move, null);
            }

            // Weighted-average product cost after receipt (stock already includes this qty).
            var product = await _db.CatalogProducts.FirstOrDefaultAsync(p => p.Id == line.CatalogProductId, cancellationToken);
            if (product is not null)
            {
                var onHand = product.StockQuantity;
                var priorOnHand = onHand - quantity;
                if (onHand > 0 && priorOnHand >= 0)
                {
                    var priorValue = priorOnHand * product.Cost;
                    var receiptValue = quantity * line.UnitCost;
                    product.Cost = decimal.Round(
                        (priorValue + receiptValue) / onHand,
                        2,
                        MidpointRounding.AwayFromZero);
                    product.ModifiedAtUtc = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(cancellationToken);
                }
            }

            await tx.CommitAsync(cancellationToken);
            return (true, null, move, po);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            _db.ChangeTracker.Clear();
            throw;
        }
    }

    /// <summary>
    /// After Excel import overwrote stock, reverse those writes into proper adjustments.
    /// </summary>
    public async Task ReconcileImportStockAsync(
        IReadOnlyDictionary<string, int> stockBeforeBySkuUpper,
        CancellationToken cancellationToken = default)
    {
        var products = await _db.CatalogProducts.ToListAsync(cancellationToken);
        foreach (var product in products)
        {
            var key = product.Sku.Trim().ToUpperInvariant();
            stockBeforeBySkuUpper.TryGetValue(key, out var previous);
            var target = product.StockQuantity;
            if (target == previous)
                continue;

            product.StockQuantity = previous;
            product.ModifiedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);

            var result = await RecordAdjustmentWithRetryAsync(
                product.Id,
                previous,
                target,
                "Excel import stock",
                cancellationToken);

            if (!result.Success)
            {
                // Leave catalog at the imported target if the ledger post failed.
                product.StockQuantity = target;
                product.ModifiedAtUtc = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
            }
        }
    }
}
