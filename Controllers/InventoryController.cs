using Biktal.Domain.Inventory;
using Biktal.Infrastructure.Inventory;
using Biktal.Infrastructure.Persistence;
using Biktal.WebMVC.Models;
using Biktal.WebMVC.Services;
using ClosedXML.Excel;
using Biktal.WebMVC.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Security.Cryptography;

namespace Biktal.WebMVC.Controllers;

[Authorize(Roles = AppRoleGroups.Floor)]
public sealed class InventoryController : Controller
{
    private readonly ApplicationDbContext _db;
    private readonly InventoryMovementService _movements;
    private readonly InventoryLedgerHelper _ledger;
    private readonly CatalogProductExcelImportService _productImport;
    private readonly UsedDeviceStore _usedDevices;
    private readonly UsedDeviceCatalogSyncService _usedDeviceCatalog;
    private readonly RepairTicketPartsService _repairParts;
    private readonly SupplierNoteStore _supplierNotes;

    public InventoryController(
        ApplicationDbContext db,
        InventoryMovementService movements,
        InventoryLedgerHelper ledger,
        CatalogProductExcelImportService productImport,
        UsedDeviceStore usedDevices,
        UsedDeviceCatalogSyncService usedDeviceCatalog,
        RepairTicketPartsService repairParts,
        SupplierNoteStore supplierNotes)
    {
        _db = db;
        _movements = movements;
        _ledger = ledger;
        _productImport = productImport;
        _usedDevices = usedDevices;
        _usedDeviceCatalog = usedDeviceCatalog;
        _repairParts = repairParts;
        _supplierNotes = supplierNotes;
    }

    public IActionResult Index() => RedirectToAction(nameof(Products));

