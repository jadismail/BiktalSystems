using Biktal.Domain.Inventory;
using Biktal.Domain.Repairs;
using Biktal.Infrastructure.Persistence;
using Biktal.WebMVC.Models;
using Biktal.WebMVC.Security;
using Biktal.WebMVC.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Biktal.WebMVC.Controllers;

[Authorize]
public sealed class InsightsController : Controller
{
    private readonly ApplicationDbContext _db;
    private readonly KatshSaleHistoryStore _katshSales;

    public InsightsController(ApplicationDbContext db, KatshSaleHistoryStore katshSales)
    {
        _db = db;
        _katshSales = katshSales;
    }

    private static (DateTimeOffset MonthStart, DateOnly Today, string PeriodLabel) CurrentMonthPeriod()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var monthStart = new DateTimeOffset(today.Year, today.Month, 1, 0, 0, 0, TimeSpan.Zero);
        return (monthStart, today, $"{today:MMMM yyyy} (MTD)");
    }

    /// <summary>UTC instant for local midnight on <paramref name="day"/> (store timezone).</summary>
    private static DateTimeOffset LocalDayStartUtc(DateOnly day)
    {
        var localMidnight = new DateTime(day.Year, day.Month, day.Day, 0, 0, 0, DateTimeKind.Unspecified);
        var utc = TimeZoneInfo.ConvertTimeToUtc(localMidnight, TimeZoneInfo.Local);
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }

    private static DateTimeOffset LocalDayEndUtc(DateOnly day) => LocalDayStartUtc(day.AddDays(1));

    private static DateTimeOffset DayStartUtc(DateOnly day) =>
        new(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset DayEndUtc(DateOnly day) => DayStartUtc(day.AddDays(1));

    private sealed record PosSaleRow(DateTimeOffset CompletedAtUtc, decimal TotalAmount);

    private sealed record PosLineRow(
        DateTimeOffset CompletedAtUtc,
        decimal LineTotal,
        decimal LineCostTotal,
        int Quantity,
        string Category,
        string BrandName);

    private sealed record RepairRow(DateTimeOffset ModifiedAtUtc, decimal Revenue, decimal PartsCost);

    private sealed record ExpenseRow(DateOnly ExpenseDate, decimal Amount);

    private sealed record CustomerReturnRow(
        DateTimeOffset CreatedAtUtc,
        string MovementNumber,
        string? SourceReference,
        string ProductName,
        decimal Revenue,
        decimal Cost,
        int Quantity,
        string Category,
        string BrandName);

    private sealed record PeriodData(
        List<PosSaleRow> PosSales,
        List<PosLineRow> PosLines,
        List<RepairRow> Repairs,
        List<ExpenseRow> Expenses,
        List<CustomerReturnRow> CustomerReturns);

    private async Task<PeriodData> LoadPeriodAsync(
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        DateOnly startDate,
        DateOnly endDateInclusive,
        CancellationToken cancellationToken)
    {
        var posSales = await _db.PosSales.AsNoTracking()
            .Where(s => s.CompletedAtUtc >= startUtc && s.CompletedAtUtc < endUtc)
            .Select(s => new PosSaleRow(s.CompletedAtUtc, s.TotalAmount))
            .ToListAsync(cancellationToken);

        var posLines = await (
            from line in _db.PosSaleLines.AsNoTracking()
            join sale in _db.PosSales.AsNoTracking() on line.PosSaleId equals sale.Id
            join product in _db.CatalogProducts.AsNoTracking() on line.CatalogProductId equals product.Id into products
            from product in products.DefaultIfEmpty()
            join brand in _db.CatalogBrands.AsNoTracking() on product!.BrandId equals brand.Id into brands
            from brand in brands.DefaultIfEmpty()
            where sale.CompletedAtUtc >= startUtc && sale.CompletedAtUtc < endUtc
            select new PosLineRow(
                sale.CompletedAtUtc,
                line.LineTotal,
                line.LineCostTotal,
                line.Quantity,
                product != null ? product.Category : "Uncategorized",
                brand != null ? brand.Name : "No brand"))
            .ToListAsync(cancellationToken);

        var repairs = await _db.RepairTickets.AsNoTracking()
            .Where(t => t.Status == RepairTicketStatus.Delivered)
            .Select(t => new { DeliveredAt = t.ModifiedAtUtc ?? t.CreatedAtUtc, t.EstimatedPrice, t.PartsCost })
            .Where(t => t.DeliveredAt >= startUtc && t.DeliveredAt < endUtc)
            .Select(t => new RepairRow(t.DeliveredAt, t.EstimatedPrice ?? 0m, t.PartsCost ?? 0m))
            .ToListAsync(cancellationToken);

        var expenses = await _db.FinanceExpenses.AsNoTracking()
            .Where(e => e.ExpenseDate >= startDate && e.ExpenseDate <= endDateInclusive)
            .Select(e => new ExpenseRow(e.ExpenseDate, e.Amount))
            .ToListAsync(cancellationToken);

        var customerReturns = await LoadCustomerReturnsAsync(startUtc, endUtc, cancellationToken);

        return new PeriodData(posSales, posLines, repairs, expenses, customerReturns);
    }

    private async Task<List<CustomerReturnRow>> LoadCustomerReturnsAsync(
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        CancellationToken cancellationToken)
    {
        var movements = await (
            from movement in _db.InventoryMovements.AsNoTracking()
            join product in _db.CatalogProducts.AsNoTracking() on movement.CatalogProductId equals product.Id into products
            from product in products.DefaultIfEmpty()
            join brand in _db.CatalogBrands.AsNoTracking() on product!.BrandId equals brand.Id into brands
            from brand in brands.DefaultIfEmpty()
            where movement.Type == InventoryMovementType.CustomerReturn
                  && movement.CreatedAtUtc >= startUtc
                  && movement.CreatedAtUtc < endUtc
            select new
            {
                movement.CreatedAtUtc,
                movement.MovementNumber,
                movement.SourceReference,
                ProductName = movement.ProductName ?? (product != null ? product.Name : "Returned product"),
                movement.CatalogProductId,
                movement.Quantity,
                movement.TotalCost,
                movement.JournalEntryId,
                Category = product != null ? product.Category : "Uncategorized",
                BrandName = brand != null ? brand.Name : "No brand"
            })
            .ToListAsync(cancellationToken);

        if (movements.Count == 0)
            return [];

        var journalIds = movements
            .Where(m => m.JournalEntryId is Guid)
            .Select(m => m.JournalEntryId!.Value)
            .Distinct()
            .ToList();

        var refundByJournal = journalIds.Count == 0
            ? new Dictionary<Guid, decimal>()
            : await (
                from line in _db.JournalEntryLines.AsNoTracking()
                join account in _db.GeneralLedgerAccounts.AsNoTracking() on line.GeneralLedgerAccountId equals account.Id
                where journalIds.Contains(line.JournalEntryId) && account.AccountCode == "4000"
                group line by line.JournalEntryId
                into g
                select new { JournalEntryId = g.Key, Refund = g.Sum(x => x.DebitAmount) })
                .ToDictionaryAsync(x => x.JournalEntryId, x => x.Refund, cancellationToken);

        var saleNumbers = movements
            .Select(m => m.SourceReference)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var saleLines = saleNumbers.Count == 0
            ? []
            : await (
                from line in _db.PosSaleLines.AsNoTracking()
                join sale in _db.PosSales.AsNoTracking() on line.PosSaleId equals sale.Id
                where saleNumbers.Contains(sale.SaleNumber)
                select new
                {
                    sale.SaleNumber,
                    line.CatalogProductId,
                    line.Quantity,
                    line.UnitPrice,
                    line.LineTotal
                })
                .ToListAsync(cancellationToken);

        return movements.Select(m =>
        {
            var refund = m.JournalEntryId is Guid journalId && refundByJournal.TryGetValue(journalId, out var posted)
                ? posted
                : 0m;
            if (refund <= 0m && !string.IsNullOrWhiteSpace(m.SourceReference) && m.CatalogProductId is Guid productId)
            {
                var saleLine = saleLines.FirstOrDefault(l =>
                    string.Equals(l.SaleNumber, m.SourceReference.Trim(), StringComparison.OrdinalIgnoreCase)
                    && l.CatalogProductId == productId);
                if (saleLine is not null)
                {
                    var unit = saleLine.Quantity > 0 ? saleLine.LineTotal / saleLine.Quantity : saleLine.UnitPrice;
                    refund = unit * m.Quantity;
                }
            }

            return new CustomerReturnRow(
                m.CreatedAtUtc,
                m.MovementNumber,
                m.SourceReference,
                m.ProductName,
                refund,
                m.TotalCost,
                m.Quantity,
                string.IsNullOrWhiteSpace(m.Category) ? "Uncategorized" : m.Category,
                string.IsNullOrWhiteSpace(m.BrandName) ? "No brand" : m.BrandName);
        }).ToList();
    }

    private static decimal NetPosRevenue(PeriodData data) =>
        data.PosSales.Sum(x => x.TotalAmount) - data.CustomerReturns.Sum(x => x.Revenue);

    private static decimal NetProductCost(PeriodData data) =>
        data.PosLines.Sum(x => x.LineCostTotal) - data.CustomerReturns.Sum(x => x.Cost);

    private static List<InsightsBreakdownRowViewModel> ApplyReturnsToBreakdown(
        List<InsightsBreakdownRowViewModel> rows,
        IEnumerable<CustomerReturnRow> returns,
        Func<CustomerReturnRow, string> keySelector)
    {
        var map = rows.ToDictionary(
            r => r.Label,
            r => new InsightsBreakdownRowViewModel
            {
                Label = r.Label,
                Revenue = r.Revenue,
                Cost = r.Cost,
                UnitsSold = r.UnitsSold
            },
            StringComparer.OrdinalIgnoreCase);

        foreach (var group in returns.GroupBy(keySelector, StringComparer.OrdinalIgnoreCase))
        {
            var label = string.IsNullOrWhiteSpace(group.Key) ? "Uncategorized" : group.Key;
            map.TryGetValue(label, out var existing);
            map[label] = new InsightsBreakdownRowViewModel
            {
                Label = existing?.Label ?? label,
                Revenue = (existing?.Revenue ?? 0m) - group.Sum(x => x.Revenue),
                Cost = (existing?.Cost ?? 0m) - group.Sum(x => x.Cost),
                UnitsSold = (existing?.UnitsSold ?? 0) - group.Sum(x => x.Quantity)
            };
        }

        return map.Values
            .OrderByDescending(x => x.Revenue)
            .ToList();
    }

    private static List<InsightsBreakdownRowViewModel> BuildBreakdown(
        IEnumerable<PosLineRow> lines,
        Func<PosLineRow, string> keySelector) =>
        lines
            .GroupBy(x =>
            {
                var key = keySelector(x);
                return string.IsNullOrWhiteSpace(key) ? "Uncategorized" : key;
            })
            .Select(g => new InsightsBreakdownRowViewModel
            {
                Label = g.Key,
                Revenue = g.Sum(x => x.LineTotal),
                Cost = g.Sum(x => x.LineCostTotal),
                UnitsSold = g.Sum(x => x.Quantity)
            })
            .OrderByDescending(x => x.Revenue)
            .ToList();

    private async Task<decimal> GetLbpPerUsdAsync(CancellationToken cancellationToken)
    {
        var settings = await _db.TenantSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        return settings?.LbpPerUsd ?? 89_500m;
    }

    private sealed record KatshUsdSale(
        DateTime SoldAtUtc,
        DateOnly SaleDate,
        string Provider,
        string Label,
        string Currency,
        string PaymentMethod,
        decimal RevenueUsd,
        decimal CostUsd);

    private static List<KatshUsdSale> ToUsdSales(
        IEnumerable<KatshSaleRecord> sales,
        decimal lbpPerUsd) =>
        sales
            .Where(s => s.IsMerchandiseSale)
            .Select(s => new KatshUsdSale(
                s.SoldAtUtc,
                s.SaleDate,
                string.IsNullOrWhiteSpace(s.Provider) ? "Katsh" : s.Provider,
                string.IsNullOrWhiteSpace(s.Label) ? s.Provider : s.Label,
                s.Currency,
                string.IsNullOrWhiteSpace(s.PaymentMethod) ? "" : s.PaymentMethod.Trim(),
                KatshSaleHistoryStore.ToUsd(s.Amount, s.Currency, lbpPerUsd),
                KatshSaleHistoryStore.ToUsd(s.Cost, s.Currency, lbpPerUsd)))
            .ToList();

    private static (decimal Revenue, decimal Cost, int Count) SumKatsh(IReadOnlyList<KatshUsdSale> sales) =>
        (sales.Sum(s => s.RevenueUsd), sales.Sum(s => s.CostUsd), sales.Count);

    private static List<InsightsBreakdownRowViewModel> MergeKatshIntoBreakdown(
        List<InsightsBreakdownRowViewModel> posRows,
        IReadOnlyList<KatshUsdSale> katsh,
        Func<KatshUsdSale, string> keySelector)
    {
        var katshRows = katsh
            .GroupBy(keySelector)
            .Select(g => new InsightsBreakdownRowViewModel
            {
                Label = g.Key,
                Revenue = g.Sum(x => x.RevenueUsd),
                Cost = g.Sum(x => x.CostUsd),
                UnitsSold = g.Count()
            });

        return posRows
            .Concat(katshRows)
            .GroupBy(r => r.Label, StringComparer.OrdinalIgnoreCase)
            .Select(g => new InsightsBreakdownRowViewModel
            {
                Label = g.First().Label,
                Revenue = g.Sum(x => x.Revenue),
                Cost = g.Sum(x => x.Cost),
                UnitsSold = g.Sum(x => x.UnitsSold)
            })
            .OrderByDescending(x => x.Revenue)
            .ToList();
    }

    [HttpGet]
    public IActionResult Index() => RedirectToAction(nameof(Daily));

    [HttpGet]
    public async Task<IActionResult> Daily(DateOnly? date, CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Daily insights";
        ViewData["Module"] = "Insights";
        ViewData["ModuleSubtitle"] = "Pick a day to see revenue, profit, the busiest times, and every transaction.";

        var day = date ?? DateOnly.FromDateTime(DateTime.Now);
        var dayStart = LocalDayStartUtc(day);
        var dayEnd = LocalDayEndUtc(day);

        var data = await LoadPeriodAsync(dayStart, dayEnd, day, day, cancellationToken);
        var lbpPerUsd = await GetLbpPerUsdAsync(cancellationToken);
        var katsh = ToUsdSales(await _katshSales.GetByDateAsync(day, cancellationToken), lbpPerUsd);
        var (katshRevenue, katshCost, katshCount) = SumKatsh(katsh);

        var posSalesTotal = NetPosRevenue(data);
        var productCost = NetProductCost(data);
        var repairRevenue = data.Repairs.Sum(x => x.Revenue);
        var repairCost = data.Repairs.Sum(x => x.PartsCost);
        var totalRevenue = posSalesTotal + repairRevenue + katshRevenue;
        var grossProfit = posSalesTotal - productCost + (repairRevenue - repairCost) + (katshRevenue - katshCost);

        var hourly = new List<InsightsBarBucketViewModel>(24);
        for (var hour = 0; hour < 24; hour++)
        {
            var posInHour = data.PosSales.Where(s => s.CompletedAtUtc.ToLocalTime().Hour == hour).ToList();
            var returnsInHour = data.CustomerReturns.Where(r => r.CreatedAtUtc.ToLocalTime().Hour == hour).ToList();
            var repairsInHour = data.Repairs.Where(r => r.ModifiedAtUtc.ToLocalTime().Hour == hour).ToList();
            var katshInHour = katsh.Where(s => s.SoldAtUtc.ToLocalTime().Hour == hour).ToList();
            var revenue = posInHour.Sum(s => s.TotalAmount)
                - returnsInHour.Sum(r => r.Revenue)
                + repairsInHour.Sum(r => r.Revenue)
                + katshInHour.Sum(s => s.RevenueUsd);
            hourly.Add(new InsightsBarBucketViewModel
            {
                Label = new DateTime(2000, 1, 1, hour, 0, 0).ToString("h tt"),
                Revenue = revenue,
                Count = posInHour.Count + returnsInHour.Count + repairsInHour.Count + katshInHour.Count
            });
        }

        var posRecords = await _db.PosSales.AsNoTracking()
            .Where(s => s.CompletedAtUtc >= dayStart && s.CompletedAtUtc < dayEnd)
            .Select(s => new InsightsRecordRowViewModel
            {
                TimeUtc = s.CompletedAtUtc,
                Type = "POS sale",
                Reference = s.SaleNumber,
                Description = string.IsNullOrWhiteSpace(s.CustomerName) ? "Walk-in customer" : s.CustomerName,
                PaymentMethod = s.PaymentMethod,
                Amount = s.TotalAmount
            })
            .ToListAsync(cancellationToken);

        var repairRecords = await _db.RepairTickets.AsNoTracking()
            .Where(t => t.Status == RepairTicketStatus.Delivered)
            .Select(t => new
            {
                DeliveredAt = t.ModifiedAtUtc ?? t.CreatedAtUtc,
                t.TicketNumber,
                t.DeviceSummary,
                t.CustomerName,
                t.EstimatedPrice
            })
            .Where(t => t.DeliveredAt >= dayStart && t.DeliveredAt < dayEnd)
            .Select(t => new InsightsRecordRowViewModel
            {
                TimeUtc = t.DeliveredAt,
                Type = "Repair delivered",
                Reference = t.TicketNumber,
                Description = string.IsNullOrWhiteSpace(t.DeviceSummary) ? t.CustomerName : t.DeviceSummary,
                PaymentMethod = string.Empty,
                Amount = t.EstimatedPrice ?? 0m
            })
            .ToListAsync(cancellationToken);

        var katshRecords = katsh.Select(s => new InsightsRecordRowViewModel
        {
            TimeUtc = new DateTimeOffset(DateTime.SpecifyKind(s.SoldAtUtc, DateTimeKind.Utc)),
            Type = $"Katsh · {s.Provider}",
            Reference = s.Currency,
            Description = s.Label,
            PaymentMethod = s.PaymentMethod,
            Amount = s.RevenueUsd
        });

        var returnRecords = data.CustomerReturns.Select(r => new InsightsRecordRowViewModel
        {
            TimeUtc = r.CreatedAtUtc,
            Type = "Customer return",
            Reference = string.IsNullOrWhiteSpace(r.SourceReference) ? r.MovementNumber : r.SourceReference,
            Description = r.ProductName,
            PaymentMethod = "Refund",
            Amount = -r.Revenue
        });

        var records = posRecords.Concat(repairRecords).Concat(katshRecords).Concat(returnRecords)
            .OrderByDescending(r => r.TimeUtc)
            .ToList();

        return View(new InsightsDailyViewModel
        {
            Date = day,
            TotalRevenue = totalRevenue,
            PosSales = posSalesTotal,
            RepairDelivered = repairRevenue,
            KatshSales = katshRevenue,
            GrossProfit = grossProfit,
            PosSaleCount = data.PosSales.Count,
            RepairCount = data.Repairs.Count,
            KatshSaleCount = katshCount,
            Hourly = hourly,
            Records = records
        });
    }

    [HttpGet]
    public async Task<IActionResult> Sale(string saleNumber, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(saleNumber))
            return NotFound();

        var number = saleNumber.Trim();
        var sale = await _db.PosSales.AsNoTracking()
            .Include(s => s.Lines)
            .FirstOrDefaultAsync(s => s.SaleNumber == number, cancellationToken);

        if (sale is null)
            return NotFound();

        ViewData["Title"] = sale.SaleNumber;
        ViewData["Module"] = "Insights";
        ViewData["ModuleSubtitle"] = "Products and totals for this POS sale.";

        var customer = string.IsNullOrWhiteSpace(sale.CustomerName) ? "Walk-in customer" : sale.CustomerName;
        return View(new InsightsSaleDetailViewModel
        {
            SaleNumber = sale.SaleNumber,
            CompletedAtUtc = sale.CompletedAtUtc,
            CustomerName = customer,
            CustomerPhone = sale.CustomerPhone,
            PaymentMethod = sale.PaymentMethod,
            Subtotal = sale.Subtotal,
            Discount = sale.Discount,
            TaxAmount = sale.TaxAmount,
            TotalAmount = sale.TotalAmount,
            Lines = sale.Lines
                .OrderBy(l => l.ProductName)
                .Select(l => new InsightsSaleLineViewModel
                {
                    Sku = l.Sku,
                    ProductName = l.ProductName,
                    Quantity = l.Quantity,
                    UnitPrice = l.UnitPrice,
                    LineTotal = l.LineTotal
                })
                .ToList()
        });
    }

    [HttpGet]
    [Authorize(Roles = AppRoleGroups.OwnerAdmin)]
    public async Task<IActionResult> Monthly(string? period, CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Monthly insights";
        ViewData["Module"] = "Insights";
        ViewData["ModuleSubtitle"] = "Pick a month for revenue, profit, expenses, weekly trend, and top categories & brands.";

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var year = today.Year;
        var month = today.Month;
        if (!string.IsNullOrWhiteSpace(period)
            && DateTime.TryParse($"{period}-01", out var parsed))
        {
            year = parsed.Year;
            month = parsed.Month;
        }

        var monthStart = new DateTimeOffset(year, month, 1, 0, 0, 0, TimeSpan.Zero);
        var monthEnd = monthStart.AddMonths(1);
        var startDate = new DateOnly(year, month, 1);
        var daysInMonth = DateTime.DaysInMonth(year, month);
        var endDateInclusive = new DateOnly(year, month, daysInMonth);

        var data = await LoadPeriodAsync(monthStart, monthEnd, startDate, endDateInclusive, cancellationToken);
        var lbpPerUsd = await GetLbpPerUsdAsync(cancellationToken);
        var katsh = ToUsdSales(await _katshSales.GetByMonthAsync(year, month, cancellationToken), lbpPerUsd);
        var (katshRevenue, katshCost, katshCount) = SumKatsh(katsh);

        var posSalesTotal = NetPosRevenue(data);
        var productCost = NetProductCost(data);
        var repairRevenue = data.Repairs.Sum(x => x.Revenue);
        var repairCost = data.Repairs.Sum(x => x.PartsCost);
        var totalRevenue = posSalesTotal + repairRevenue + katshRevenue;
        var grossProfit = posSalesTotal - productCost + (repairRevenue - repairCost) + (katshRevenue - katshCost);
        var expenses = data.Expenses.Sum(x => x.Amount);

        var weekCount = (int)Math.Ceiling(daysInMonth / 7.0);
        var weekly = new List<InsightsBarBucketViewModel>(weekCount);
        for (var week = 0; week < weekCount; week++)
        {
            var posInWeek = data.PosSales.Where(s => WeekIndex(s.CompletedAtUtc) == week).ToList();
            var returnsInWeek = data.CustomerReturns.Where(r => WeekIndex(r.CreatedAtUtc) == week).ToList();
            var costInWeek = data.PosLines.Where(l => WeekIndex(l.CompletedAtUtc) == week).Sum(l => l.LineCostTotal)
                - returnsInWeek.Sum(r => r.Cost);
            var repairsInWeek = data.Repairs.Where(r => WeekIndex(r.ModifiedAtUtc) == week).ToList();
            var katshInWeek = katsh.Where(s => (s.SaleDate.Day - 1) / 7 == week).ToList();
            var weekPos = posInWeek.Sum(s => s.TotalAmount) - returnsInWeek.Sum(r => r.Revenue);
            var weekRepair = repairsInWeek.Sum(r => r.Revenue);
            var weekRepairCost = repairsInWeek.Sum(r => r.PartsCost);
            var weekKatsh = katshInWeek.Sum(s => s.RevenueUsd);
            var weekKatshCost = katshInWeek.Sum(s => s.CostUsd);
            var weekExpenses = data.Expenses.Where(e => (e.ExpenseDate.Day - 1) / 7 == week).Sum(e => e.Amount);
            weekly.Add(new InsightsBarBucketViewModel
            {
                Label = $"Week {week + 1}",
                Revenue = weekPos + weekRepair + weekKatsh,
                GrossProfit = weekPos - costInWeek + (weekRepair - weekRepairCost) + (weekKatsh - weekKatshCost),
                Expenses = weekExpenses,
                Count = posInWeek.Count + returnsInWeek.Count + repairsInWeek.Count + katshInWeek.Count
            });
        }

        return View(new InsightsMonthlyViewModel
        {
            Year = year,
            Month = month,
            PeriodLabel = monthStart.ToString("MMMM yyyy"),
            TotalRevenue = totalRevenue,
            PosSales = posSalesTotal,
            RepairDelivered = repairRevenue,
            KatshSales = katshRevenue,
            GrossProfit = grossProfit,
            Expenses = expenses,
            PosSaleCount = data.PosSales.Count,
            RepairCount = data.Repairs.Count,
            KatshSaleCount = katshCount,
            Weekly = weekly,
            Categories = MergeKatshIntoBreakdown(
                ApplyReturnsToBreakdown(BuildBreakdown(data.PosLines, x => x.Category), data.CustomerReturns, x => x.Category),
                katsh,
                s => $"Katsh · {s.Provider}"),
            Brands = MergeKatshIntoBreakdown(
                ApplyReturnsToBreakdown(BuildBreakdown(data.PosLines, x => x.BrandName), data.CustomerReturns, x => x.BrandName),
                katsh,
                s => $"Katsh · {s.Provider}")
        });

        static int WeekIndex(DateTimeOffset value) => (value.UtcDateTime.Day - 1) / 7;
    }

    [HttpGet]
    [Authorize(Roles = AppRoleGroups.OwnerAdmin)]
    public async Task<IActionResult> Yearly(int? year, CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Yearly insights";
        ViewData["Module"] = "Insights";
        ViewData["ModuleSubtitle"] = "Pick a year for revenue, profit, expenses, monthly trend, and top categories & brands.";

        var currentYear = DateTime.UtcNow.Year;
        var selectedYear = year ?? currentYear;

        var firstSaleUtc = await _db.PosSales.AsNoTracking()
            .OrderBy(s => s.CompletedAtUtc)
            .Select(s => (DateTimeOffset?)s.CompletedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        var earliestYear = firstSaleUtc?.UtcDateTime.Year ?? currentYear;
        if (earliestYear > currentYear) earliestYear = currentYear;
        var availableYears = Enumerable.Range(earliestYear, currentYear - earliestYear + 1)
            .Reverse()
            .ToList();
        if (!availableYears.Contains(selectedYear))
        {
            availableYears.Add(selectedYear);
            availableYears = availableYears.OrderByDescending(y => y).ToList();
        }

        var yearStart = new DateTimeOffset(selectedYear, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var yearEnd = yearStart.AddYears(1);
        var startDate = new DateOnly(selectedYear, 1, 1);
        var endDateInclusive = new DateOnly(selectedYear, 12, 31);

        var data = await LoadPeriodAsync(yearStart, yearEnd, startDate, endDateInclusive, cancellationToken);
        var lbpPerUsd = await GetLbpPerUsdAsync(cancellationToken);
        var katsh = ToUsdSales(
            await _katshSales.GetInSaleDateRangeAsync(startDate, endDateInclusive, cancellationToken),
            lbpPerUsd);
        var (katshRevenue, katshCost, katshCount) = SumKatsh(katsh);

        var posSalesTotal = NetPosRevenue(data);
        var productCost = NetProductCost(data);
        var repairRevenue = data.Repairs.Sum(x => x.Revenue);
        var repairCost = data.Repairs.Sum(x => x.PartsCost);
        var totalRevenue = posSalesTotal + repairRevenue + katshRevenue;
        var grossProfit = posSalesTotal - productCost + (repairRevenue - repairCost) + (katshRevenue - katshCost);
        var expenses = data.Expenses.Sum(x => x.Amount);

        var monthly = new List<InsightsBarBucketViewModel>(12);
        for (var m = 1; m <= 12; m++)
        {
            var posInMonth = data.PosSales.Where(s => s.CompletedAtUtc.UtcDateTime.Month == m).ToList();
            var returnsInMonth = data.CustomerReturns.Where(r => r.CreatedAtUtc.UtcDateTime.Month == m).ToList();
            var costInMonth = data.PosLines.Where(l => l.CompletedAtUtc.UtcDateTime.Month == m).Sum(l => l.LineCostTotal)
                - returnsInMonth.Sum(r => r.Cost);
            var repairsInMonth = data.Repairs.Where(r => r.ModifiedAtUtc.UtcDateTime.Month == m).ToList();
            var katshInMonth = katsh.Where(s => s.SaleDate.Month == m).ToList();
            var monthPos = posInMonth.Sum(s => s.TotalAmount) - returnsInMonth.Sum(r => r.Revenue);
            var monthRepair = repairsInMonth.Sum(r => r.Revenue);
            var monthRepairCost = repairsInMonth.Sum(r => r.PartsCost);
            var monthKatsh = katshInMonth.Sum(s => s.RevenueUsd);
            var monthKatshCost = katshInMonth.Sum(s => s.CostUsd);
            var monthExpenses = data.Expenses.Where(e => e.ExpenseDate.Month == m).Sum(e => e.Amount);
            monthly.Add(new InsightsBarBucketViewModel
            {
                Label = new DateTime(2000, m, 1).ToString("MMM"),
                Revenue = monthPos + monthRepair + monthKatsh,
                GrossProfit = monthPos - costInMonth + (monthRepair - monthRepairCost) + (monthKatsh - monthKatshCost),
                Expenses = monthExpenses,
                Count = posInMonth.Count + returnsInMonth.Count + repairsInMonth.Count + katshInMonth.Count
            });
        }

        return View(new InsightsYearlyViewModel
        {
            Year = selectedYear,
            PeriodLabel = selectedYear.ToString(),
            AvailableYears = availableYears,
            TotalRevenue = totalRevenue,
            PosSales = posSalesTotal,
            RepairDelivered = repairRevenue,
            KatshSales = katshRevenue,
            GrossProfit = grossProfit,
            Expenses = expenses,
            PosSaleCount = data.PosSales.Count,
            RepairCount = data.Repairs.Count,
            KatshSaleCount = katshCount,
            Monthly = monthly,
            Categories = MergeKatshIntoBreakdown(
                ApplyReturnsToBreakdown(BuildBreakdown(data.PosLines, x => x.Category), data.CustomerReturns, x => x.Category),
                katsh,
                s => $"Katsh · {s.Provider}"),
            Brands = MergeKatshIntoBreakdown(
                ApplyReturnsToBreakdown(BuildBreakdown(data.PosLines, x => x.BrandName), data.CustomerReturns, x => x.BrandName),
                katsh,
                s => $"Katsh · {s.Provider}")
        });
    }

    [HttpGet]
    [Authorize(Roles = AppRoleGroups.Management)]
    public IActionResult RevenueMargin() => RedirectToActionPermanent("Sales", "Operations");

    [HttpGet]
    [Authorize(Roles = AppRoleGroups.Management)]
    public IActionResult Inventory() => RedirectToActionPermanent("Inventory", "Operations");

    [HttpGet]
    [Authorize(Roles = AppRoleGroups.Management)]
    public IActionResult Repairs() => RedirectToActionPermanent("Repairs", "Operations");

    [HttpGet]
    [Authorize(Roles = AppRoleGroups.Sales)]
    public IActionResult Customers() => RedirectToActionPermanent("Customers", "Crm");

    [HttpGet]
    [Authorize(Roles = AppRoleGroups.Management)]
    public IActionResult Staff() => RedirectToActionPermanent("Index", "Staff");
}
