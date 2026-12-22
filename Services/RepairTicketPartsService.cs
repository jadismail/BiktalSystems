using Biktal.Domain.Inventory;
using Biktal.Domain.Repairs;
using Biktal.Infrastructure.Persistence;
using Biktal.WebMVC.Models;
using Microsoft.EntityFrameworkCore;

namespace Biktal.WebMVC.Services;

/// <summary>
/// Repair ticket part lines live outside the compiled domain model. Adding a part
/// consumes inventory stock; removing or cancelling restores it.
/// </summary>
public sealed class RepairTicketPartsService
{
    private readonly ApplicationDbContext _db;
    private readonly InventoryLedgerHelper _ledger;

    public RepairTicketPartsService(ApplicationDbContext db, InventoryLedgerHelper ledger)
    {
        _db = db;
        _ledger = ledger;
    }

    public async Task EnsureReadyAsync(CancellationToken cancellationToken = default)
    {
        await _db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "RepairTicketParts" (
                "Id" uuid NOT NULL,
                "RepairTicketId" uuid NOT NULL,
                "CatalogProductId" uuid NULL,
                "Sku" character varying(96) NOT NULL,
                "ProductName" character varying(256) NOT NULL,
                "Quantity" integer NOT NULL,
                "UnitCost" numeric(18,2) NOT NULL,
                "LineCost" numeric(18,2) NOT NULL,
                "UnitPrice" numeric(18,2) NOT NULL DEFAULT 0,
                "LinePrice" numeric(18,2) NOT NULL DEFAULT 0,
                "StockConsumed" boolean NOT NULL DEFAULT TRUE,
                "CreatedAtUtc" timestamp with time zone NOT NULL,
                CONSTRAINT "PK_RepairTicketParts" PRIMARY KEY ("Id"),
                CONSTRAINT "FK_RepairTicketParts_RepairTickets_RepairTicketId"
                    FOREIGN KEY ("RepairTicketId") REFERENCES "RepairTickets" ("Id") ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS "IX_RepairTicketParts_RepairTicketId"
                ON "RepairTicketParts" ("RepairTicketId");
            """,
            cancellationToken);

        await _db.Database.ExecuteSqlRawAsync(
            """
            ALTER TABLE "RepairTicketParts" ADD COLUMN IF NOT EXISTS "UnitPrice" numeric(18,2) NOT NULL DEFAULT 0;
            ALTER TABLE "RepairTicketParts" ADD COLUMN IF NOT EXISTS "LinePrice" numeric(18,2) NOT NULL DEFAULT 0;
            UPDATE "RepairTicketParts" AS rtp
            SET "UnitPrice" = ROUND(COALESCE(cp."Price", rtp."UnitCost"), 2),
                "LinePrice" = ROUND(COALESCE(cp."Price", rtp."UnitCost") * rtp."Quantity", 2)
            FROM "CatalogProducts" AS cp
            WHERE rtp."CatalogProductId" = cp."Id"
              AND rtp."UnitPrice" = 0
              AND rtp."LinePrice" = 0;
            UPDATE "RepairTicketParts"
            SET "UnitPrice" = "UnitCost",
                "LinePrice" = "LineCost"
            WHERE "CatalogProductId" IS NULL
              AND "UnitPrice" = 0
              AND "LinePrice" = 0;
            """,
            cancellationToken);

        await EnsureRepairPartsCategoryAsync(cancellationToken);
    }

    public async Task EnsureRepairPartsCategoryAsync(CancellationToken cancellationToken = default)
    {
        var exists = await _db.CatalogCategories.AnyAsync(
            c => c.Name.ToUpper() == RepairPartsCatalog.CategoryName.ToUpperInvariant(),
            cancellationToken);
        if (exists)
            return;

        var maxSort = await _db.CatalogCategories.AnyAsync(cancellationToken)
            ? await _db.CatalogCategories.MaxAsync(c => c.SortOrder, cancellationToken)
            : 0;

        _db.CatalogCategories.Add(new CatalogCategory
        {
            Id = Guid.NewGuid(),
            Name = RepairPartsCatalog.CategoryName,
            Description = RepairPartsCatalog.CategoryDescription,
            SortOrder = maxSort + 10,
            CreatedAtUtc = DateTimeOffset.UtcNow
        });
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<RepairPartOptionViewModel>> LoadCatalogAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken);

        return await _db.CatalogProducts.AsNoTracking()
            .Where(p => p.Category.ToUpper() == RepairPartsCatalog.CategoryName.ToUpperInvariant())
            .OrderBy(p => p.Name)
            .Select(p => new RepairPartOptionViewModel
            {
                Id = p.Id,
                Name = p.Name,
                Sku = p.Sku,
                Barcode = p.Barcode,
                Cost = p.Cost,
                Price = p.Price,
                Stock = p.StockQuantity
            })
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<RepairTicketPartLineViewModel>> LoadLinesAsync(
        Guid ticketId,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken);

        var rows = await _db.Database
            .SqlQuery<RepairTicketPartLineRow>($"""
                SELECT "Id" AS "Id",
                       "CatalogProductId" AS "CatalogProductId",
                       "Sku" AS "Sku",
                       "ProductName" AS "ProductName",
                       "Quantity" AS "Quantity",
                       "UnitCost" AS "UnitCost",
                       "LineCost" AS "LineCost",
                       "UnitPrice" AS "UnitPrice",
                       "LinePrice" AS "LinePrice",
                       "StockConsumed" AS "StockConsumed"
                FROM "RepairTicketParts"
                WHERE "RepairTicketId" = {ticketId}
                ORDER BY "CreatedAtUtc", "ProductName"
                """)
            .ToListAsync(cancellationToken);

        return rows.Select(r => new RepairTicketPartLineViewModel
        {
            Id = r.Id,
            CatalogProductId = r.CatalogProductId,
            Sku = r.Sku,
            ProductName = r.ProductName,
            Quantity = r.Quantity,
            UnitCost = r.UnitCost,
            LineCost = r.LineCost,
            UnitPrice = r.UnitPrice,
            LinePrice = r.LinePrice,
            StockConsumed = r.StockConsumed
        }).ToList();
    }

    public async Task<RepairTicketPartsResult> AddAsync(
        Guid ticketId,
        Guid catalogProductId,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken);

        var ticket = await LoadMutableTicketAsync(ticketId, cancellationToken);
        if (ticket.Error is not null)
            return RepairTicketPartsResult.Fail(ticket.Error);

        var product = await _db.CatalogProducts.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == catalogProductId, cancellationToken);
        if (product is null)
            return RepairTicketPartsResult.Fail("That inventory item was not found.");

        if (!RepairPartsCatalog.IsRepairPartsCategory(product.Category))
            return RepairTicketPartsResult.Fail("Only items in the Repair Parts category can be added to a repair ticket.");

        var lines = await LoadLinesAsync(ticketId, cancellationToken);
        var existing = lines.FirstOrDefault(l => l.CatalogProductId == catalogProductId);
        var nextQty = (existing?.Quantity ?? 0) + 1;
        return await SetLineQuantityCoreAsync(ticket.Ticket!, product, existing, nextQty, cancellationToken);
    }

    public async Task<RepairTicketPartsResult> SetQuantityAsync(
        Guid ticketId,
        Guid lineId,
        int quantity,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken);

        var ticket = await LoadMutableTicketAsync(ticketId, cancellationToken);
        if (ticket.Error is not null)
            return RepairTicketPartsResult.Fail(ticket.Error);

        if (quantity < 1)
            return await RemoveAsync(ticketId, lineId, cancellationToken);

        var lines = await LoadLinesAsync(ticketId, cancellationToken);
        var line = lines.FirstOrDefault(l => l.Id == lineId);
        if (line is null)
            return RepairTicketPartsResult.Fail("That repair part is not on this ticket.");

        if (line.CatalogProductId is not Guid productId)
            return RepairTicketPartsResult.Fail("This part is no longer linked to inventory, so quantity cannot change.");

        var product = await _db.CatalogProducts.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == productId, cancellationToken);
        if (product is null)
            return RepairTicketPartsResult.Fail("That inventory item was not found.");

        if (!RepairPartsCatalog.IsRepairPartsCategory(product.Category) && quantity > line.Quantity)
            return RepairTicketPartsResult.Fail("Only items in the Repair Parts category can be added to a repair ticket.");

        return await SetLineQuantityCoreAsync(ticket.Ticket!, product, line, quantity, cancellationToken);
    }

    public async Task<RepairTicketPartsResult> RemoveAsync(
        Guid ticketId,
        Guid lineId,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken);

        var ticket = await LoadMutableTicketAsync(ticketId, cancellationToken);
        if (ticket.Error is not null)
            return RepairTicketPartsResult.Fail(ticket.Error);

        var lines = await LoadLinesAsync(ticketId, cancellationToken);
        var line = lines.FirstOrDefault(l => l.Id == lineId);
        if (line is null)
            return RepairTicketPartsResult.Fail("That repair part is not on this ticket.");

        if (line.StockConsumed && line.CatalogProductId is Guid productId && line.Quantity > 0)
        {
            var restore = await AdjustStockAsync(
                productId,
                line.Quantity,
                $"Returned from repair {ticket.Ticket!.TicketNumber}",
                cancellationToken);
            if (!restore.Success)
                return RepairTicketPartsResult.Fail(restore.Error ?? "Could not restore inventory stock.");
        }

        await _db.Database.ExecuteSqlAsync(
            $"""DELETE FROM "RepairTicketParts" WHERE "Id" = {lineId} AND "RepairTicketId" = {ticketId}""",
            cancellationToken);

        await RecalcPartsCostAsync(ticketId, cancellationToken);
        return RepairTicketPartsResult.Ok($"Removed {line.ProductName}.");
    }

    public async Task<RepairTicketPartsResult> RestoreConsumedStockAsync(
        Guid ticketId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken);

        var lines = await LoadLinesAsync(ticketId, cancellationToken);
        foreach (var line in lines.Where(l => l.StockConsumed && l.CatalogProductId is not null && l.Quantity > 0))
        {
            var restore = await AdjustStockAsync(
                line.CatalogProductId!.Value,
                line.Quantity,
                reason,
                cancellationToken);
            if (!restore.Success)
                return RepairTicketPartsResult.Fail(restore.Error ?? $"Could not restore stock for {line.ProductName}.");

            await _db.Database.ExecuteSqlAsync(
                $"""UPDATE "RepairTicketParts" SET "StockConsumed" = FALSE WHERE "Id" = {line.Id}""",
                cancellationToken);
        }

        return RepairTicketPartsResult.Ok(null);
    }

    public async Task<RepairTicketPartsResult> ConsumeListedStockAsync(
        Guid ticketId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken);

        var lines = await LoadLinesAsync(ticketId, cancellationToken);
        foreach (var line in lines.Where(l => !l.StockConsumed && l.Quantity > 0))
        {
            if (line.CatalogProductId is not Guid productId)
                return RepairTicketPartsResult.Fail($"{line.ProductName} is no longer in inventory.");

            var product = await _db.CatalogProducts.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == productId, cancellationToken);
            if (product is null)
                return RepairTicketPartsResult.Fail($"{line.ProductName} is no longer in inventory.");
            if (product.StockQuantity < line.Quantity)
                return RepairTicketPartsResult.Fail(
                    $"Not enough stock for {line.ProductName} ({product.StockQuantity} on hand).");

            var consume = await AdjustStockAsync(productId, -line.Quantity, reason, cancellationToken);
            if (!consume.Success)
                return RepairTicketPartsResult.Fail(consume.Error ?? $"Could not take {line.ProductName} from inventory.");

            await _db.Database.ExecuteSqlAsync(
                $"""UPDATE "RepairTicketParts" SET "StockConsumed" = TRUE WHERE "Id" = {line.Id}""",
                cancellationToken);
        }

        return RepairTicketPartsResult.Ok(null);
    }

    private async Task<RepairTicketPartsResult> SetLineQuantityCoreAsync(
        RepairTicket ticket,
        CatalogProduct product,
        RepairTicketPartLineViewModel? existing,
        int quantity,
        CancellationToken cancellationToken)
    {
        if (quantity > 999)
            return RepairTicketPartsResult.Fail("Quantity must be 999 or fewer.");

        var currentQty = existing?.Quantity ?? 0;
        var delta = quantity - currentQty;
        var unitCost = existing?.UnitCost ?? decimal.Round(product.Cost, 2, MidpointRounding.AwayFromZero);
        var unitPrice = existing is { UnitPrice: > 0m }
            ? existing.UnitPrice
            : decimal.Round(product.Price, 2, MidpointRounding.AwayFromZero);
        var nextLineCost = decimal.Round(unitCost * quantity, 2, MidpointRounding.AwayFromZero);
        var nextLinePrice = decimal.Round(unitPrice * quantity, 2, MidpointRounding.AwayFromZero);
        var otherCost = (await LoadLinesAsync(ticket.Id, cancellationToken))
            .Where(l => existing is null || l.Id != existing.Id)
            .Sum(l => l.LineCost);
        var nextTotal = decimal.Round(otherCost + nextLineCost, 2, MidpointRounding.AwayFromZero);

        if (ticket.EstimatedPrice is decimal quote && nextTotal > quote)
            return RepairTicketPartsResult.Fail("Parts cost cannot exceed the customer quote.");

        var consumeStock = ticket.Status != RepairTicketStatus.Cancelled;
        if (consumeStock && delta > 0)
        {
            var fresh = await _db.CatalogProducts.AsNoTracking()
                .Where(p => p.Id == product.Id)
                .Select(p => p.StockQuantity)
                .FirstAsync(cancellationToken);
            if (fresh < delta)
                return RepairTicketPartsResult.Fail($"Not enough stock for {product.Name} ({fresh} on hand).");
        }

        if (consumeStock && delta != 0)
        {
            var moved = await AdjustStockAsync(
                product.Id,
                -delta,
                delta > 0
                    ? $"Used on repair {ticket.TicketNumber}"
                    : $"Returned from repair {ticket.TicketNumber}",
                cancellationToken);
            if (!moved.Success)
                return RepairTicketPartsResult.Fail(moved.Error ?? "Could not update inventory stock.");
        }

        if (existing is null)
        {
            var lineId = Guid.NewGuid();
            var consumed = consumeStock;
            var now = DateTimeOffset.UtcNow;
            await _db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO "RepairTicketParts"
                    ("Id", "RepairTicketId", "CatalogProductId", "Sku", "ProductName", "Quantity", "UnitCost", "LineCost", "UnitPrice", "LinePrice", "StockConsumed", "CreatedAtUtc")
                VALUES
                    ({lineId}, {ticket.Id}, {product.Id}, {product.Sku}, {product.Name}, {quantity}, {unitCost}, {nextLineCost}, {unitPrice}, {nextLinePrice}, {consumed}, {now})
                """,
                cancellationToken);
        }
        else
        {
            await _db.Database.ExecuteSqlAsync(
                $"""
                UPDATE "RepairTicketParts"
                SET "Quantity" = {quantity},
                    "LineCost" = {nextLineCost},
                    "UnitPrice" = {unitPrice},
                    "LinePrice" = {nextLinePrice},
                    "StockConsumed" = {consumeStock || existing.StockConsumed}
                WHERE "Id" = {existing.Id}
                """,
                cancellationToken);
        }

