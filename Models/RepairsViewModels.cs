using System.ComponentModel.DataAnnotations;
using Biktal.Domain.Repairs;

namespace Biktal.WebMVC.Models;

public static class RepairTicketStatusLabels
{
    public static string Title(RepairTicketStatus s) => s switch
    {
        RepairTicketStatus.Intake => "Intake",
        RepairTicketStatus.Inspection => "Inspection",
        RepairTicketStatus.WaitingParts => "Waiting parts",
        RepairTicketStatus.InRepair => "In repair",
        RepairTicketStatus.ReadyForPickup => "Ready for pickup",
        RepairTicketStatus.Delivered => "Delivered",
        RepairTicketStatus.Cancelled => "Cancelled",
        _ => s.ToString()
    };
}

public sealed class RepairTicketCardViewModel
{
    public Guid Id { get; init; }

    public string TicketNumber { get; init; } = string.Empty;

    public string Barcode { get; init; } = string.Empty;

    public string CustomerName { get; init; } = string.Empty;

    public string? Phone { get; init; }

    public string DeviceSummary { get; init; } = string.Empty;

    public RepairTicketStatus Status { get; init; }
}

public sealed class RepairTicketsPageViewModel
{
    public IReadOnlyList<RepairTicketCardViewModel> Tickets { get; init; } = Array.Empty<RepairTicketCardViewModel>();

    public IReadOnlyList<DebitCustomerOptionViewModel> Customers { get; init; } =
        Array.Empty<DebitCustomerOptionViewModel>();

    public NewRepairTicketFormModel Form { get; init; } = new();

    public bool OpenNewModal { get; init; }
}

public sealed class NewRepairTicketFormModel : IValidatableObject
{
    [Required]
    [Display(Name = "Customer")]
    public Guid CrmCustomerId { get; set; }

    [StringLength(64)]
    [RegularExpression(@"^\d*$", ErrorMessage = "Phone number must contain digits only.")]
    [Display(Name = "Phone number")]
    public string? Phone { get; set; }

    [Required(ErrorMessage = "Device / model is required.")]
    [StringLength(256, MinimumLength = 1)]
    [Display(Name = "Device / model")]
    public string DeviceSummary { get; set; } = string.Empty;

    [StringLength(128)]
    [Display(Name = "IMEI / serial")]
    public string? SerialOrImei { get; set; }

    [Required(ErrorMessage = "Issue description is required.")]
    [StringLength(4000, MinimumLength = 1)]
    [Display(Name = "Issue description")]
    public string IssueDescription { get; set; } = string.Empty;

    [StringLength(2000)]
    [Display(Name = "Accessories left with device")]
    public string? AccessoriesNotes { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (CrmCustomerId == Guid.Empty)
            yield return new ValidationResult("Choose a customer.", new[] { nameof(CrmCustomerId) });
    }
}

public sealed class RepairTicketDetailViewModel
{
    public Guid Id { get; init; }

    public string TicketNumber { get; init; } = string.Empty;

    public string Barcode { get; init; } = string.Empty;

    public RepairTicketStatus Status { get; init; }

    public string CustomerName { get; init; } = string.Empty;

    public string? Phone { get; init; }

    public string? Email { get; init; }

    public string DeviceSummary { get; init; } = string.Empty;

    public string? SerialOrImei { get; init; }

    public string IssueDescription { get; init; } = string.Empty;

    public string? AccessoriesNotes { get; init; }

    public decimal? EstimatedPrice { get; init; }

    public decimal? PartsCost { get; init; }

    public decimal? PartsPrice =>
        SelectedParts.Count == 0
            ? null
            : SelectedParts.Sum(p => p.LinePrice);

    public decimal AmountPaidCash { get; init; }

    public decimal AmountPaidWhish { get; init; }

    public decimal AmountPaidDebit { get; init; }

    public Guid? PaymentCrmCustomerId { get; init; }

    public string? PaymentCrmCustomerLabel { get; init; }

    public Guid? DebitPlanId { get; init; }

    public string? DebitPlanNumber { get; init; }

    public IReadOnlyList<DebitCustomerOptionViewModel> Customers { get; init; } =
        Array.Empty<DebitCustomerOptionViewModel>();

    public IReadOnlyList<RepairPartOptionViewModel> RepairParts { get; init; } =
        Array.Empty<RepairPartOptionViewModel>();

    public IReadOnlyList<RepairTicketPartLineViewModel> SelectedParts { get; init; } =
        Array.Empty<RepairTicketPartLineViewModel>();

    public bool IsPostedToAccounts { get; init; }

    public decimal AmountPaidTotal => AmountPaidCash + AmountPaidWhish + AmountPaidDebit;

    public decimal AmountDue
    {
        get
        {
            if (EstimatedPrice is not { } quote || quote <= 0m)
                return 0m;
            var due = quote - AmountPaidTotal;
            return due > 0.009m ? due : 0m;
        }
    }

    public bool IsFullyPaid =>
        Status != RepairTicketStatus.Cancelled
        && EstimatedPrice is { } quote
        && quote > 0m
        && AmountPaidTotal + 0.009m >= quote;

    public decimal? ProfitAmount =>
        EstimatedPrice is { } quote ? quote - (PartsCost ?? 0m) : null;

    public decimal? MarginAmount =>
        EstimatedPrice is { } rev && PartsCost is { } cost ? rev - cost : null;

    public decimal? MarginPercent =>
        MarginAmount is { } m && EstimatedPrice is { } rev && rev > 0m ? m / rev * 100m : null;

    public DateTimeOffset CreatedAtUtc { get; init; }

    public bool CanDelete { get; init; }

    public bool PartsLocked => IsPostedToAccounts || Status == RepairTicketStatus.Delivered;
}

public sealed class RepairPartOptionViewModel
{
    public Guid Id { get; init; }

    public string Name { get; init; } = string.Empty;

    public string Sku { get; init; } = string.Empty;

    public string? Barcode { get; init; }

    public decimal Cost { get; init; }

    public decimal Price { get; init; }

    public int Stock { get; init; }
}

public sealed class RepairTicketPartLineViewModel
{
    public Guid Id { get; init; }

    public Guid? CatalogProductId { get; init; }

    public string Sku { get; init; } = string.Empty;

    public string ProductName { get; init; } = string.Empty;

    public int Quantity { get; init; }

    public decimal UnitCost { get; init; }

    public decimal LineCost { get; init; }

    public decimal UnitPrice { get; init; }

    public decimal LinePrice { get; init; }

    public bool StockConsumed { get; init; }
}
