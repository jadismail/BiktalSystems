using System.ComponentModel.DataAnnotations;
using Biktal.Domain.Inventory;

namespace Biktal.WebMVC.Models;

public sealed class PurchaseOrderLineRowViewModel
{
    public Guid LineId { get; init; }

    public Guid CatalogProductId { get; init; }

    public string ProductSku { get; init; } = string.Empty;

    public string? ProductBarcode { get; init; }

    public string ProductName { get; init; } = string.Empty;

    public int QuantityOrdered { get; init; }

    public decimal UnitCost { get; init; }

    public int QuantityReceived { get; init; }

    public int Remaining => Math.Max(0, QuantityOrdered - QuantityReceived);

    public decimal LineTotal => QuantityOrdered * UnitCost;
}

public sealed class AddPurchaseOrderLineFormModel : IValidatableObject
{
    private const decimal MaxMoney = 999_999.99m;

    [Required]
    [Display(Name = "Product")]
    public Guid CatalogProductId { get; set; }

    [Range(1, 99_999_999)]
    [Display(Name = "Quantity")]
    public int QuantityOrdered { get; set; } = 1;

    [Display(Name = "Unit cost (USD)")]
    public decimal UnitCost { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (UnitCost < 0.01m || UnitCost > MaxMoney)
            yield return new ValidationResult($"Unit cost must be between 0.01 and {MaxMoney:N2}.", new[] { nameof(UnitCost) });
    }
}

public sealed class InvoiceNewProductFormModel : IValidatableObject
{
    private const decimal MaxMoney = 999_999.99m;

    [Required(ErrorMessage = "SKU is required.")]
    [StringLength(96, MinimumLength = 1)]
    [Display(Name = "SKU")]
    public string Sku { get; set; } = string.Empty;

    [Required(ErrorMessage = "Product name is required.")]
    [StringLength(256, MinimumLength = 1)]
    [Display(Name = "Product name")]
    public string Name { get; set; } = string.Empty;

    [StringLength(128)]
    [Display(Name = "Category")]
    public string Category { get; set; } = string.Empty;

    [Display(Name = "Brand")]
    public Guid? BrandId { get; set; }

    [StringLength(128)]
    [Display(Name = "Barcode")]
    public string? Barcode { get; set; }

    [Display(Name = "Cost (USD)")]
    public decimal Cost { get; set; }

    [Display(Name = "Price (USD)")]
    public decimal Price { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Price < 0m || Price > MaxMoney)
            yield return new ValidationResult($"Price must be between 0 and {MaxMoney:N2}.", new[] { nameof(Price) });

        if (Cost < 0m || Cost > MaxMoney)
            yield return new ValidationResult($"Cost must be between 0 and {MaxMoney:N2}.", new[] { nameof(Cost) });
    }
}

public sealed class PurchaseOrderDetailViewModel
{
    public Guid PurchaseOrderId { get; init; }

    public string PoNumber { get; init; } = string.Empty;

    public string SupplierName { get; init; } = string.Empty;

    /// <summary>True when <see cref="PurchaseOrder.SupplierId"/> was set from the supplier directory.</summary>
    public bool UsesDirectorySupplier { get; init; }

    public string? SupplierDirectoryCode { get; init; }

    public PurchaseOrderStatus Status { get; init; }

    public string? Notes { get; init; }

    public DateTimeOffset? ExpectedAtUtc { get; init; }

    public DateTimeOffset CreatedAtUtc { get; init; }

    public IReadOnlyList<PurchaseOrderLineRowViewModel> Lines { get; init; } = Array.Empty<PurchaseOrderLineRowViewModel>();

    public decimal OrderTotal => Lines.Sum(l => l.LineTotal);

    public IReadOnlyList<CatalogProductOption> ProductOptions { get; init; } = Array.Empty<CatalogProductOption>();

    public IReadOnlyList<CatalogCategory> CategoryOptions { get; init; } = Array.Empty<CatalogCategory>();

    public IReadOnlyList<CatalogBrand> BrandOptions { get; init; } = Array.Empty<CatalogBrand>();

    public AddPurchaseOrderLineFormModel NewLine { get; init; } = new();

    public InvoiceNewProductFormModel NewProduct { get; init; } = new();

    public bool OpenAddLineModal { get; init; }
}

public sealed class CatalogProductOption
{
    public Guid Id { get; init; }

    public string Sku { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string? Barcode { get; init; }

    public decimal Cost { get; init; }
}
