using System.ComponentModel.DataAnnotations;
using Biktal.WebMVC.Services;

namespace Biktal.WebMVC.Models;

public sealed class SupplierNotesPageViewModel
{
    public IReadOnlyList<SupplierNoteRecord> Notes { get; init; } = Array.Empty<SupplierNoteRecord>();

    public IReadOnlyList<CatalogSupplierOption> SupplierOptions { get; init; } = Array.Empty<CatalogSupplierOption>();

    public SupplierNoteFormModel Form { get; init; } = new();
}

public sealed class SupplierNoteFormModel
{
    public Guid? SupplierId { get; set; }

    [StringLength(256)]
    [Display(Name = "Or supplier name")]
    public string? SupplierName { get; set; }

    [Required]
    [StringLength(2000)]
    [Display(Name = "What to ask for")]
    public string Body { get; set; } = string.Empty;
}