        await RecalcPartsCostAsync(ticket.Id, cancellationToken);
        return RepairTicketPartsResult.Ok(
            existing is null ? $"Added {product.Name}." : $"Updated {product.Name} quantity.");
    }

    private async Task RecalcPartsCostAsync(Guid ticketId, CancellationToken cancellationToken)
    {
        var ticket = await _db.RepairTickets.FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
        if (ticket is null)
            return;

        var lines = await LoadLinesAsync(ticket.Id, cancellationToken);
        ticket.PartsCost = lines.Count == 0
            ? null
            : decimal.Round(lines.Sum(l => l.LineCost), 2, MidpointRounding.AwayFromZero);
        if (ticket.Status != RepairTicketStatus.Cancelled)
            ticket.ModifiedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task<(RepairTicket? Ticket, string? Error)> LoadMutableTicketAsync(
        Guid ticketId,
        CancellationToken cancellationToken)
    {
        var ticket = await _db.RepairTickets.FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
        if (ticket is null)
            return (null, "Repair ticket not found.");
        if (ticket.JournalEntryId is not null)
            return (null, "Parts are locked after the repair was posted to Accounts.");
        if (ticket.Status == RepairTicketStatus.Delivered)
            return (null, "Parts cannot change after the repair is delivered.");
        return (ticket, null);
    }

    private async Task<(bool Success, string? Error)> AdjustStockAsync(
        Guid catalogProductId,
        int delta,
        string notes,
        CancellationToken cancellationToken)
    {
        if (delta == 0)
            return (true, null);

        var previous = await _db.CatalogProducts.AsNoTracking()
            .Where(p => p.Id == catalogProductId)
            .Select(p => (int?)p.StockQuantity)
            .FirstOrDefaultAsync(cancellationToken);
        if (previous is null)
            return (false, "That inventory item was not found.");

        var next = previous.Value + delta;
        if (next < 0)
            return (false, "Not enough stock for this repair part.");

        var result = await _ledger.RecordAdjustmentWithRetryAsync(
            catalogProductId,
            previous.Value,
            next,
            notes,
            cancellationToken);
        return (result.Success, result.Error);
    }

    private sealed class RepairTicketPartLineRow
    {
        public Guid Id { get; set; }
        public Guid? CatalogProductId { get; set; }
        public string Sku { get; set; } = string.Empty;
        public string ProductName { get; set; } = string.Empty;
        public int Quantity { get; set; }
        public decimal UnitCost { get; set; }
        public decimal LineCost { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal LinePrice { get; set; }
        public bool StockConsumed { get; set; }
    }
}

public readonly record struct RepairTicketPartsResult(bool Success, string? Message)
{
    public static RepairTicketPartsResult Ok(string? message) => new(true, message);

    public static RepairTicketPartsResult Fail(string message) => new(false, message);
}
