using System.ComponentModel.DataAnnotations;
using Biktal.Domain.Inventory;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;

namespace Biktal.WebMVC.Models;

public sealed class RepairPartRowViewModel
{
    public Guid Id { get; init; }

    public string Name { get; init; } = string.Empty;

    public string? Brand { get; init; }

    public string Sku { get; init; } = string.Empty;

    public string? Barcode { get; init; }

    public decimal Cost { get; init; }

    public decimal Price { get; init; }

    public int StockQuantity { get; init; }

    public bool InStock => StockQuantity > 0;
}

public sealed class RepairPartsPageViewModel
{
    public IReadOnlyList<RepairPartRowViewModel> Parts { get; init; } = Array.Empty<RepairPartRowViewModel>();

    public int InStockCount { get; init; }

    public int OutOfStockCount { get; init; }

    public int ActiveCount { get; init; }

    public decimal InStockRetailValue { get; init; }

    public RepairPartFormModel NewPart { get; init; } = new();

    public bool OpenAddRepairPartModal { get; init; }
}

public sealed class RepairPartFormModel : IValidatableObject
{
    private const decimal MaxMoney = 999_999.99m;

    public Guid? ProductId { get; set; }

    [Required(ErrorMessage = "Part name is required.")]
    [StringLength(256, MinimumLength = 1)]
    [Display(Name = "Name")]
    public string Name { get; set; } = string.Empty;

    [Display(Name = "Brand")]
    public Guid? BrandId { get; set; }

    [Required(ErrorMessage = "SKU is required.")]
    [StringLength(96, MinimumLength = 1)]
    [Display(Name = "SKU")]
    public string Sku { get; set; } = string.Empty;

    [Required(ErrorMessage = "Generate a barcode before saving.")]
    [StringLength(128, MinimumLength = 4)]
    [Display(Name = "Barcode")]
    public string Barcode { get; set; } = string.Empty;

    [Range(0, (double)MaxMoney)]
    [Display(Name = "Cost / buy price")]
    [DataType(DataType.Currency)]
    public decimal Cost { get; set; }

    [Required]
    [Range(0, (double)MaxMoney)]
    [Display(Name = "Selling price")]
    [DataType(DataType.Currency)]
    public decimal Price { get; set; }

    [Range(0, 99_999_999, ErrorMessage = "Stock must be between 0 and 99,999,999.")]
    [Display(Name = "Stock on hand")]
    public int StockQuantity { get; set; }

    [ValidateNever]
    public IReadOnlyList<CatalogBrand> BrandOptions { get; set; } = Array.Empty<CatalogBrand>();

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Price < 0m || Price > MaxMoney)
            yield return new ValidationResult($"Price must be between 0 and {MaxMoney:N2}.", [nameof(Price)]);

        if (Cost < 0m || Cost > MaxMoney)
            yield return new ValidationResult($"Cost must be between 0 and {MaxMoney:N2}.", [nameof(Cost)]);
    }
}

public sealed class RepairPartDetailViewModel
{
    public Guid Id { get; init; }

    public string Name { get; init; } = string.Empty;

    public string? Brand { get; init; }

    public string Sku { get; init; } = string.Empty;

    public string Barcode { get; init; } = string.Empty;

    public decimal Cost { get; init; }

    public decimal Price { get; init; }

    public int StockQuantity { get; init; }
}