    public async Task<IActionResult> Products(Guid? editId, CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Products";
        ViewData["Module"] = "Inventory";

        EditProductFormModel? editProduct = null;
        var openEditModal = false;

        if (editId is { } id)
        {
            var product = await _db.CatalogProducts.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
            if (product is not null)
            {
                editProduct = new EditProductFormModel
                {
                    ProductId = product.Id,
                    Sku = product.Sku,
                    Name = product.Name,
                    Category = product.Category,
                    BrandId = product.BrandId,
                    Barcode = product.Barcode,
                    Cost = product.Cost,
                    Price = product.Price,
                    StockQuantity = product.StockQuantity
                };
                openEditModal = true;
            }
            else
            {
                TempData["ProductError"] = "Product not found.";
            }
        }

        return View(await BuildProductsPageViewModelAsync(null, false, editProduct, openEditModal, cancellationToken));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AppRoleGroups.Management)]
    public async Task<IActionResult> AddProduct(
        [Bind(Prefix = nameof(ProductsPageViewModel.NewProduct))] AddProductFormModel model,
        CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Products";
        ViewData["Module"] = "Inventory";

        var skuNormalized = model.Sku.Trim().ToUpperInvariant();
        if (skuNormalized.Length > 0 &&
            await _db.CatalogProducts.AnyAsync(p => p.Sku.ToUpper() == skuNormalized, cancellationToken))
        {
            ModelState.AddModelError(
                $"{nameof(ProductsPageViewModel.NewProduct)}.{nameof(AddProductFormModel.Sku)}",
                "That SKU is already in use. Choose another SKU.");
        }

        var barcodeNorm = string.IsNullOrWhiteSpace(model.Barcode) ? null : model.Barcode.Trim();
        if (barcodeNorm is not null &&
            await _db.CatalogProducts.AnyAsync(
                p => p.Barcode != null && p.Barcode.ToUpper() == barcodeNorm.ToUpperInvariant(),
                cancellationToken))
        {
            ModelState.AddModelError(
                $"{nameof(ProductsPageViewModel.NewProduct)}.{nameof(AddProductFormModel.Barcode)}",
                "That barcode is already assigned to another product.");
        }

        var categoryOptions = await LoadOrderedCategoriesAsync(cancellationToken);
        if (categoryOptions.Count == 0)
        {
            ModelState.AddModelError(
                string.Empty,
                "Add at least one category under Inventory → Categories before you can add products.");
        }

        string? categoryToStore = null;
        if (categoryOptions.Count > 0 && string.IsNullOrWhiteSpace(model.Category))
        {
            ModelState.AddModelError(
                $"{nameof(ProductsPageViewModel.NewProduct)}.{nameof(AddProductFormModel.Category)}",
                "Please select a category.");
        }
        else if (categoryOptions.Count > 0)
        {
            var submitted = model.Category.Trim();
            var match = categoryOptions.FirstOrDefault(c =>
                string.Equals(c.Name, submitted, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                ModelState.AddModelError(
                    $"{nameof(ProductsPageViewModel.NewProduct)}.{nameof(AddProductFormModel.Category)}",
                    "Select a category from the list only — custom category text is not allowed.");
            }
            else
            {
                categoryToStore = match.Name;
                model.Category = match.Name;
            }
        }

        Guid? brandIdToStore = null;
        if (model.BrandId is { } postedBrand && postedBrand != Guid.Empty)
        {
            if (!await _db.CatalogBrands.AnyAsync(b => b.Id == postedBrand, cancellationToken))
            {
                ModelState.AddModelError(
                    $"{nameof(ProductsPageViewModel.NewProduct)}.{nameof(AddProductFormModel.BrandId)}",
                    "Select a brand from the list only.");
            }
            else
            {
                brandIdToStore = postedBrand;
            }
        }

        if (!ModelState.IsValid)
        {
            return View("Products", await BuildProductsPageViewModelAsync(model, true, null, false, cancellationToken));
        }

        var productId = Guid.NewGuid();
        var openingStock = model.StockQuantity;
        _db.CatalogProducts.Add(new CatalogProduct
        {
            Id = productId,
            Sku = model.Sku.Trim(),
            Name = model.Name.Trim(),
            Category = categoryToStore!,
            BrandId = brandIdToStore,
            Barcode = barcodeNorm,
            Cost = decimal.Round(model.Cost, 2, MidpointRounding.AwayFromZero),
            Price = decimal.Round(model.Price, 2, MidpointRounding.AwayFromZero),
            StockQuantity = 0,
            CreatedAtUtc = DateTimeOffset.UtcNow
        });

        await _db.SaveChangesAsync(cancellationToken);

        if (openingStock > 0)
        {
            var adj = await _ledger.RecordAdjustmentWithRetryAsync(
                productId,
                0,
                openingStock,
                "Opening stock on product create",
                cancellationToken);
            if (!adj.Success)
            {
                TempData["ProductError"] =
                    $"“{model.Name.Trim()}” was added, but opening stock could not be posted: {adj.Error}";
                return RedirectToAction(nameof(Products));
            }
        }

        TempData["ProductMessage"] = $"“{model.Name.Trim()}” was added to the catalog.";
        return RedirectToAction(nameof(Products));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AppRoleGroups.Management)]
    public async Task<IActionResult> EditProduct(
        [Bind(Prefix = nameof(ProductsPageViewModel.EditProduct))] EditProductFormModel model,
        CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Products";
        ViewData["Module"] = "Inventory";

        var product = await _db.CatalogProducts.FirstOrDefaultAsync(p => p.Id == model.ProductId, cancellationToken);
        if (product is null)
        {
            TempData["ProductError"] = "Product not found.";
            return RedirectToAction(nameof(Products));
        }

        var skuNormalized = model.Sku.Trim().ToUpperInvariant();
        if (skuNormalized.Length > 0 &&
            await _db.CatalogProducts.AnyAsync(
                p => p.Id != model.ProductId && p.Sku.ToUpper() == skuNormalized,
                cancellationToken))
        {
            ModelState.AddModelError(
                $"{nameof(ProductsPageViewModel.EditProduct)}.{nameof(EditProductFormModel.Sku)}",
                "That SKU is already in use. Choose another SKU.");
        }

        var barcodeNorm = string.IsNullOrWhiteSpace(model.Barcode) ? null : model.Barcode.Trim();
        if (barcodeNorm is not null &&
            await _db.CatalogProducts.AnyAsync(
                p => p.Id != model.ProductId && p.Barcode != null && p.Barcode.ToUpper() == barcodeNorm.ToUpperInvariant(),
                cancellationToken))
        {
            ModelState.AddModelError(
                $"{nameof(ProductsPageViewModel.EditProduct)}.{nameof(EditProductFormModel.Barcode)}",
                "That barcode is already assigned to another product.");
        }

        var categoryOptions = await LoadOrderedCategoriesAsync(cancellationToken);
        string? categoryToStore = null;
        if (categoryOptions.Count == 0)
        {
            ModelState.AddModelError(string.Empty, "Add at least one category under Inventory → Categories.");
        }
        else if (string.IsNullOrWhiteSpace(model.Category))
        {
            ModelState.AddModelError(
                $"{nameof(ProductsPageViewModel.EditProduct)}.{nameof(EditProductFormModel.Category)}",
                "Please select a category.");
        }
        else
        {
            var submitted = model.Category.Trim();
            var match = categoryOptions.FirstOrDefault(c =>
                string.Equals(c.Name, submitted, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                ModelState.AddModelError(
                    $"{nameof(ProductsPageViewModel.EditProduct)}.{nameof(EditProductFormModel.Category)}",
                    "Select a category from the list only.");
            }
            else
            {
                categoryToStore = match.Name;
                model.Category = match.Name;
            }
        }

        Guid? brandIdToStore = null;
        if (model.BrandId is { } postedBrand && postedBrand != Guid.Empty)
        {
            if (!await _db.CatalogBrands.AnyAsync(b => b.Id == postedBrand, cancellationToken))
            {
                ModelState.AddModelError(
                    $"{nameof(ProductsPageViewModel.EditProduct)}.{nameof(EditProductFormModel.BrandId)}",
                    "Select a brand from the list only.");
            }
            else
            {
                brandIdToStore = postedBrand;
            }
        }

        if (!ModelState.IsValid)
        {
            return View("Products", await BuildProductsPageViewModelAsync(null, false, model, true, cancellationToken));
        }

        var previousStock = product.StockQuantity;

        product.Sku = model.Sku.Trim();
        product.Name = model.Name.Trim();
        product.Category = categoryToStore!;
        product.BrandId = brandIdToStore;
        product.Barcode = barcodeNorm;
        product.Cost = decimal.Round(model.Cost, 2, MidpointRounding.AwayFromZero);
        product.Price = decimal.Round(model.Price, 2, MidpointRounding.AwayFromZero);
        product.ModifiedAtUtc = DateTimeOffset.UtcNow;
        // Stock is not written here — changes go through the movement ledger below.

        await _db.SaveChangesAsync(cancellationToken);

        if (model.StockQuantity != previousStock)
        {
            var adj = await _ledger.RecordAdjustmentWithRetryAsync(
                product.Id,
                previousStock,
                model.StockQuantity,
                "Product edit stock adjustment",
                cancellationToken);
            if (!adj.Success)
            {
                TempData["ProductError"] =
                    $"Product details were saved, but stock adjustment failed: {adj.Error}";
                return RedirectToAction(nameof(Products));
            }
        }

        TempData["ProductMessage"] = $"“{model.Name.Trim()}” was updated.";
        return RedirectToAction(nameof(Products));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AppRoleGroups.Management)]
    public async Task<IActionResult> DeleteProduct(Guid id, CancellationToken cancellationToken)
    {
        var product = await _db.CatalogProducts.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (product is null)
        {
            TempData["ProductError"] = "Product not found.";
            return RedirectToAction(nameof(Products));
        }

        var openPoLines = await _db.PurchaseOrderLines
            .CountAsync(
                l => l.CatalogProductId == id
                     && (l.PurchaseOrder.Status == PurchaseOrderStatus.Draft
                         || l.PurchaseOrder.Status == PurchaseOrderStatus.Open),
                cancellationToken);
        if (openPoLines > 0)
        {
            TempData["ProductError"] =
                $"Cannot delete “{product.Name}” — it appears on {openPoLines} draft/open purchase order line(s).";
            return RedirectToAction(nameof(Products));
        }

        if (product.StockQuantity != 0)
        {
            var writeOff = await _ledger.RecordWithRetryAsync(new InventoryMovementCommand
            {
                Type = InventoryMovementType.Damage,
                CatalogProductId = product.Id,
                Quantity = Math.Abs(product.StockQuantity),
                Notes = "Write-off before product delete"
            }, cancellationToken);

            if (!writeOff.Success)
            {
                TempData["ProductError"] =
                    $"Cannot delete “{product.Name}” — stock write-off failed: {writeOff.Error}";
                return RedirectToAction(nameof(Products));
            }

            product = await _db.CatalogProducts.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
            if (product is null)
            {
                TempData["ProductMessage"] = "Product was already removed.";
                return RedirectToAction(nameof(Products));
            }
        }

        var movements = await _db.InventoryMovements
            .Where(m => m.CatalogProductId == id)
            .ToListAsync(cancellationToken);

        foreach (var movement in movements)
        {
            movement.ProductSku ??= product.Sku;
            movement.ProductName ??= product.Name;
            movement.CatalogProductId = null;
        }

        _db.CatalogProducts.Remove(product);
        await _db.SaveChangesAsync(cancellationToken);

        TempData["ProductMessage"] = movements.Count > 0
            ? $"“{product.Name}” was removed from the catalog. {movements.Count} stock movement(s) were kept for history."
            : $"“{product.Name}” was removed from the catalog.";
        return RedirectToAction(nameof(Products));
    }

    [HttpGet]
    public IActionResult Import()
    {
        ViewData["Title"] = "Import / export Excel";
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = "Upload an Excel workbook to add or update catalog SKUs in bulk.";
        return View(new InventoryImportPageViewModel());
    }

    [HttpGet]
    public async Task<IActionResult> DownloadImportTemplate(CancellationToken cancellationToken)
    {
        var products = await _db.CatalogProducts.AsNoTracking()
            .OrderBy(p => p.Sku)
            .Select(p => new
            {
                p.Sku,
                p.Name,
                p.Category,
                Brand = p.Brand != null ? p.Brand.Name : null,
                p.Barcode,
                p.Cost,
                p.Price,
                p.StockQuantity
            })
            .ToListAsync(cancellationToken);

        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Products");
        sheet.Cell(1, 1).Value = "SKU";
        sheet.Cell(1, 2).Value = "Name";
        sheet.Cell(1, 3).Value = "Category";
        sheet.Cell(1, 4).Value = "Brand";
        sheet.Cell(1, 5).Value = "Barcode";
        sheet.Cell(1, 6).Value = "Cost";
        sheet.Cell(1, 7).Value = "Price";
        sheet.Cell(1, 8).Value = "Stock";
        sheet.Row(1).Style.Font.Bold = true;
        sheet.Column(5).Style.NumberFormat.Format = "@";

        var row = 2;
        foreach (var product in products)
        {
            sheet.Cell(row, 1).Value = product.Sku;
            sheet.Cell(row, 2).Value = product.Name;
            sheet.Cell(row, 3).Value = product.Category;
            sheet.Cell(row, 4).Value = product.Brand ?? string.Empty;
            sheet.Cell(row, 5).Value = product.Barcode ?? string.Empty;
            sheet.Cell(row, 6).Value = product.Cost;
            sheet.Cell(row, 7).Value = product.Price;
            sheet.Cell(row, 8).Value = product.StockQuantity;
            row++;
        }

        sheet.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return File(
            stream.ToArray(),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "biktal-products.xlsx");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(10 * 1024 * 1024)]
    [Authorize(Roles = AppRoleGroups.Management)]
    public async Task<IActionResult> Import(IFormFile? file, CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Import / export Excel";
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = "Upload an Excel workbook to add or update catalog SKUs in bulk.";

        if (file is null || file.Length == 0)
        {
            ModelState.AddModelError(string.Empty, "Choose an Excel file (.xlsx) to upload.");
            return View(new InventoryImportPageViewModel());
        }

        var extension = Path.GetExtension(file.FileName);
        if (!string.Equals(extension, ".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            ModelState.AddModelError(string.Empty, "Only .xlsx Excel files are supported.");
            return View(new InventoryImportPageViewModel());
        }

        var stockBefore = (await _db.CatalogProducts.AsNoTracking()
                .Select(p => new { p.Sku, p.StockQuantity })
                .ToListAsync(cancellationToken))
            .GroupBy(p => p.Sku.Trim().ToUpperInvariant())
            .ToDictionary(g => g.Key, g => g.First().StockQuantity, StringComparer.OrdinalIgnoreCase);

        await using var stream = file.OpenReadStream();
        var result = await _productImport.ImportAsync(stream, cancellationToken);

        if (!result.Succeeded)
        {
            return View(new InventoryImportPageViewModel { LastResult = result });
        }

        // Import writes stock directly; convert deltas into adjustment movements.
        await _ledger.ReconcileImportStockAsync(stockBefore, cancellationToken);

        var message = $"Import complete — {result.Inserted} added, {result.Updated} updated.";
        var rowErrors = result.Issues.Count(i => i.Severity == CatalogProductExcelImportIssueSeverity.Error);
        if (rowErrors > 0)
            message += $" {rowErrors} row(s) were skipped due to errors.";
        TempData["ProductMessage"] = message;
        return RedirectToAction(nameof(Products));
    }

    public async Task<IActionResult> Categories(CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Categories";
        ViewData["Module"] = "Inventory";

        var vm = await BuildCategoriesPageAsync(cancellationToken);
        return View(vm);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddCategory(
        [Bind(Prefix = nameof(CategoriesPageViewModel.NewCategory))] AddCategoryFormModel model,
        CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Categories";
        ViewData["Module"] = "Inventory";

        var nameNorm = model.Name.Trim();
        if (nameNorm.Length > 0 &&
            await _db.CatalogCategories.AnyAsync(
                c => c.Name.ToUpper() == nameNorm.ToUpperInvariant(),
                cancellationToken))
        {
            ModelState.AddModelError(
                $"{nameof(CategoriesPageViewModel.NewCategory)}.{nameof(AddCategoryFormModel.Name)}",
                "A category with that name already exists.");
        }

        if (!ModelState.IsValid)
        {
            var vm = await BuildCategoriesPageAsync(cancellationToken);
            return View("Categories", new CategoriesPageViewModel
            {
                Categories = vm.Categories,
                NewCategory = model,
                OpenAddModal = true
            });
        }

        var maxSort = await _db.CatalogCategories.AnyAsync(cancellationToken)
            ? await _db.CatalogCategories.MaxAsync(c => c.SortOrder, cancellationToken)
            : 0;
        var sort = model.SortOrder ?? maxSort + 10;

        _db.CatalogCategories.Add(new CatalogCategory
        {
            Id = Guid.NewGuid(),
            Name = nameNorm,
            Description = string.IsNullOrWhiteSpace(model.Description) ? null : model.Description.Trim(),
            SortOrder = sort,
            CreatedAtUtc = DateTimeOffset.UtcNow
        });

        await _db.SaveChangesAsync(cancellationToken);

        TempData["CategoryMessage"] = $"Category “{nameNorm}” was created.";
        return RedirectToAction(nameof(Categories));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteCategory(Guid id, CancellationToken cancellationToken)
    {
        var category = await _db.CatalogCategories.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (category is null)
            return RedirectToAction(nameof(Categories));

        var productCount = await _db.CatalogProducts.CountAsync(
            p => p.Category.ToUpper() == category.Name.ToUpperInvariant(),
            cancellationToken);

        if (RepairPartsCatalog.IsRepairPartsCategory(category.Name))
        {
            TempData["CategoryError"] = "Repair Parts is required for repair tickets and cannot be deleted.";
            return RedirectToAction(nameof(Categories));
        }

        if (productCount > 0)
        {
            TempData["CategoryError"] =
                $"Cannot delete “{category.Name}” — {productCount} product(s) still use this category. Reassign products first.";
            return RedirectToAction(nameof(Categories));
        }

        _db.CatalogCategories.Remove(category);
        await _db.SaveChangesAsync(cancellationToken);

        TempData["CategoryMessage"] = $"Category “{category.Name}” was removed.";
        return RedirectToAction(nameof(Categories));
    }

    public async Task<IActionResult> Brands(CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Brands";
        ViewData["Module"] = "Inventory";

        var vm = await BuildBrandsPageAsync(cancellationToken);
        return View(vm);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddBrand(
        [Bind(Prefix = nameof(BrandsPageViewModel.NewBrand))] AddBrandFormModel model,
        CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Brands";
        ViewData["Module"] = "Inventory";

        var nameNorm = model.Name.Trim();
        if (nameNorm.Length > 0 &&
            await _db.CatalogBrands.AnyAsync(
                b => b.Name.ToUpper() == nameNorm.ToUpperInvariant(),
                cancellationToken))
        {
            ModelState.AddModelError(
                $"{nameof(BrandsPageViewModel.NewBrand)}.{nameof(AddBrandFormModel.Name)}",
                "A brand with that name already exists.");
        }

        if (!ModelState.IsValid)
        {
            var vm = await BuildBrandsPageAsync(cancellationToken);
            return View("Brands", new BrandsPageViewModel
            {
                Brands = vm.Brands,
                NewBrand = model,
                OpenAddModal = true
            });
        }

        var maxSort = await _db.CatalogBrands.AnyAsync(cancellationToken)
            ? await _db.CatalogBrands.MaxAsync(b => b.SortOrder, cancellationToken)
            : 0;
        var sort = model.SortOrder ?? maxSort + 10;

        _db.CatalogBrands.Add(new CatalogBrand
        {
            Id = Guid.NewGuid(),
            Name = nameNorm,
            Description = string.IsNullOrWhiteSpace(model.Description) ? null : model.Description.Trim(),
            SortOrder = sort,
            CreatedAtUtc = DateTimeOffset.UtcNow
        });

        await _db.SaveChangesAsync(cancellationToken);

        TempData["BrandMessage"] = $"Brand “{nameNorm}” was created.";
        return RedirectToAction(nameof(Brands));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteBrand(Guid id, CancellationToken cancellationToken)
    {
        var brand = await _db.CatalogBrands.FirstOrDefaultAsync(b => b.Id == id, cancellationToken);
        if (brand is null)
            return RedirectToAction(nameof(Brands));

        var productCount = await _db.CatalogProducts.CountAsync(p => p.BrandId == id, cancellationToken);

        if (productCount > 0)
        {
            TempData["BrandError"] =
                $"Cannot delete “{brand.Name}” — {productCount} product(s) still reference this brand. Clear the brand on those SKUs first.";
            return RedirectToAction(nameof(Brands));
        }

        _db.CatalogBrands.Remove(brand);
        await _db.SaveChangesAsync(cancellationToken);

        TempData["BrandMessage"] = $"Brand “{brand.Name}” was removed.";
        return RedirectToAction(nameof(Brands));
    }

    private async Task<BrandsPageViewModel> BuildBrandsPageAsync(CancellationToken cancellationToken)
    {
        var productBrandIds = await _db.CatalogProducts
            .AsNoTracking()
            .Where(p => p.BrandId != null)
            .Select(p => p.BrandId!.Value)
            .ToListAsync(cancellationToken);

        var counts = new Dictionary<Guid, int>();
        foreach (var bid in productBrandIds)
            counts[bid] = counts.TryGetValue(bid, out var n) ? n + 1 : 1;

        var brands = await _db.CatalogBrands
            .AsNoTracking()
            .OrderBy(b => b.SortOrder)
            .ThenBy(b => b.Name)
            .ToListAsync(cancellationToken);

        var rows = brands
            .Select(b => new BrandRowViewModel
            {
                Id = b.Id,
                Name = b.Name,
                Description = b.Description,
                SortOrder = b.SortOrder,
                ProductCount = counts.TryGetValue(b.Id, out var pc) ? pc : 0
            })
            .ToList();

        return new BrandsPageViewModel { Brands = rows };
    }

    private async Task<CategoriesPageViewModel> BuildCategoriesPageAsync(CancellationToken cancellationToken)
    {
        var productCategoryStrings = await _db.CatalogProducts
            .AsNoTracking()
            .Select(p => p.Category)
            .ToListAsync(cancellationToken);

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in productCategoryStrings)
        {
            var t = (raw ?? string.Empty).Trim();
            if (t.Length == 0)
                continue;

            counts[t] = counts.TryGetValue(t, out var n) ? n + 1 : 1;
        }

        var categories = await _db.CatalogCategories
            .AsNoTracking()
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Name)
            .ToListAsync(cancellationToken);

        var rows = categories
            .Select(c => new CategoryRowViewModel
            {
                Id = c.Id,
                Name = c.Name,
                Description = c.Description,
                SortOrder = c.SortOrder,
                ProductCount = counts.TryGetValue(c.Name, out var pc) ? pc : 0
            })
            .ToList();

        return new CategoriesPageViewModel { Categories = rows };
    }

    private async Task<List<CatalogCategory>> LoadOrderedCategoriesAsync(CancellationToken cancellationToken) =>
        await _db.CatalogCategories
            .AsNoTracking()
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Name)
            .ToListAsync(cancellationToken);

    private async Task<List<CatalogBrand>> LoadOrderedBrandsAsync(CancellationToken cancellationToken) =>
        await _db.CatalogBrands
            .AsNoTracking()
            .OrderBy(b => b.SortOrder)
            .ThenBy(b => b.Name)
            .ToListAsync(cancellationToken);

    private async Task<StockPageViewModel> BuildStockPageViewModelAsync(CancellationToken cancellationToken)
    {
        const int lowThreshold = 5;
        var products = await _db.CatalogProducts
            .AsNoTracking()
            .Include(p => p.Brand)
            .OrderBy(p => p.StockQuantity)
            .ThenBy(p => p.Category)
            .ThenBy(p => p.Name)
            .ToListAsync(cancellationToken);

        var rows = products
            .Select(p => new StockRowViewModel
            {
                ProductId = p.Id,
                Sku = p.Sku,
                Name = p.Name,
                Category = p.Category,
                BrandName = p.Brand?.Name,
                Barcode = p.Barcode,
                StockQuantity = p.StockQuantity
            })
            .ToList();

        return new StockPageViewModel
        {
            LowStockThreshold = lowThreshold,
            Rows = rows
        };
    }

    private async Task<ProductsPageViewModel> BuildProductsPageViewModelAsync(
        AddProductFormModel? newProduct,
        bool openAddProductModal,
        EditProductFormModel? editProduct,
        bool openEditProductModal,
        CancellationToken cancellationToken)
    {
        var products = await _db.CatalogProducts
            .AsNoTracking()
            .Include(p => p.Brand)
            .OrderBy(p => p.Category)
            .ThenBy(p => p.Name)
            .ToListAsync(cancellationToken);

        var options = await LoadOrderedCategoriesAsync(cancellationToken);
        var brandOptions = await LoadOrderedBrandsAsync(cancellationToken);

        decimal? averageMargin = null;
        if (products.Count > 0)
        {
            var marginSamples = products
                .Select(p => ProductCatalogDisplay.MarkupOnCostPercent(p.Price, p.Cost))
                .Where(m => m.HasValue)
                .Select(m => m!.Value)
                .ToList();
            if (marginSamples.Count > 0)
                averageMargin = Math.Round(marginSamples.Average(), 1, MidpointRounding.AwayFromZero);
        }

        return new ProductsPageViewModel
        {
            Products = products,
            AverageMarginPercent = averageMargin,
            TotalCostValue = products.Sum(p => p.Cost * p.StockQuantity),
            TotalSalesValue = products.Sum(p => p.Price * p.StockQuantity),
            CategoryOptions = options,
            BrandOptions = brandOptions,
            NewProduct = newProduct ?? new AddProductFormModel(),
            EditProduct = editProduct,
            OpenAddProductModal = openAddProductModal,
            OpenEditProductModal = openEditProductModal
        };
    }

    public async Task<IActionResult> Stock(CancellationToken cancellationToken)
    {
        ViewData["BodyClass"] = "bk-page-stock";
        ViewData["Title"] = "Stock";
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = "On-hand counts from your product catalog. Branches and reservations can layer on later.";

        var vm = await BuildStockPageViewModelAsync(cancellationToken);
        return View(vm);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AppRoleGroups.Management)]
    public async Task<IActionResult> UpdateStock(Guid productId, int stockQuantity, CancellationToken cancellationToken)
    {
        if (stockQuantity < 0 || stockQuantity > 99_999_999)
        {
            TempData["StockError"] = "Stock must be between 0 and 99,999,999.";
            return RedirectToAction(nameof(Stock));
        }

        var product = await _db.CatalogProducts.FirstOrDefaultAsync(p => p.Id == productId, cancellationToken);
        if (product is null)
        {
            TempData["StockError"] = "Product not found.";
            return RedirectToAction(nameof(Stock));
        }

        var previous = product.StockQuantity;
        if (previous == stockQuantity)
        {
            TempData["StockMessage"] = $"Stock for “{product.Name}” ({product.Sku}) is already {stockQuantity:N0} — no change.";
            return RedirectToAction(nameof(Stock));
        }

        var result = await _ledger.RecordAdjustmentWithRetryAsync(
            productId,
            previous,
            stockQuantity,
            null,
            cancellationToken);

        if (!result.Success)
        {
            TempData["StockError"] = result.Error;
            return RedirectToAction(nameof(Stock));
        }

        var refreshed = await _db.CatalogProducts.AsNoTracking()
            .Where(p => p.Id == productId)
            .Select(p => p.StockQuantity)
            .FirstOrDefaultAsync(cancellationToken);

        var glNote = result.JournalReference is not null
            ? $" Journal {result.JournalReference}."
            : result.GlSkipReason is not null
                ? $" ({result.GlSkipReason})"
                : string.Empty;

        TempData["StockMessage"] =
            $"Stock for “{product.Name}” ({product.Sku}) is now {refreshed:N0}. Movement {result.MovementNumber}.{glNote}";
        return RedirectToAction(nameof(Stock));
    }

    public async Task<IActionResult> Warehouses(CancellationToken cancellationToken)
    {
        ViewData["BodyClass"] = "bk-page-warehouses";
        ViewData["Title"] = "Warehouses";
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = "Define locations now; per-warehouse quantities and transfers can plug in later.";

        var vm = await BuildWarehousesPageAsync(cancellationToken);
        return View(vm);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AppRoleGroups.Management)]
    public async Task<IActionResult> AddWarehouse(
        [Bind(Prefix = nameof(WarehousesPageViewModel.NewWarehouse))] AddWarehouseFormModel model,
        CancellationToken cancellationToken)
    {
        ViewData["BodyClass"] = "bk-page-warehouses";
        ViewData["Title"] = "Warehouses";
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = "Define locations now; per-warehouse quantities and transfers can plug in later.";

        var nameNorm = model.Name.Trim();
        if (nameNorm.Length > 0 &&
            await _db.CatalogWarehouses.AnyAsync(
                w => w.Name.ToUpper() == nameNorm.ToUpperInvariant(),
                cancellationToken))
        {
            ModelState.AddModelError(
                $"{nameof(WarehousesPageViewModel.NewWarehouse)}.{nameof(AddWarehouseFormModel.Name)}",
                "A warehouse with that name already exists.");
        }

        var codeNorm = string.IsNullOrWhiteSpace(model.Code) ? null : model.Code.Trim();
        if (codeNorm is not null &&
            await _db.CatalogWarehouses.AnyAsync(
                w => w.Code != null && w.Code.ToUpper() == codeNorm.ToUpperInvariant(),
                cancellationToken))
        {
            ModelState.AddModelError(
                $"{nameof(WarehousesPageViewModel.NewWarehouse)}.{nameof(AddWarehouseFormModel.Code)}",
                "That code is already in use. Choose another code or leave it blank.");
        }

        if (!ModelState.IsValid)
        {
            var vm = await BuildWarehousesPageAsync(cancellationToken);
            return View("Warehouses", new WarehousesPageViewModel
            {
                Warehouses = vm.Warehouses,
                NewWarehouse = model,
                OpenAddModal = true
            });
        }

        var maxSort = await _db.CatalogWarehouses.AnyAsync(cancellationToken)
            ? await _db.CatalogWarehouses.MaxAsync(w => w.SortOrder, cancellationToken)
            : 0;
        var sort = model.SortOrder ?? maxSort + 10;

        _db.CatalogWarehouses.Add(new CatalogWarehouse
        {
            Id = Guid.NewGuid(),
            Name = nameNorm,
            Code = codeNorm,
            Description = string.IsNullOrWhiteSpace(model.Description) ? null : model.Description.Trim(),
            SortOrder = sort,
            CreatedAtUtc = DateTimeOffset.UtcNow
        });

        await _db.SaveChangesAsync(cancellationToken);

        TempData["WarehouseMessage"] = $"Warehouse “{nameNorm}” was created.";
        return RedirectToAction(nameof(Warehouses));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AppRoleGroups.Management)]
    public async Task<IActionResult> DeleteWarehouse(Guid id, CancellationToken cancellationToken)
    {
        var warehouse = await _db.CatalogWarehouses.FirstOrDefaultAsync(w => w.Id == id, cancellationToken);
        if (warehouse is null)
            return RedirectToAction(nameof(Warehouses));

        var used = await _db.InventoryMovements.AsNoTracking()
            .AnyAsync(m => m.FromWarehouseId == id || m.ToWarehouseId == id, cancellationToken);
        if (used)
        {
            TempData["WarehouseError"] =
                $"Cannot delete “{warehouse.Name}” — it appears on historical transfer movements.";
            return RedirectToAction(nameof(Warehouses));
        }

        _db.CatalogWarehouses.Remove(warehouse);
        await _db.SaveChangesAsync(cancellationToken);

        TempData["WarehouseMessage"] = $"Warehouse “{warehouse.Name}” was removed.";
        return RedirectToAction(nameof(Warehouses));
    }

    private async Task<WarehousesPageViewModel> BuildWarehousesPageAsync(CancellationToken cancellationToken)
    {
        var rows = await _db.CatalogWarehouses
            .AsNoTracking()
            .OrderBy(w => w.SortOrder)
            .ThenBy(w => w.Name)
            .Select(w => new WarehouseRowViewModel
            {
                Id = w.Id,
                Name = w.Name,
                Code = w.Code,
                Description = w.Description,
                SortOrder = w.SortOrder
            })
            .ToListAsync(cancellationToken);

        return new WarehousesPageViewModel { Warehouses = rows };
    }

    public async Task<IActionResult> PurchaseOrders(CancellationToken cancellationToken)
    {
        ViewData["BodyClass"] = "bk-po-page";
        ViewData["Title"] = "Invoice entry";
        ViewData["Module"] = "Inventory";

        await MarkFullyReceivedOpenInvoicesAcceptedAsync(cancellationToken);
        var vm = await BuildPurchaseOrdersPageAsync(cancellationToken);
        return View(vm);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreatePurchaseOrder(
        [Bind(Prefix = nameof(PurchaseOrdersPageViewModel.NewOrder))] CreatePurchaseOrderFormModel model,
        CancellationToken cancellationToken)
    {
        ViewData["BodyClass"] = "bk-po-page";
        ViewData["Title"] = "Invoice entry";
        ViewData["Module"] = "Inventory";

        if (!ModelState.IsValid)
        {
            var list = await BuildPurchaseOrdersPageAsync(cancellationToken);
            return View("PurchaseOrders", new PurchaseOrdersPageViewModel
            {
                Orders = list.Orders,
                SupplierOptions = list.SupplierOptions,
                NewOrder = model,
                OpenCreateModal = true
            });
        }

        CatalogSupplier? supplier = null;
        if (model.SupplierId is Guid postedSupplierId && postedSupplierId != Guid.Empty)
            supplier = await _db.CatalogSuppliers.FirstOrDefaultAsync(s => s.Id == postedSupplierId, cancellationToken);

        if (supplier is null)
        {
            ModelState.AddModelError(
                $"{nameof(PurchaseOrdersPageViewModel.NewOrder)}.{nameof(CreatePurchaseOrderFormModel.SupplierId)}",
                "Select a supplier from the directory.");
            var listBad = await BuildPurchaseOrdersPageAsync(cancellationToken);
            return View("PurchaseOrders", new PurchaseOrdersPageViewModel
            {
                Orders = listBad.Orders,
                SupplierOptions = listBad.SupplierOptions,
                NewOrder = model,
                OpenCreateModal = true
            });
        }

        var supplierId = supplier.Id;
        var supplierName = supplier.Name;

        DateTimeOffset? expected = model.ExpectedDate is { } d
            ? new DateTimeOffset(DateTime.SpecifyKind(d.Date, DateTimeKind.Unspecified), TimeSpan.Zero)
            : null;

        PurchaseOrder? po = null;
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var poNumber = await AllocatePoNumberAsync(cancellationToken);
            po = new PurchaseOrder
            {
                Id = Guid.NewGuid(),
                PoNumber = poNumber,
                SupplierId = supplierId,
                SupplierName = supplierName,
                Status = PurchaseOrderStatus.Draft,
                Notes = string.IsNullOrWhiteSpace(model.Notes) ? null : model.Notes.Trim(),
                ExpectedAtUtc = expected,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };

            _db.PurchaseOrders.Add(po);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                TempData["PoMessage"] = $"Invoice {poNumber} started — add the lines from the paper invoice.";
                return RedirectToAction(nameof(PurchaseOrderDetail), new { id = po.Id });
            }
            catch (DbUpdateException) when (attempt < 5)
            {
                _db.ChangeTracker.Clear();
                po = null;
            }
        }

        TempData["PoError"] = "Could not allocate a unique invoice number. Try again.";
        return RedirectToAction(nameof(PurchaseOrders));
    }

    public async Task<IActionResult> PurchaseOrderDetail(Guid id, CancellationToken cancellationToken)
    {
        ViewData["BodyClass"] = "bk-po-detail-page";
        ViewData["Title"] = "Invoice";
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = "Enter what arrived, confirm it matches the invoice, then accept into stock.";

        await MarkInvoiceAcceptedIfFullyReceivedAsync(id, cancellationToken);
        var vm = await BuildPurchaseOrderDetailAsync(id, null, false, cancellationToken);
        if (vm is null)
            return NotFound();

        ViewData["Title"] = vm.PoNumber;
        return View(vm);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddPurchaseOrderLine(
        Guid purchaseOrderId,
        [Bind(Prefix = nameof(PurchaseOrderDetailViewModel.NewLine))] AddPurchaseOrderLineFormModel model,
        CancellationToken cancellationToken)
    {
        var po = await _db.PurchaseOrders.Include(p => p.Lines).FirstOrDefaultAsync(p => p.Id == purchaseOrderId, cancellationToken);
        if (po is null || po.Status != PurchaseOrderStatus.Draft)
            return RedirectToAction(nameof(PurchaseOrders));

        if (!ModelState.IsValid)
        {
            var vm = await BuildPurchaseOrderDetailAsync(purchaseOrderId, model, true, cancellationToken);
            return vm is null ? NotFound() : View("PurchaseOrderDetail", vm);
        }

        if (model.CatalogProductId == Guid.Empty)
        {
            ModelState.AddModelError(
                $"{nameof(PurchaseOrderDetailViewModel.NewLine)}.{nameof(AddPurchaseOrderLineFormModel.CatalogProductId)}",
                "Please select a product.");
            var vmEmpty = await BuildPurchaseOrderDetailAsync(purchaseOrderId, model, true, cancellationToken);
            return vmEmpty is null ? NotFound() : View("PurchaseOrderDetail", vmEmpty);
        }

        if (!await _db.CatalogProducts.AnyAsync(p => p.Id == model.CatalogProductId, cancellationToken))
        {
            ModelState.AddModelError(
                $"{nameof(PurchaseOrderDetailViewModel.NewLine)}.{nameof(AddPurchaseOrderLineFormModel.CatalogProductId)}",
                "Select a valid product.");
            var vmErr = await BuildPurchaseOrderDetailAsync(purchaseOrderId, model, true, cancellationToken);
            return vmErr is null ? NotFound() : View("PurchaseOrderDetail", vmErr);
        }

        var existingLine = po.Lines.FirstOrDefault(l => l.CatalogProductId == model.CatalogProductId);
        if (existingLine is not null)
        {
            existingLine.QuantityOrdered += model.QuantityOrdered;
            existingLine.UnitCost = decimal.Round(model.UnitCost, 2, MidpointRounding.AwayFromZero);
            po.ModifiedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            TempData["PoMessage"] = "Existing line quantity was increased.";
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id = purchaseOrderId });
        }

        _db.PurchaseOrderLines.Add(new PurchaseOrderLine
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = po.Id,
            CatalogProductId = model.CatalogProductId,
            QuantityOrdered = model.QuantityOrdered,
            UnitCost = decimal.Round(model.UnitCost, 2, MidpointRounding.AwayFromZero),
            QuantityReceived = 0
        });

        po.ModifiedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        TempData["PoMessage"] = "Line added.";
        return RedirectToAction(nameof(PurchaseOrderDetail), new { id = purchaseOrderId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdatePurchaseOrderLine(
        Guid lineId,
        int quantityOrdered,
        decimal unitCost,
        CancellationToken cancellationToken)
    {
        var line = await _db.PurchaseOrderLines.Include(l => l.PurchaseOrder)
            .FirstOrDefaultAsync(l => l.Id == lineId, cancellationToken);
        if (line is null)
        {
            if (WantsJson())
                return Json(new { ok = false, error = "That invoice line was not found." });
            return RedirectToAction(nameof(PurchaseOrders));
        }

        var poId = line.PurchaseOrderId;
        if (line.PurchaseOrder.Status != PurchaseOrderStatus.Draft)
        {
            if (WantsJson())
                return Json(new { ok = false, error = "Lines can only be edited while the invoice is being entered." });
            TempData["PoError"] = "Lines can only be edited while the PO is a draft.";
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id = poId });
        }

        if (quantityOrdered < 1 || quantityOrdered > 99_999_999)
        {
            if (WantsJson())
                return Json(new { ok = false, error = "Quantity must be between 1 and 99,999,999." });
            TempData["PoError"] = "Quantity must be between 1 and 99,999,999.";
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id = poId });
        }

        if (unitCost < 0.01m || unitCost > 999_999.99m)
        {
            if (WantsJson())
                return Json(new { ok = false, error = "Unit cost must be between 0.01 and 999,999.99." });
            TempData["PoError"] = "Unit cost must be between 0.01 and 999,999.99.";
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id = poId });
        }

        line.QuantityOrdered = quantityOrdered;
        line.UnitCost = decimal.Round(unitCost, 2, MidpointRounding.AwayFromZero);
        line.PurchaseOrder.ModifiedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        if (WantsJson())
        {
            var orderTotal = await _db.PurchaseOrderLines
                .Where(l => l.PurchaseOrderId == poId)
                .SumAsync(l => l.QuantityOrdered * l.UnitCost, cancellationToken);
            return Json(new
            {
                ok = true,
                quantityOrdered = line.QuantityOrdered,
                unitCost = line.UnitCost,
                lineTotal = line.QuantityOrdered * line.UnitCost,
                orderTotal
            });
        }

        TempData["PoMessage"] = "Line updated.";
        return RedirectToAction(nameof(PurchaseOrderDetail), new { id = poId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateInvoiceCatalogProduct(
        Guid purchaseOrderId,
        [Bind(Prefix = nameof(PurchaseOrderDetailViewModel.NewProduct))] InvoiceNewProductFormModel model,
        CancellationToken cancellationToken)
    {
        var po = await _db.PurchaseOrders.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == purchaseOrderId, cancellationToken);
        if (po is null || po.Status != PurchaseOrderStatus.Draft)
        {
            if (WantsJson())
                return Json(new { ok = false, error = "This invoice is no longer open for entry." });
            return RedirectToAction(nameof(PurchaseOrders));
        }

        var errors = new List<string>();
        var sku = (model.Sku ?? string.Empty).Trim();
        var name = (model.Name ?? string.Empty).Trim();
        if (sku.Length == 0)
            errors.Add("SKU is required.");
        if (name.Length == 0)
            errors.Add("Product name is required.");

        var skuNormalized = sku.ToUpperInvariant();
        if (skuNormalized.Length > 0 &&
            await _db.CatalogProducts.AnyAsync(p => p.Sku.ToUpper() == skuNormalized, cancellationToken))
            errors.Add("That SKU is already in use. Choose another SKU.");

        var barcodeNorm = string.IsNullOrWhiteSpace(model.Barcode) ? null : model.Barcode.Trim();
        if (barcodeNorm is not null &&
            await _db.CatalogProducts.AnyAsync(
                p => p.Barcode != null && p.Barcode.ToUpper() == barcodeNorm.ToUpperInvariant(),
                cancellationToken))
            errors.Add("That barcode is already assigned to another product.");

        var categoryOptions = await LoadOrderedCategoriesAsync(cancellationToken);
        string? categoryToStore = null;
        if (categoryOptions.Count == 0)
            errors.Add("Add at least one category under Inventory → Categories before you can add products.");
        else if (string.IsNullOrWhiteSpace(model.Category))
            errors.Add("Please select a category.");
        else
        {
            var submitted = model.Category.Trim();
            var match = categoryOptions.FirstOrDefault(c =>
                string.Equals(c.Name, submitted, StringComparison.OrdinalIgnoreCase));
            if (match is null)
                errors.Add("Select a category from the list only.");
            else
                categoryToStore = match.Name;
        }

        Guid? brandIdToStore = null;
        if (model.BrandId is { } postedBrand && postedBrand != Guid.Empty)
        {
            if (!await _db.CatalogBrands.AnyAsync(b => b.Id == postedBrand, cancellationToken))
                errors.Add("Select a brand from the list only.");
            else
                brandIdToStore = postedBrand;
        }

        const decimal maxMoney = 999_999.99m;
        if (model.Cost < 0m || model.Cost > maxMoney)
            errors.Add($"Cost must be between 0 and {maxMoney:N2}.");
        if (model.Price < 0m || model.Price > maxMoney)
            errors.Add($"Price must be between 0 and {maxMoney:N2}.");

        if (errors.Count > 0)
        {
            if (WantsJson())
                return Json(new { ok = false, error = string.Join(" ", errors), errors });

            foreach (var err in errors)
                ModelState.AddModelError(string.Empty, err);
            var vmErr = await BuildPurchaseOrderDetailAsync(purchaseOrderId, null, true, cancellationToken);
            return vmErr is null ? NotFound() : View("PurchaseOrderDetail", vmErr);
        }

        var productId = Guid.NewGuid();
        var cost = decimal.Round(model.Cost, 2, MidpointRounding.AwayFromZero);
        var price = decimal.Round(model.Price, 2, MidpointRounding.AwayFromZero);
        _db.CatalogProducts.Add(new CatalogProduct
        {
            Id = productId,
            Sku = sku,
            Name = name,
            Category = categoryToStore!,
            BrandId = brandIdToStore,
            Barcode = barcodeNorm,
            Cost = cost,
            Price = price,
            StockQuantity = 0,
            CreatedAtUtc = DateTimeOffset.UtcNow
        });
        await _db.SaveChangesAsync(cancellationToken);

        if (WantsJson())
        {
            return Json(new
            {
                ok = true,
                product = new
                {
                    id = productId,
                    sku,
                    name,
                    barcode = barcodeNorm,
                    cost
                }
            });
        }

        TempData["PoMessage"] = $"“{name}” was added to the catalog. Add it to the invoice.";
        return RedirectToAction(nameof(PurchaseOrderDetail), new { id = purchaseOrderId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdatePurchaseOrderHeader(
        Guid id,
        string? notes,
        DateTime? expectedDate,
        CancellationToken cancellationToken)
    {
        var po = await _db.PurchaseOrders.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (po is null)
            return RedirectToAction(nameof(PurchaseOrders));

        if (po.Status is not (PurchaseOrderStatus.Draft or PurchaseOrderStatus.Open))
        {
            TempData["PoError"] = "Only draft or open POs can be edited.";
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
        }

        po.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        if (po.Status == PurchaseOrderStatus.Draft)
        {
            po.ExpectedAtUtc = expectedDate is { } d
                ? new DateTimeOffset(DateTime.SpecifyKind(d.Date, DateTimeKind.Unspecified), TimeSpan.Zero)
                : null;
        }

        po.ModifiedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        TempData["PoMessage"] = "PO details updated.";
        return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeletePurchaseOrderLine(Guid lineId, CancellationToken cancellationToken)
    {
        var line = await _db.PurchaseOrderLines.Include(l => l.PurchaseOrder).FirstOrDefaultAsync(l => l.Id == lineId, cancellationToken);
        if (line is null)
            return RedirectToAction(nameof(PurchaseOrders));

        var poId = line.PurchaseOrderId;
        if (line.PurchaseOrder.Status != PurchaseOrderStatus.Draft)
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id = poId });

        _db.PurchaseOrderLines.Remove(line);
        line.PurchaseOrder.ModifiedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        TempData["PoMessage"] = "Line removed.";
        return RedirectToAction(nameof(PurchaseOrderDetail), new { id = poId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SubmitPurchaseOrder(Guid id, CancellationToken cancellationToken)
    {
        var po = await _db.PurchaseOrders.Include(p => p.Lines).FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (po is null || po.Status != PurchaseOrderStatus.Draft)
            return RedirectToAction(nameof(PurchaseOrders));

        if (po.Lines.Count == 0)
        {
            TempData["PoError"] = "Add at least one line before submitting this PO.";
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
        }

        po.Status = PurchaseOrderStatus.Open;
        po.ModifiedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        TempData["PoMessage"] = "PO submitted — you can now receive against open lines.";
        return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelPurchaseOrder(Guid id, CancellationToken cancellationToken)
    {
        var po = await _db.PurchaseOrders.Include(p => p.Lines).FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (po is null)
            return RedirectToAction(nameof(PurchaseOrders));

        if (po.Status == PurchaseOrderStatus.Draft)
        {
            po.Status = PurchaseOrderStatus.Cancelled;
            po.ModifiedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            TempData["PoMessage"] = $"PO {po.PoNumber} was cancelled.";
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
        }

        if (po.Status == PurchaseOrderStatus.Open)
        {
            var anyReceived = po.Lines.Any(l => l.QuantityReceived > 0);
            if (anyReceived)
            {
                TempData["PoError"] =
                    "This PO has receipts. Use “Close short” to stop remaining receiving, or keep receiving.";
                return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
            }

            po.Status = PurchaseOrderStatus.Cancelled;
            po.ModifiedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            TempData["PoMessage"] = $"Open PO {po.PoNumber} was cancelled (nothing received).";
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
        }

        return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AppRoleGroups.Management)]
    public async Task<IActionResult> ClosePurchaseOrderShort(Guid id, CancellationToken cancellationToken)
    {
        var po = await _db.PurchaseOrders.Include(p => p.Lines).FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (po is null)
            return RedirectToAction(nameof(PurchaseOrders));

        if (po.Status != PurchaseOrderStatus.Open)
        {
            TempData["PoError"] = "Only open POs can be closed short.";
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
        }

        var remaining = po.Lines.Sum(l => Math.Max(0, l.QuantityOrdered - l.QuantityReceived));
        if (remaining <= 0)
        {
            TempData["PoError"] = "Nothing remaining — receive the last units or leave as fully received.";
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
        }

        var note = $"Closed short {DateTimeOffset.UtcNow:yyyy-MM-dd} — {remaining:N0} unit(s) not received.";
        po.Notes = string.IsNullOrWhiteSpace(po.Notes) ? note : $"{po.Notes.Trim()}\n{note}";
        po.Status = PurchaseOrderStatus.Cancelled;
        po.ModifiedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        TempData["PoMessage"] =
            $"PO {po.PoNumber} closed short. Received stock was kept; remaining qty will not be received.";
        return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeletePurchaseOrder(Guid id, CancellationToken cancellationToken)
    {
        var po = await _db.PurchaseOrders.Include(p => p.Lines).FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (po is null || po.Status != PurchaseOrderStatus.Draft)
            return RedirectToAction(nameof(PurchaseOrders));

        _db.PurchaseOrders.Remove(po);
        await _db.SaveChangesAsync(cancellationToken);

        TempData["PoMessage"] = $"Draft PO {po.PoNumber} was deleted.";
        return RedirectToAction(nameof(PurchaseOrders));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReceivePurchaseOrderLine(Guid lineId, int quantity, CancellationToken cancellationToken)
    {
        var linePeek = await _db.PurchaseOrderLines.AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == lineId, cancellationToken);
        if (linePeek is null)
            return RedirectToAction(nameof(PurchaseOrders));

        var (success, error, move, po) = await _ledger.ReceivePurchaseOrderLineAtomicAsync(
            lineId,
            quantity,
            cancellationToken);

        if (!success || move is null || po is null)
        {
            TempData["PoError"] = error ?? "Receive failed.";
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id = linePeek.PurchaseOrderId });
        }

        var msg = po.Status == PurchaseOrderStatus.Received
            ? "Invoice accepted — all lines are in stock."
            : $"Received {quantity:N0} unit(s) into stock.";

        msg += $" Movement {move.MovementNumber}.";
        if (move.JournalReference is not null)
            msg += $" GL {move.JournalReference}.";
        else if (!string.IsNullOrWhiteSpace(move.GlSkipReason))
            msg += $" ({move.GlSkipReason})";

        TempData["PoMessage"] = msg;
        return RedirectToAction(nameof(PurchaseOrderDetail), new { id = po.Id });
    }

    /// <summary>
    /// Confirm the entered lines match the paper invoice, then put every remaining qty into stock.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AcceptInvoice(Guid id, bool confirmed, CancellationToken cancellationToken)
    {
        if (!confirmed)
        {
            TempData["PoError"] = "Confirm that the lines match the paper invoice before accepting.";
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
        }

        var po = await _db.PurchaseOrders.Include(p => p.Lines).FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (po is null)
            return RedirectToAction(nameof(PurchaseOrders));

        if (po.Status is PurchaseOrderStatus.Received or PurchaseOrderStatus.Cancelled)
        {
            TempData["PoError"] = "This invoice is already closed.";
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
        }

        if (po.Lines.Count == 0)
        {
            TempData["PoError"] = "Add the invoice lines before accepting.";
            return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
        }

        if (po.Status == PurchaseOrderStatus.Draft)
        {
            po.Status = PurchaseOrderStatus.Open;
            po.ModifiedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
        }

        var pending = po.Lines
            .Select(l => new { l.Id, Remaining = Math.Max(0, l.QuantityOrdered - l.QuantityReceived) })
            .Where(x => x.Remaining > 0)
            .ToList();

        foreach (var line in pending)
        {
            var (success, error, _, _) = await _ledger.ReceivePurchaseOrderLineAtomicAsync(
                line.Id,
                line.Remaining,
                cancellationToken);
            if (!success)
            {
                TempData["PoError"] = error ?? "Could not accept the invoice. Some lines may already be in stock.";
                return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
            }
        }

        await MarkInvoiceAcceptedIfFullyReceivedAsync(id, cancellationToken);

        TempData["PoMessage"] = $"Invoice {po.PoNumber} accepted — stock was updated for every line.";
        return RedirectToAction(nameof(PurchaseOrderDetail), new { id });
    }

    private async Task<string> AllocatePoNumberAsync(CancellationToken cancellationToken)
    {
        var prefix = $"PO-{DateTime.UtcNow:yyyyMMdd}-";
        var existing = await _db.PurchaseOrders
            .AsNoTracking()
            .Where(p => p.PoNumber.StartsWith(prefix))
            .Select(p => p.PoNumber)
            .ToListAsync(cancellationToken);

        var max = 0;
        foreach (var pn in existing)
        {
            if (pn.Length <= prefix.Length)
                continue;
            var suffix = pn[prefix.Length..];
            if (int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > max)
                max = n;
        }

        return $"{prefix}{(max + 1):D4}";
    }

    private async Task MarkFullyReceivedOpenInvoicesAcceptedAsync(CancellationToken cancellationToken)
    {
        var openIds = await _db.PurchaseOrders
            .AsNoTracking()
            .Where(p => p.Status == PurchaseOrderStatus.Open)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);

        foreach (var id in openIds)
            await MarkInvoiceAcceptedIfFullyReceivedAsync(id, cancellationToken);
    }

    private async Task MarkInvoiceAcceptedIfFullyReceivedAsync(Guid id, CancellationToken cancellationToken)
    {
        _db.ChangeTracker.Clear();
        var po = await _db.PurchaseOrders
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (po is null || po.Status != PurchaseOrderStatus.Open)
            return;
        if (po.Lines.Count == 0 || po.Lines.Any(l => l.QuantityReceived < l.QuantityOrdered))
            return;

        po.Status = PurchaseOrderStatus.Received;
        po.ModifiedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task<PurchaseOrdersPageViewModel> BuildPurchaseOrdersPageAsync(CancellationToken cancellationToken)
    {
        var pos = await _db.PurchaseOrders
            .AsNoTracking()
            .Include(p => p.Lines)
            .OrderByDescending(p => p.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        var rows = pos
            .Select(p => new PurchaseOrderListRowViewModel
            {
                Id = p.Id,
                PoNumber = p.PoNumber,
                SupplierName = p.SupplierName,
                Status = p.Status,
                LineCount = p.Lines.Count,
                LineTotal = p.Lines.Sum(l => l.QuantityOrdered * l.UnitCost),
                CreatedAtUtc = p.CreatedAtUtc,
                ModifiedAtUtc = p.ModifiedAtUtc ?? p.CreatedAtUtc
            })
            .ToList();

        return new PurchaseOrdersPageViewModel
        {
            Orders = rows,
            SupplierOptions = await LoadCatalogSupplierOptionsAsync(cancellationToken)
        };
    }

    private async Task<IReadOnlyList<CatalogSupplierOption>> LoadCatalogSupplierOptionsAsync(CancellationToken cancellationToken) =>
        await _db.CatalogSuppliers
            .AsNoTracking()
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Name)
            .Select(s => new CatalogSupplierOption { Id = s.Id, Name = s.Name, Code = s.Code })
            .ToListAsync(cancellationToken);

    private async Task<PurchaseOrderDetailViewModel?> BuildPurchaseOrderDetailAsync(
        Guid purchaseOrderId,
        AddPurchaseOrderLineFormModel? newLine,
        bool openAddLineModal,
        CancellationToken cancellationToken)
    {
        var po = await _db.PurchaseOrders
            .AsNoTracking()
            .Include(p => p.Supplier)
            .Include(p => p.Lines)
            .ThenInclude(l => l.CatalogProduct)
            .FirstOrDefaultAsync(p => p.Id == purchaseOrderId, cancellationToken);

        if (po is null)
            return null;

        var lineRows = po.Lines
            .OrderBy(l => l.CatalogProduct.Sku)
            .Select(l => new PurchaseOrderLineRowViewModel
            {
                LineId = l.Id,
                CatalogProductId = l.CatalogProductId,
                ProductSku = l.CatalogProduct.Sku,
                ProductBarcode = l.CatalogProduct.Barcode,
                ProductName = l.CatalogProduct.Name,
                QuantityOrdered = l.QuantityOrdered,
                UnitCost = l.UnitCost,
                QuantityReceived = l.QuantityReceived
            })
            .ToList();

        var productOptions = await _db.CatalogProducts
            .AsNoTracking()
            .OrderBy(p => p.Name)
            .Select(p => new CatalogProductOption
            {
                Id = p.Id,
                Sku = p.Sku,
                Name = p.Name,
                Barcode = p.Barcode,
                Cost = p.Cost
            })
            .ToListAsync(cancellationToken);

        return new PurchaseOrderDetailViewModel
        {
            PurchaseOrderId = po.Id,
            PoNumber = po.PoNumber,
            SupplierName = po.SupplierName,
            UsesDirectorySupplier = po.SupplierId.HasValue,
            SupplierDirectoryCode = po.Supplier?.Code,
            Status = po.Status,
            Notes = po.Notes,
            ExpectedAtUtc = po.ExpectedAtUtc,
            CreatedAtUtc = po.CreatedAtUtc,
            Lines = lineRows,
            ProductOptions = productOptions,
            CategoryOptions = await LoadOrderedCategoriesAsync(cancellationToken),
            BrandOptions = await LoadOrderedBrandsAsync(cancellationToken),
            NewLine = newLine ?? new AddPurchaseOrderLineFormModel(),
            OpenAddLineModal = openAddLineModal
        };
    }

    private bool WantsJson() =>
        string.Equals(Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase)
        || (Request.Headers.Accept.ToString()?.Contains("application/json", StringComparison.OrdinalIgnoreCase) ?? false);

    public async Task<IActionResult> SupplierNotes(CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Supplier notes";
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = "What to ask each supplier for next time they come — notes only, no stock change.";

        var notes = await _supplierNotes.GetAllAsync(cancellationToken);
        var suppliers = await LoadCatalogSupplierOptionsAsync(cancellationToken);
        return View(new SupplierNotesPageViewModel
        {
            Notes = notes,
            SupplierOptions = suppliers
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddSupplierNote(SupplierNoteFormModel model, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(model.Body))
        {
            TempData["SupplierNoteError"] = "Write what you want from the supplier.";
            return RedirectToAction(nameof(SupplierNotes));
        }

        Guid? supplierId = null;
        var supplierName = (model.SupplierName ?? string.Empty).Trim();
        if (model.SupplierId is Guid sid && sid != Guid.Empty)
        {
            var sup = await _db.CatalogSuppliers.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == sid, cancellationToken);
            if (sup is null)
            {
                TempData["SupplierNoteError"] = "That supplier is no longer in the directory.";
                return RedirectToAction(nameof(SupplierNotes));
            }

            supplierId = sup.Id;
            supplierName = sup.Name;
        }

        if (supplierName.Length == 0)
        {
            TempData["SupplierNoteError"] = "Pick a supplier or type a name.";
            return RedirectToAction(nameof(SupplierNotes));
        }

        await _supplierNotes.UpsertAsync(new SupplierNoteRecord
        {
            Id = Guid.NewGuid(),
            SupplierId = supplierId,
            SupplierName = supplierName,
            Body = model.Body.Trim(),
            CreatedAtUtc = DateTimeOffset.UtcNow
        }, cancellationToken);

        TempData["SupplierNoteMessage"] = $"Note saved for {supplierName}.";
        return RedirectToAction(nameof(SupplierNotes));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleSupplierNote(Guid id, CancellationToken cancellationToken)
    {
        var note = await _supplierNotes.GetByIdAsync(id, cancellationToken);
        if (note is null)
            return RedirectToAction(nameof(SupplierNotes));

        note.IsDone = !note.IsDone;
        note.ModifiedAtUtc = DateTimeOffset.UtcNow;
        await _supplierNotes.UpsertAsync(note, cancellationToken);
        return RedirectToAction(nameof(SupplierNotes));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteSupplierNote(Guid id, CancellationToken cancellationToken)
    {
        await _supplierNotes.DeleteAsync(id, cancellationToken);
        TempData["SupplierNoteMessage"] = "Note removed.";
        return RedirectToAction(nameof(SupplierNotes));
    }

    public async Task<IActionResult> Suppliers(CancellationToken cancellationToken)
    {
        ViewData["BodyClass"] = "bk-suppliers-page";
        ViewData["Title"] = "Suppliers";
        ViewData["Module"] = "Inventory";

        var vm = await BuildSuppliersPageAsync(cancellationToken);
        return View(vm);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AppRoleGroups.Management)]
    public async Task<IActionResult> AddSupplier(
        [Bind(Prefix = nameof(SuppliersPageViewModel.NewSupplier))] AddSupplierFormModel model,
        CancellationToken cancellationToken)
    {
        ViewData["BodyClass"] = "bk-suppliers-page";
        ViewData["Title"] = "Suppliers";
        ViewData["Module"] = "Inventory";

        var nameNorm = model.Name.Trim();
        if (nameNorm.Length > 0 &&
            await _db.CatalogSuppliers.AnyAsync(
                s => s.Name.ToUpper() == nameNorm.ToUpperInvariant(),
                cancellationToken))
        {
            ModelState.AddModelError(
                $"{nameof(SuppliersPageViewModel.NewSupplier)}.{nameof(AddSupplierFormModel.Name)}",
                "A supplier with that name already exists.");
        }

        var codeNorm = string.IsNullOrWhiteSpace(model.Code) ? null : model.Code.Trim();
        if (codeNorm is not null &&
            await _db.CatalogSuppliers.AnyAsync(
                s => s.Code != null && s.Code.ToUpper() == codeNorm.ToUpperInvariant(),
                cancellationToken))
        {
            ModelState.AddModelError(
                $"{nameof(SuppliersPageViewModel.NewSupplier)}.{nameof(AddSupplierFormModel.Code)}",
                "That code is already in use. Choose another code or leave it blank.");
        }

        if (!ModelState.IsValid)
        {
            var vm = await BuildSuppliersPageAsync(cancellationToken);
            return View("Suppliers", new SuppliersPageViewModel
            {
                Suppliers = vm.Suppliers,
                NewSupplier = model,
                OpenAddModal = true
            });
        }

        var emailNorm = string.IsNullOrWhiteSpace(model.Email) ? null : model.Email.Trim();

        var maxSort = await _db.CatalogSuppliers.AnyAsync(cancellationToken)
            ? await _db.CatalogSuppliers.MaxAsync(s => s.SortOrder, cancellationToken)
            : 0;
        var sort = model.SortOrder ?? maxSort + 10;

        _db.CatalogSuppliers.Add(new CatalogSupplier
        {
            Id = Guid.NewGuid(),
            Name = nameNorm,
            Code = codeNorm,
            Phone = string.IsNullOrWhiteSpace(model.Phone) ? null : model.Phone.Trim(),
            Email = emailNorm,
            Description = string.IsNullOrWhiteSpace(model.Description) ? null : model.Description.Trim(),
            SortOrder = sort,
            CreatedAtUtc = DateTimeOffset.UtcNow
        });

        await _db.SaveChangesAsync(cancellationToken);

        TempData["SupplierMessage"] = $"Supplier “{nameNorm}” was added.";
        return RedirectToAction(nameof(Suppliers));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AppRoleGroups.Management)]
    public async Task<IActionResult> DeleteSupplier(Guid id, CancellationToken cancellationToken)
    {
        var supplier = await _db.CatalogSuppliers.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (supplier is null)
            return RedirectToAction(nameof(Suppliers));

        var openOrDraft = await _db.PurchaseOrders.CountAsync(
            p => p.SupplierId == id
                 && (p.Status == PurchaseOrderStatus.Draft || p.Status == PurchaseOrderStatus.Open),
            cancellationToken);
        if (openOrDraft > 0)
        {
            TempData["SupplierError"] =
                $"Cannot delete “{supplier.Name}” — {openOrDraft} draft/open purchase order(s) still reference this supplier.";
            return RedirectToAction(nameof(Suppliers));
        }

        // Closed POs keep SupplierName snapshot; clear the FK so the directory row can go.
        var closed = await _db.PurchaseOrders
            .Where(p => p.SupplierId == id)
            .ToListAsync(cancellationToken);
        foreach (var po in closed)
            po.SupplierId = null;

        _db.CatalogSuppliers.Remove(supplier);
        await _db.SaveChangesAsync(cancellationToken);

        TempData["SupplierMessage"] = closed.Count > 0
            ? $"Supplier “{supplier.Name}” was removed. {closed.Count} closed PO(s) kept the supplier name."
            : $"Supplier “{supplier.Name}” was removed.";
        return RedirectToAction(nameof(Suppliers));
    }

    private async Task<SuppliersPageViewModel> BuildSuppliersPageAsync(CancellationToken cancellationToken)
    {
        var poCounts = await _db.PurchaseOrders
            .AsNoTracking()
            .Where(p => p.SupplierId != null)
            .GroupBy(p => p.SupplierId!.Value)
            .Select(g => new { SupplierId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var countMap = poCounts.ToDictionary(x => x.SupplierId, x => x.Count);

        var suppliers = await _db.CatalogSuppliers
            .AsNoTracking()
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Name)
            .ToListAsync(cancellationToken);

        var rows = suppliers
            .Select(s => new SupplierRowViewModel
            {
                Id = s.Id,
                Name = s.Name,
                Code = s.Code,
                Phone = s.Phone,
                Email = s.Email,
                Description = s.Description,
                SortOrder = s.SortOrder,
                PurchaseOrderCount = countMap.TryGetValue(s.Id, out var c) ? c : 0
            })
            .ToList();

        return new SuppliersPageViewModel { Suppliers = rows };
    }

    [HttpGet]
    public IActionResult Movements() => RedirectToAction(nameof(Returns));

    [HttpGet]
    public async Task<IActionResult> Returns(string? reference, CancellationToken cancellationToken)
    {
        ViewData["BodyClass"] = "bk-returns-page";
        ViewData["Title"] = "Return";
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = "Customer returns, supplier returns, and damage write-offs.";

        CreateInventoryMovementFormModel? form = null;
        var openCreateModal = false;
        if (!string.IsNullOrWhiteSpace(reference))
        {
            form = new CreateInventoryMovementFormModel
            {
                Type = InventoryMovementType.CustomerReturn,
                SourceReference = reference.Trim()
            };
            openCreateModal = true;
        }

        return View("Movements", await BuildMovementsPageAsync(cancellationToken, form, openCreateModal, reference));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AppRoleGroups.Management)]
    public async Task<IActionResult> CreateMovement(
        [Bind(Prefix = "Form")] CreateInventoryMovementFormModel model,
        CancellationToken cancellationToken)
    {
        ViewData["BodyClass"] = "bk-returns-page";
        ViewData["Title"] = "Return";
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = "Customer returns, supplier returns, and damage write-offs.";

        async Task<IActionResult> RedisplayAsync() =>
            View("Movements", await BuildMovementsPageAsync(cancellationToken, model, openCreateModal: true));

        if (!ModelState.IsValid)
            return await RedisplayAsync();

        var allowed = new HashSet<InventoryMovementType>
        {
            InventoryMovementType.CustomerReturn,
            InventoryMovementType.SupplierReturn,
            InventoryMovementType.Damage
        };

        if (!Enum.IsDefined(model.Type) || !allowed.Contains(model.Type))
        {
            ModelState.AddModelError(
                string.Empty,
                model.Type is InventoryMovementType.Transfer
                    ? "Transfers are disabled until per-warehouse stock is implemented. Use Stock adjustments instead."
                    : "Use Purchase orders or POS for purchases and sales. Allowed types: customer return, supplier return, damage.");
            return await RedisplayAsync();
        }

        if (model.UnitCost is < 0)
        {
            ModelState.AddModelError("Form.UnitCost", "Unit cost cannot be negative.");
            return await RedisplayAsync();
        }

        if (model.Type == InventoryMovementType.CustomerReturn)
        {
            if (string.IsNullOrWhiteSpace(model.SourceReference))
            {
                ModelState.AddModelError("Form.SourceReference", "Enter the original sale number or receipt reference.");
                return await RedisplayAsync();
            }

            if (model.RefundAmount is < 0)
            {
                ModelState.AddModelError("Form.RefundAmount", "Refund amount cannot be negative.");
                return await RedisplayAsync();
            }
        }

        if (model.Type == InventoryMovementType.SupplierReturn)
        {
            if (string.IsNullOrWhiteSpace(model.SourceReference))
            {
                ModelState.AddModelError("Form.SourceReference", "Enter a PO number or supplier reference.");
                return await RedisplayAsync();
            }
        }

        if (model.Type == InventoryMovementType.CustomerReturn && !string.IsNullOrWhiteSpace(model.SourceReference))
        {
            var saleNumber = model.SourceReference.Trim();
            var sale = await _db.PosSales.AsNoTracking()
                .Include(s => s.Lines)
                .FirstOrDefaultAsync(s => s.SaleNumber == saleNumber, cancellationToken);
            if (sale is not null)
            {
                var soldQty = sale.Lines
                    .Where(l => l.CatalogProductId == model.CatalogProductId)
                    .Sum(l => l.Quantity);
                if (soldQty <= 0)
                {
                    ModelState.AddModelError("Form.CatalogProductId", "Choose a product from this sale.");
                    return await RedisplayAsync();
                }

                var alreadyReturned = await _db.InventoryMovements.AsNoTracking()
                    .Where(m => m.Type == InventoryMovementType.CustomerReturn
                                && m.SourceReference == saleNumber
                                && m.CatalogProductId == model.CatalogProductId)
                    .SumAsync(m => (int?)m.Quantity, cancellationToken) ?? 0;
                var remaining = soldQty - alreadyReturned;
                if (model.Quantity > remaining)
                {
                    ModelState.AddModelError(
                        "Form.Quantity",
                        remaining <= 0
                            ? "This product from the sale has already been returned."
                            : $"Only {remaining} of this product can still be returned from the sale.");
                    return await RedisplayAsync();
                }
            }
        }

        // Normalize fields that only apply to certain types.
        Guid? fromWh = null;
        Guid? toWh = null;
        decimal? refund = model.Type == InventoryMovementType.CustomerReturn ? model.RefundAmount : null;
        var sourceRef = model.Type is InventoryMovementType.SupplierReturn or InventoryMovementType.CustomerReturn
            ? model.SourceReference?.Trim()
            : null;

        var result = await _ledger.RecordWithRetryAsync(new InventoryMovementCommand
        {
            Type = model.Type,
            CatalogProductId = model.CatalogProductId,
            Quantity = model.Quantity,
            UnitCost = model.UnitCost,
            FromWarehouseId = fromWh,
            ToWarehouseId = toWh,
            RefundAmount = refund,
            SourceReference = sourceRef,
            Notes = model.Notes
        }, cancellationToken);

        if (!result.Success)
        {
            ModelState.AddModelError(string.Empty, result.Error ?? "Could not record movement.");
            return await RedisplayAsync();
        }

        // When returning to a supplier against a known PO, reduce QuantityReceived so the PO stays accurate.
        if (model.Type == InventoryMovementType.SupplierReturn && !string.IsNullOrWhiteSpace(sourceRef))
        {
            var po = await _db.PurchaseOrders
                .Include(p => p.Lines)
                .FirstOrDefaultAsync(p => p.PoNumber == sourceRef, cancellationToken);
            var line = po?.Lines.FirstOrDefault(l => l.CatalogProductId == model.CatalogProductId);
            if (line is not null && line.QuantityReceived > 0)
            {
                var reduce = Math.Min(model.Quantity, line.QuantityReceived);
                line.QuantityReceived -= reduce;
                if (po!.Status == PurchaseOrderStatus.Received)
                    po.Status = PurchaseOrderStatus.Open;
                po.ModifiedAtUtc = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
            }
        }

        var gl = result.JournalReference is not null
            ? $" · GL {result.JournalReference}"
            : result.GlSkipReason is not null
                ? $" ({result.GlSkipReason})"
                : string.Empty;

        TempData["MovementMessage"] = $"Recorded {InventoryMovementLabels.For(model.Type)} — {result.MovementNumber}{gl}.";
        return RedirectToAction(nameof(Returns));
    }

    private async Task<InventoryMovementsPageViewModel> BuildMovementsPageAsync(
        CancellationToken cancellationToken,
        CreateInventoryMovementFormModel? form,
        bool openCreateModal = false,
        string? saleReference = null)
    {
        var returnTypes = new[]
        {
            InventoryMovementType.CustomerReturn,
            InventoryMovementType.SupplierReturn,
            InventoryMovementType.Damage
        };

        var movements = await _db.InventoryMovements.AsNoTracking()
            .Where(m => returnTypes.Contains(m.Type))
            .OrderByDescending(m => m.CreatedAtUtc)
            .ThenByDescending(m => m.MovementNumber)
            .Take(80)
            .Select(m => new
            {
                m.Id,
                m.MovementNumber,
                m.Type,
                m.CreatedAtUtc,
                m.Quantity,
                m.QuantityDelta,
                m.TotalCost,
                m.JournalReference,
                m.GlSkipReason,
                m.SourceReference,
                m.Notes,
                FromWarehouse = m.FromWarehouse != null ? m.FromWarehouse.Name : null,
                ToWarehouse = m.ToWarehouse != null ? m.ToWarehouse.Name : null,
                ProductName = m.ProductName ?? (m.CatalogProduct != null ? m.CatalogProduct.Name : "Removed product"),
                Sku = m.ProductSku ?? (m.CatalogProduct != null ? m.CatalogProduct.Sku : "—")
            })
            .ToListAsync(cancellationToken);

        var rows = movements.Select(m => new InventoryMovementRowViewModel
        {
            Id = m.Id,
            MovementNumber = m.MovementNumber,
            Type = m.Type,
            TypeLabel = InventoryMovementLabels.For(m.Type),
            CreatedAtUtc = m.CreatedAtUtc,
            ProductName = m.ProductName,
            Sku = m.Sku,
            Quantity = m.Quantity,
            QuantityDelta = m.QuantityDelta,
            TotalCost = m.TotalCost,
            JournalReference = m.JournalReference,
            GlSkipReason = m.GlSkipReason,
            SourceReference = m.SourceReference,
            Notes = m.Notes,
            FromWarehouseName = m.FromWarehouse,
            ToWarehouseName = m.ToWarehouse
        }).ToList();

        var products = await _db.CatalogProducts.AsNoTracking()
            .OrderBy(p => p.Name)
            .Select(p => new ProductPickOptionViewModel
            {
                Id = p.Id,
                Name = p.Name,
                Sku = p.Sku,
                Barcode = p.Barcode,
                Label = $"{p.Sku} — {p.Name}",
                StockQuantity = p.StockQuantity,
                Cost = p.Cost
            })
            .ToListAsync(cancellationToken);

        var warehouses = await _db.CatalogWarehouses.AsNoTracking()
            .OrderBy(w => w.SortOrder)
            .ThenBy(w => w.Name)
            .Select(w => new WarehousePickOptionViewModel
            {
                Id = w.Id,
                Label = string.IsNullOrWhiteSpace(w.Code) ? w.Name : $"{w.Code} — {w.Name}"
            })
            .ToListAsync(cancellationToken);

        var resolvedSaleReference = !string.IsNullOrWhiteSpace(saleReference)
            ? saleReference.Trim()
            : form?.Type == InventoryMovementType.CustomerReturn
                ? form.SourceReference?.Trim()
                : null;

        DateTimeOffset? saleCompletedAt = null;
        IReadOnlyList<SaleReturnProductViewModel> saleProducts = Array.Empty<SaleReturnProductViewModel>();
        var pageForm = form ?? new CreateInventoryMovementFormModel();

        if (!string.IsNullOrWhiteSpace(resolvedSaleReference))
        {
            var sale = await _db.PosSales.AsNoTracking()
                .Include(s => s.Lines)
                .FirstOrDefaultAsync(s => s.SaleNumber == resolvedSaleReference, cancellationToken);
            if (sale is not null)
            {
                saleCompletedAt = sale.CompletedAtUtc;
                var returnedByProduct = await _db.InventoryMovements.AsNoTracking()
                    .Where(m => m.Type == InventoryMovementType.CustomerReturn
                                && m.SourceReference == sale.SaleNumber
                                && m.CatalogProductId != null)
                    .GroupBy(m => m.CatalogProductId!.Value)
                    .Select(g => new { ProductId = g.Key, Quantity = g.Sum(x => x.Quantity) })
                    .ToDictionaryAsync(x => x.ProductId, x => x.Quantity, cancellationToken);

                var productIds = sale.Lines
                    .Where(l => l.CatalogProductId is Guid)
                    .Select(l => l.CatalogProductId!.Value)
                    .Distinct()
                    .ToList();
                var catalog = await _db.CatalogProducts.AsNoTracking()
                    .Where(p => productIds.Contains(p.Id))
                    .ToDictionaryAsync(p => p.Id, cancellationToken);

                saleProducts = sale.Lines
                    .Where(l => l.CatalogProductId is Guid)
                    .GroupBy(l => l.CatalogProductId!.Value)
                    .Select(g =>
                    {
                        var first = g.First();
                        catalog.TryGetValue(g.Key, out var product);
                        returnedByProduct.TryGetValue(g.Key, out var returnedQty);
                        var soldQty = g.Sum(x => x.Quantity);
                        var remaining = Math.Max(0, soldQty - returnedQty);
                        var unitPrice = soldQty > 0 ? g.Sum(x => x.LineTotal) / soldQty : first.UnitPrice;
                        return new SaleReturnProductViewModel
                        {
                            Id = g.Key,
                            Name = product?.Name ?? first.ProductName,
                            Sku = product?.Sku ?? first.Sku,
                            Barcode = product?.Barcode,
                            SoldQuantity = soldQty,
                            ReturnedQuantity = returnedQty,
                            RemainingQuantity = remaining,
                            UnitPrice = unitPrice,
                            UnitCost = first.UnitCost > 0 ? first.UnitCost : product?.Cost ?? 0m,
                            StockQuantity = product?.StockQuantity ?? 0
                        };
                    })
                    .OrderBy(p => p.Name)
                    .ToList();

                pageForm.Type = InventoryMovementType.CustomerReturn;
                pageForm.SourceReference = sale.SaleNumber;

                var remainingProducts = saleProducts.Where(p => p.RemainingQuantity > 0).ToList();
                if (pageForm.CatalogProductId == Guid.Empty && remainingProducts.Count == 1)
                {
                    pageForm.CatalogProductId = remainingProducts[0].Id;
                    pageForm.Quantity = 1;
                    pageForm.UnitCost ??= remainingProducts[0].UnitCost;
                    pageForm.RefundAmount ??= remainingProducts[0].UnitPrice;
                }
            }
        }

        return new InventoryMovementsPageViewModel
        {
            RecentMovements = rows,
            Products = products,
            Warehouses = warehouses,
            Form = pageForm,
            OpenCreateModal = openCreateModal,
            SaleReference = saleProducts.Count > 0 ? resolvedSaleReference : null,
            SaleCompletedAtUtc = saleCompletedAt,
            SaleProducts = saleProducts
        };
    }

    public async Task<IActionResult> RepairParts(bool add, CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Repair parts";
        ViewData["Module"] = "Inventory";
        ViewData["StoreDisplayName"] = await LoadStoreDisplayNameAsync(cancellationToken);

        await _repairParts.EnsureReadyAsync(cancellationToken);

        return View(await BuildRepairPartsPageViewModelAsync(null, add, cancellationToken));
    }

    [HttpGet]
    public IActionResult NewRepairPart()
    {
        return RedirectToAction(nameof(RepairParts), new { add = true });
    }

    [HttpGet]
    public async Task<IActionResult> EditRepairPart(Guid id, CancellationToken cancellationToken)
    {
        var product = await LoadRepairPartProductAsync(id, cancellationToken);
        if (product is null)
        {
            TempData["RepairPartError"] = "Repair part not found.";
            return RedirectToAction(nameof(RepairParts));
        }

        ViewData["Title"] = "Edit repair part";
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = "Update this Repair Parts item or reprint the barcode label.";
        ViewData["StoreDisplayName"] = await LoadStoreDisplayNameAsync(cancellationToken);

        return View("RepairPartForm", ToRepairPartForm(product, await LoadOrderedBrandsAsync(cancellationToken)));
    }

    [HttpGet]
    public async Task<IActionResult> RepairPart(Guid id, CancellationToken cancellationToken)
    {
        var product = await LoadRepairPartProductAsync(id, cancellationToken);
        if (product is null)
            return NotFound();

        ViewData["Title"] = product.Name;
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = "Repair part detail and barcode label.";
        ViewData["PrintBarcode"] = string.Equals(Request.Query["printBarcode"], "1", StringComparison.Ordinal);
        ViewData["StoreDisplayName"] = await LoadStoreDisplayNameAsync(cancellationToken);

        return View(ToRepairPartDetail(product));
    }

    [HttpGet]
    public async Task<IActionResult> NextRepairPartBarcode(CancellationToken cancellationToken)
    {
        var barcode = await AllocateRepairPartBarcodeAsync(cancellationToken);
        return Json(new { barcode });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveRepairPart(RepairPartFormModel model, CancellationToken cancellationToken)
    {
        var isEdit = model.ProductId is { } editId && editId != Guid.Empty;
        ViewData["Title"] = isEdit ? "Edit repair part" : "Add repair part";
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = isEdit
            ? "Update this Repair Parts item or reprint the barcode label."
            : "Add a Repair Parts catalog item and print a barcode label.";
        ViewData["StoreDisplayName"] = await LoadStoreDisplayNameAsync(cancellationToken);

        await _repairParts.EnsureReadyAsync(cancellationToken);
        model.BrandOptions = await LoadOrderedBrandsAsync(cancellationToken);
        model.Barcode = (model.Barcode ?? string.Empty).Trim().ToUpperInvariant();
        model.Name = (model.Name ?? string.Empty).Trim();
        model.Sku = (model.Sku ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(model.Sku) && !string.IsNullOrWhiteSpace(model.Barcode))
            model.Sku = model.Barcode;

        if (model.BrandId is { } postedBrand && postedBrand != Guid.Empty &&
            !await _db.CatalogBrands.AnyAsync(b => b.Id == postedBrand, cancellationToken))
        {
            ModelState.AddModelError(nameof(model.BrandId), "Select a brand from the list only.");
        }

        if (string.IsNullOrWhiteSpace(model.Sku))
        {
            ModelState.AddModelError(nameof(model.Sku), "SKU is required.");
        }
        else if (await _db.CatalogProducts.AnyAsync(
                     p => p.Sku.ToUpper() == model.Sku.ToUpperInvariant()
                          && (!isEdit || p.Id != model.ProductId),
                     cancellationToken))
        {
            ModelState.AddModelError(nameof(model.Sku), "That SKU is already in use. Choose another SKU.");
        }

        if (string.IsNullOrWhiteSpace(model.Barcode))
        {
            ModelState.AddModelError(nameof(model.Barcode), "Generate a barcode before saving.");
        }
        else if (await _db.CatalogProducts.AnyAsync(
                     p => p.Barcode != null
                          && p.Barcode.ToUpper() == model.Barcode
                          && (!isEdit || p.Id != model.ProductId),
                     cancellationToken)
                 || await _usedDevices.BarcodeExistsAsync(model.Barcode, null, cancellationToken))
        {
            ModelState.AddModelError(nameof(model.Barcode), "That barcode is already assigned. Generate a new one.");
        }

        if (!ModelState.IsValid)
        {
            if (string.IsNullOrWhiteSpace(model.Barcode))
                model.Barcode = await AllocateRepairPartBarcodeAsync(cancellationToken);

            if (!isEdit)
            {
                ViewData["Title"] = "Repair parts";
                ViewData["Module"] = "Inventory";
                ViewData["ModuleSubtitle"] = null;
                return View("RepairParts", await BuildRepairPartsPageViewModelAsync(model, true, cancellationToken));
            }

            return View("RepairPartForm", model);
        }

        CatalogProduct product;
        var previousStock = 0;
        if (isEdit)
        {
            var existing = await _db.CatalogProducts.FirstOrDefaultAsync(p => p.Id == model.ProductId, cancellationToken);
            if (existing is null || !RepairPartsCatalog.IsRepairPartsCategory(existing.Category))
            {
                TempData["RepairPartError"] = "Repair part not found.";
                return RedirectToAction(nameof(RepairParts));
            }

            product = existing;
            previousStock = product.StockQuantity;
            product.ModifiedAtUtc = DateTimeOffset.UtcNow;
        }
        else
        {
            product = new CatalogProduct
            {
                Id = Guid.NewGuid(),
                CreatedAtUtc = DateTimeOffset.UtcNow,
                StockQuantity = 0
            };
            _db.CatalogProducts.Add(product);
        }

        product.Name = model.Name;
        product.Sku = model.Sku;
        product.Barcode = model.Barcode;
        product.BrandId = model.BrandId is { } brandId && brandId != Guid.Empty ? brandId : null;
        product.Category = RepairPartsCatalog.CategoryName;
        product.Cost = decimal.Round(model.Cost, 2, MidpointRounding.AwayFromZero);
        product.Price = decimal.Round(model.Price, 2, MidpointRounding.AwayFromZero);

        await _db.SaveChangesAsync(cancellationToken);

        if (model.StockQuantity != previousStock)
        {
            var adj = await _ledger.RecordAdjustmentWithRetryAsync(
                product.Id,
                previousStock,
                model.StockQuantity,
                isEdit ? "Repair part stock adjustment" : "Opening stock on repair part create",
                cancellationToken);
            if (!adj.Success)
            {
                TempData["RepairPartError"] =
                    $"“{product.Name}” was saved, but stock could not be posted: {adj.Error}";
                return RedirectToAction(nameof(RepairPart), new { id = product.Id });
            }
        }

        TempData["RepairPartMessage"] = isEdit
            ? $"“{product.Name}” was updated."
            : $"“{product.Name}” was added to Repair Parts.";

        if (isEdit)
            return RedirectToAction(nameof(RepairPart), new { id = product.Id });

        return RedirectToAction(nameof(RepairPart), new { id = product.Id, printBarcode = "1" });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteRepairPart(Guid id, CancellationToken cancellationToken)
    {
        var product = await LoadRepairPartProductAsync(id, cancellationToken);
        if (product is null)
        {
            TempData["RepairPartError"] = "Repair part not found.";
            return RedirectToAction(nameof(RepairParts));
        }

        var openPoLines = await _db.PurchaseOrderLines
            .CountAsync(
                l => l.CatalogProductId == id
                     && (l.PurchaseOrder.Status == PurchaseOrderStatus.Draft
                         || l.PurchaseOrder.Status == PurchaseOrderStatus.Open),
                cancellationToken);
        if (openPoLines > 0)
        {
            TempData["RepairPartError"] =
                $"Cannot delete “{product.Name}” — it appears on {openPoLines} draft/open purchase order line(s).";
            return RedirectToAction(nameof(RepairPart), new { id });
        }

        if (product.StockQuantity != 0)
        {
            var writeOff = await _ledger.RecordWithRetryAsync(new InventoryMovementCommand
            {
                Type = InventoryMovementType.Damage,
                CatalogProductId = product.Id,
                Quantity = Math.Abs(product.StockQuantity),
                Notes = "Write-off before repair part delete"
            }, cancellationToken);

            if (!writeOff.Success)
            {
                TempData["RepairPartError"] =
                    $"Cannot delete “{product.Name}” — stock write-off failed: {writeOff.Error}";
                return RedirectToAction(nameof(RepairPart), new { id });
            }

            product = await _db.CatalogProducts.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
            if (product is null)
            {
                TempData["RepairPartMessage"] = "Repair part was already removed.";
                return RedirectToAction(nameof(RepairParts));
            }
        }

        var tracked = await _db.CatalogProducts.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (tracked is null)
        {
            TempData["RepairPartMessage"] = "Repair part was already removed.";
            return RedirectToAction(nameof(RepairParts));
        }

        var movements = await _db.InventoryMovements
            .Where(m => m.CatalogProductId == id)
            .ToListAsync(cancellationToken);

        foreach (var movement in movements)
        {
            movement.ProductSku ??= tracked.Sku;
            movement.ProductName ??= tracked.Name;
            movement.CatalogProductId = null;
        }

        _db.CatalogProducts.Remove(tracked);
        await _db.SaveChangesAsync(cancellationToken);

        TempData["RepairPartMessage"] = $"“{tracked.Name}” was removed from Repair Parts.";
        return RedirectToAction(nameof(RepairParts));
    }

    public async Task<IActionResult> UsedDevices(bool add, CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Used devices";
        ViewData["Module"] = "Inventory";
        ViewData["StoreDisplayName"] = await LoadStoreDisplayNameAsync(cancellationToken);

        return View(await BuildUsedDevicesPageViewModelAsync(null, add, cancellationToken));
    }

    [HttpGet]
    public IActionResult NewUsedDevice()
    {
        return RedirectToAction(nameof(UsedDevices), new { add = true });
    }

    [HttpGet]
    public async Task<IActionResult> EditUsedDevice(Guid id, CancellationToken cancellationToken)
    {
        var device = await _usedDevices.GetByIdAsync(id, cancellationToken);
        if (device is null)
        {
            TempData["UsedDeviceError"] = "Device not found.";
            return RedirectToAction(nameof(UsedDevices));
        }

        ViewData["Title"] = "Edit used device";
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = "Update condition, history, or reprint the barcode label.";
        ViewData["StoreDisplayName"] = await LoadStoreDisplayNameAsync(cancellationToken);

        return View("UsedDeviceForm", ToUsedDeviceForm(device, IncludeUsedDeviceBrand(await LoadOrderedBrandsAsync(cancellationToken), device.Brand)));
    }

    [HttpGet]
    public async Task<IActionResult> UsedDevice(Guid id, CancellationToken cancellationToken)
    {
        var device = await _usedDevices.GetByIdAsync(id, cancellationToken);
        if (device is null)
            return NotFound();

        ViewData["Title"] = device.Name;
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = "Used device detail and barcode label.";
        ViewData["PrintBarcode"] = string.Equals(Request.Query["printBarcode"], "1", StringComparison.Ordinal);
        ViewData["StoreDisplayName"] = await LoadStoreDisplayNameAsync(cancellationToken);

        return View(ToUsedDeviceDetail(device));
    }

    [HttpGet]
    public async Task<IActionResult> NextUsedDeviceBarcode(CancellationToken cancellationToken)
    {
        var barcode = await AllocateUsedDeviceBarcodeAsync(cancellationToken);
        return Json(new { barcode });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveUsedDevice(UsedDeviceFormModel model, CancellationToken cancellationToken)
    {
        var isEdit = model.DeviceId is { } editId && editId != Guid.Empty;
        ViewData["Title"] = isEdit ? "Edit used device" : "Add used device";
        ViewData["Module"] = "Inventory";
        ViewData["ModuleSubtitle"] = isEdit
            ? "Update condition, history, or reprint the barcode label."
            : "Capture condition, history, and print a barcode label.";
        ViewData["StoreDisplayName"] = await LoadStoreDisplayNameAsync(cancellationToken);

        model.BrandOptions = await LoadOrderedBrandsAsync(cancellationToken);
        model.Barcode = (model.Barcode ?? string.Empty).Trim().ToUpperInvariant();
        model.Name = (model.Name ?? string.Empty).Trim();
        model.Brand = string.IsNullOrWhiteSpace(model.Brand) ? null : model.Brand.Trim();

        if (!string.IsNullOrWhiteSpace(model.Brand))
        {
            var catalogBrand = model.BrandOptions.FirstOrDefault(b =>
                string.Equals(b.Name, model.Brand, StringComparison.OrdinalIgnoreCase));
            if (catalogBrand is not null)
            {
                model.Brand = catalogBrand.Name;
            }
            else
            {
                var existingBrand = isEdit
                    ? (await _usedDevices.GetByIdAsync(model.DeviceId!.Value, cancellationToken))?.Brand
                    : null;
                if (!string.Equals(existingBrand, model.Brand, StringComparison.OrdinalIgnoreCase))
                {
                    ModelState.AddModelError(nameof(model.Brand), "Select a brand from the list only.");
                }
                else
                {
                    model.BrandOptions = IncludeUsedDeviceBrand(model.BrandOptions, model.Brand);
                }
            }
        }
        model.Storage = string.IsNullOrWhiteSpace(model.Storage) ? null : model.Storage.Trim();
        model.PreviousUserName = string.IsNullOrWhiteSpace(model.PreviousUserName) ? null : model.PreviousUserName.Trim();
        model.IssuesOrChanges = string.IsNullOrWhiteSpace(model.IssuesOrChanges) ? null : model.IssuesOrChanges.Trim();
        model.SerialOrImei = string.IsNullOrWhiteSpace(model.SerialOrImei) ? null : model.SerialOrImei.Trim();
        model.Color = string.IsNullOrWhiteSpace(model.Color) ? null : model.Color.Trim();

        if (model.Kind == UsedDeviceKind.Accessory)
        {
            // Accessories often omit battery/storage — clear validation noise if left blank.
            ModelState.Remove(nameof(UsedDeviceFormModel.BatteryHealthPercent));
            ModelState.Remove(nameof(UsedDeviceFormModel.Storage));
        }

        if (string.IsNullOrWhiteSpace(model.Barcode))
        {
            ModelState.AddModelError(nameof(model.Barcode), "Generate a barcode before saving.");
        }
        else if (await _usedDevices.BarcodeExistsAsync(
                     model.Barcode,
                     isEdit ? model.DeviceId : null,
                     cancellationToken))
        {
            ModelState.AddModelError(nameof(model.Barcode), "That barcode is already assigned. Generate a new one.");
        }
        else
        {
            Guid? linkedCatalogId = null;
            if (isEdit)
            {
                var existingForBarcode = await _usedDevices.GetByIdAsync(model.DeviceId!.Value, cancellationToken);
                linkedCatalogId = existingForBarcode?.CatalogProductId;
            }

            var barcodeTakenByCatalog = await _db.CatalogProducts.AnyAsync(
                p => p.Barcode != null
                     && p.Barcode.ToUpper() == model.Barcode
                     && (linkedCatalogId == null || p.Id != linkedCatalogId),
                cancellationToken);
            if (barcodeTakenByCatalog)
            {
                ModelState.AddModelError(
                    nameof(model.Barcode),
                    "That barcode is already used by a catalog product. Generate a new one.");
            }
        }

        if (!ModelState.IsValid)
        {
            if (string.IsNullOrWhiteSpace(model.Barcode))
                model.Barcode = await AllocateUsedDeviceBarcodeAsync(cancellationToken);

            if (!isEdit)
            {
                ViewData["Title"] = "Used devices";
                ViewData["Module"] = "Inventory";
                ViewData["ModuleSubtitle"] = null;
                return View("UsedDevices", await BuildUsedDevicesPageViewModelAsync(model, true, cancellationToken));
            }

            return View("UsedDeviceForm", model);
        }

        UsedDeviceRecord record;
        if (isEdit)
        {
            var existing = await _usedDevices.GetByIdAsync(model.DeviceId!.Value, cancellationToken);
            if (existing is null)
            {
                TempData["UsedDeviceError"] = "Device not found.";
                return RedirectToAction(nameof(UsedDevices));
            }

            record = existing;
            record.ModifiedAtUtc = DateTimeOffset.UtcNow;
        }
        else
        {
            record = new UsedDeviceRecord
            {
                Id = Guid.NewGuid(),
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
        }

        ApplyUsedDeviceForm(record, model);
        await _usedDeviceCatalog.SyncOneAsync(record, cancellationToken);
        await _usedDevices.UpsertAsync(record, cancellationToken);

        TempData["UsedDeviceMessage"] = isEdit
            ? $"“{record.Name}” was updated and is available in POS."
            : $"“{record.Name}” was added — searchable in POS by name or barcode.";

        if (isEdit)
            return RedirectToAction(nameof(UsedDevice), new { id = record.Id });

        return RedirectToAction(nameof(UsedDevice), new { id = record.Id, printBarcode = "1" });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteUsedDevice(Guid id, CancellationToken cancellationToken)
    {
        var device = await _usedDevices.GetByIdAsync(id, cancellationToken);
        if (device is null)
        {
            TempData["UsedDeviceError"] = "Device not found.";
            return RedirectToAction(nameof(UsedDevices));
        }

        await _usedDeviceCatalog.UnlinkAsync(device, cancellationToken);
        await _usedDevices.DeleteAsync(id, cancellationToken);
        TempData["UsedDeviceMessage"] = $"“{device.Name}” was removed from used inventory.";
        return RedirectToAction(nameof(UsedDevices));
    }

    private async Task<UsedDevicesPageViewModel> BuildUsedDevicesPageViewModelAsync(
        UsedDeviceFormModel? newDevice,
        bool openAddUsedDeviceModal,
        CancellationToken cancellationToken)
    {
        await _usedDeviceCatalog.SyncAllAsync(cancellationToken);

        var devices = await _usedDevices.GetAllAsync(cancellationToken);
        var inStock = devices.Where(d => d.Status == UsedDeviceStatus.InStock).ToList();
        var soldCount = devices.Count(d => d.Status == UsedDeviceStatus.Sold);
        var activeCount = devices.Count(d => d.Status != UsedDeviceStatus.Sold);
        var brandOptions = await LoadOrderedBrandsAsync(cancellationToken);

        newDevice ??= new UsedDeviceFormModel
        {
            Barcode = await AllocateUsedDeviceBarcodeAsync(cancellationToken)
        };
        newDevice.BrandOptions = brandOptions;
        if (string.IsNullOrWhiteSpace(newDevice.Barcode))
            newDevice.Barcode = await AllocateUsedDeviceBarcodeAsync(cancellationToken);

        return new UsedDevicesPageViewModel
        {
            Devices = devices.Select(ToUsedDeviceRow).ToList(),
            InStockCount = inStock.Count,
            SoldCount = soldCount,
            ActiveCount = activeCount,
            InStockRetailValue = inStock.Sum(d => d.Price),
            NewDevice = newDevice,
            OpenAddUsedDeviceModal = openAddUsedDeviceModal
        };
    }

    private static UsedDeviceRowViewModel ToUsedDeviceRow(UsedDeviceRecord d) => new()
    {
        Id = d.Id,
        Kind = d.Kind,
        Name = d.Name,
        Brand = d.Brand,
        Barcode = d.Barcode,
        BatteryHealthPercent = d.BatteryHealthPercent,
        Storage = d.Storage,
        Price = d.Price,
        PreviousUserName = d.PreviousUserName,
        ReceivedDate = d.ReceivedDate,
        Status = d.Status
    };

    private static UsedDeviceDetailViewModel ToUsedDeviceDetail(UsedDeviceRecord d) => new()
    {
        Id = d.Id,
        Kind = d.Kind,
        Name = d.Name,
        Brand = d.Brand,
        Barcode = d.Barcode,
        BatteryHealthPercent = d.BatteryHealthPercent,
        Storage = d.Storage,
        Price = d.Price,
        Cost = d.Cost,
        PreviousUserName = d.PreviousUserName,
        ReceivedDate = d.ReceivedDate,
        IssuesOrChanges = d.IssuesOrChanges,
        SerialOrImei = d.SerialOrImei,
        Color = d.Color,
        Status = d.Status,
        CreatedAtUtc = d.CreatedAtUtc,
        ModifiedAtUtc = d.ModifiedAtUtc
    };

    private static UsedDeviceFormModel ToUsedDeviceForm(UsedDeviceRecord d, IReadOnlyList<CatalogBrand> brandOptions) => new()
    {
        DeviceId = d.Id,
        Kind = d.Kind,
        Name = d.Name,
        Brand = d.Brand,
        Barcode = d.Barcode,
        BatteryHealthPercent = d.BatteryHealthPercent,
        Storage = d.Storage,
        Price = d.Price,
        Cost = d.Cost,
        PreviousUserName = d.PreviousUserName,
        ReceivedDate = d.ReceivedDate,
        IssuesOrChanges = d.IssuesOrChanges,
        SerialOrImei = d.SerialOrImei,
        Color = d.Color,
        Status = d.Status,
        BrandOptions = brandOptions
    };

    private static void ApplyUsedDeviceForm(UsedDeviceRecord record, UsedDeviceFormModel model)
    {
        record.Kind = model.Kind;
        record.Name = model.Name;
        record.Brand = model.Brand;
        record.Barcode = model.Barcode;
        record.BatteryHealthPercent = model.BatteryHealthPercent;
        record.Storage = model.Storage;
        record.Price = decimal.Round(model.Price, 2, MidpointRounding.AwayFromZero);
        record.Cost = model.Cost is { } cost
            ? decimal.Round(cost, 2, MidpointRounding.AwayFromZero)
            : null;
        record.PreviousUserName = model.PreviousUserName;
        record.ReceivedDate = model.ReceivedDate;
        record.IssuesOrChanges = model.IssuesOrChanges;
        record.SerialOrImei = model.SerialOrImei;
        record.Color = model.Color;
        record.Status = model.Status;
    }

    private async Task<string> LoadStoreDisplayNameAsync(CancellationToken cancellationToken)
    {
        const string fallback = "Khulasa Retail";
        try
        {
            var name = await _db.TenantSettings.AsNoTracking()
                .Select(s => s.StoreDisplayName)
                .FirstOrDefaultAsync(cancellationToken);
            return string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
        }
        catch
        {
            return fallback;
        }
    }

    private static IReadOnlyList<CatalogBrand> IncludeUsedDeviceBrand(IReadOnlyList<CatalogBrand> brands, string? brand)
    {
        if (string.IsNullOrWhiteSpace(brand))
            return brands;

        var name = brand.Trim();
        if (brands.Any(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)))
            return brands;

        return brands.Append(new CatalogBrand { Name = name }).ToList();
    }

    private async Task<string> AllocateUsedDeviceBarcodeAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var candidate = GenerateUsedDeviceBarcode();
            if (await _usedDevices.BarcodeExistsAsync(candidate, null, cancellationToken))
                continue;
            if (await _db.CatalogProducts.AsNoTracking().AnyAsync(
                    p => p.Barcode != null && p.Barcode.ToUpper() == candidate,
                    cancellationToken))
                continue;
            return candidate;
        }

        throw new InvalidOperationException("Could not allocate a unique used-device barcode.");
    }

    private static string GenerateUsedDeviceBarcode()
    {
        Span<byte> bytes = stackalloc byte[5];
        RandomNumberGenerator.Fill(bytes);
        var n = ((ulong)bytes[0] << 32)
                | ((ulong)bytes[1] << 24)
                | ((ulong)bytes[2] << 16)
                | ((ulong)bytes[3] << 8)
                | bytes[4];
        // Compact Code128-friendly value, e.g. UD4829173056
        return $"UD{(n % 10_000_000_000UL):D10}";
    }

    private async Task<RepairPartsPageViewModel> BuildRepairPartsPageViewModelAsync(
        RepairPartFormModel? newPart,
        bool openAddRepairPartModal,
        CancellationToken cancellationToken)
    {
        var parts = await LoadRepairPartProductsAsync(cancellationToken);
        var inStock = parts.Where(p => p.StockQuantity > 0).ToList();
        var outOfStockCount = parts.Count(p => p.StockQuantity <= 0);
        var brandOptions = await LoadOrderedBrandsAsync(cancellationToken);

        newPart ??= new RepairPartFormModel();
        newPart.BrandOptions = brandOptions;
        if (string.IsNullOrWhiteSpace(newPart.Barcode))
            newPart.Barcode = await AllocateRepairPartBarcodeAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(newPart.Sku) && !string.IsNullOrWhiteSpace(newPart.Barcode))
            newPart.Sku = newPart.Barcode;

        return new RepairPartsPageViewModel
        {
            Parts = parts.Select(ToRepairPartRow).ToList(),
            InStockCount = inStock.Count,
            OutOfStockCount = outOfStockCount,
            ActiveCount = inStock.Count,
            InStockRetailValue = inStock.Sum(p => p.Price * p.StockQuantity),
            NewPart = newPart,
            OpenAddRepairPartModal = openAddRepairPartModal
        };
    }

    private async Task<List<CatalogProduct>> LoadRepairPartProductsAsync(CancellationToken cancellationToken) =>
        await _db.CatalogProducts
            .AsNoTracking()
            .Include(p => p.Brand)
            .Where(p => p.Category.ToUpper() == RepairPartsCatalog.CategoryName.ToUpperInvariant())
            .OrderBy(p => p.Name)
            .ToListAsync(cancellationToken);

    private async Task<CatalogProduct?> LoadRepairPartProductAsync(Guid id, CancellationToken cancellationToken)
    {
        var product = await _db.CatalogProducts
            .AsNoTracking()
            .Include(p => p.Brand)
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (product is null || !RepairPartsCatalog.IsRepairPartsCategory(product.Category))
            return null;
        return product;
    }

    private static RepairPartRowViewModel ToRepairPartRow(CatalogProduct p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        Brand = p.Brand?.Name,
        Sku = p.Sku,
        Barcode = p.Barcode,
        Cost = p.Cost,
        Price = p.Price,
        StockQuantity = p.StockQuantity
    };

    private static RepairPartDetailViewModel ToRepairPartDetail(CatalogProduct p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        Brand = p.Brand?.Name,
        Sku = p.Sku,
        Barcode = p.Barcode ?? string.Empty,
        Cost = p.Cost,
        Price = p.Price,
        StockQuantity = p.StockQuantity
    };

    private static RepairPartFormModel ToRepairPartForm(CatalogProduct p, IReadOnlyList<CatalogBrand> brandOptions) => new()
    {
        ProductId = p.Id,
        Name = p.Name,
        BrandId = p.BrandId,
        Sku = p.Sku,
        Barcode = p.Barcode ?? string.Empty,
        Cost = p.Cost,
        Price = p.Price,
        StockQuantity = p.StockQuantity,
        BrandOptions = brandOptions
    };

    private async Task<string> AllocateRepairPartBarcodeAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var candidate = GenerateRepairPartBarcode();
            if (await _usedDevices.BarcodeExistsAsync(candidate, null, cancellationToken))
                continue;
            if (await _db.CatalogProducts.AsNoTracking().AnyAsync(
                    p => p.Barcode != null && p.Barcode.ToUpper() == candidate,
                    cancellationToken))
                continue;
            return candidate;
        }

        throw new InvalidOperationException("Could not allocate a unique repair-part barcode.");
    }

    private static string GenerateRepairPartBarcode()
    {
        Span<byte> bytes = stackalloc byte[5];
        RandomNumberGenerator.Fill(bytes);
        var n = ((ulong)bytes[0] << 32)
                | ((ulong)bytes[1] << 24)
                | ((ulong)bytes[2] << 16)
                | ((ulong)bytes[3] << 8)
                | bytes[4];
        return $"RP{(n % 10_000_000_000UL):D10}";
    }

}
