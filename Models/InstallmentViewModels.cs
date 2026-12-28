using System.ComponentModel.DataAnnotations;
using Biktal.Domain.Crm;

namespace Biktal.WebMVC.Models;

public static class InstallmentPlanStatusLabels
{
    public static string Title(InstallmentPlanStatus status) => status switch
    {
        InstallmentPlanStatus.Active => "Open",
        InstallmentPlanStatus.PaidOff => "Settled",
        InstallmentPlanStatus.Defaulted => "Defaulted",
        InstallmentPlanStatus.Cancelled => "Cancelled",
        _ => status.ToString()
    };

    public static string BadgeClass(InstallmentPlanStatus status) => status switch
    {
        InstallmentPlanStatus.Active => "text-bg-primary",
        InstallmentPlanStatus.PaidOff => "text-bg-success",
        InstallmentPlanStatus.Defaulted => "text-bg-danger",
        InstallmentPlanStatus.Cancelled => "text-bg-secondary",
        _ => "text-bg-light"
    };
}

public static class InstallmentScheduleItemStatusLabels
{
    public static string Title(InstallmentScheduleItemStatus status) => status switch
    {
        InstallmentScheduleItemStatus.Pending => "Pending",
        InstallmentScheduleItemStatus.Partial => "Partial",
        InstallmentScheduleItemStatus.Paid => "Paid",
        InstallmentScheduleItemStatus.Overdue => "Overdue",
        _ => status.ToString()
    };

    public static string BadgeClass(InstallmentScheduleItemStatus status) => status switch
    {
        InstallmentScheduleItemStatus.Pending => "text-bg-light border",
        InstallmentScheduleItemStatus.Partial => "text-bg-warning",
        InstallmentScheduleItemStatus.Paid => "text-bg-success",
        InstallmentScheduleItemStatus.Overdue => "text-bg-danger",
        _ => "text-bg-light"
    };
}

public sealed class InstallmentsIndexViewModel
{
    public decimal TotalOutstanding { get; init; }

    public int ActivePlanCount { get; init; }

    public int OverdueInstallmentCount { get; init; }

    public IReadOnlyList<InstallmentPlanListRowViewModel> Plans { get; init; } =
        Array.Empty<InstallmentPlanListRowViewModel>();

    public IReadOnlyList<DebitCustomerOptionViewModel> Customers { get; init; } =
        Array.Empty<DebitCustomerOptionViewModel>();

    public CreateInstallmentPlanFormModel Form { get; init; } = new();

    public bool OpenNewModal { get; init; }
}

public sealed class InstallmentPlanListRowViewModel
{
    public Guid Id { get; init; }

    public string PlanNumber { get; init; } = string.Empty;

    public string CustomerName { get; init; } = string.Empty;

    public Guid CustomerId { get; init; }

    public string Description { get; init; } = string.Empty;

    public decimal TotalAmount { get; init; }

    public decimal BalanceDue { get; init; }

    public InstallmentPlanStatus Status { get; init; }

    public DateOnly? NextDueDate { get; init; }

    public DateTimeOffset CreatedAtUtc { get; init; }
}

public sealed class DebitCustomerOptionViewModel
{
    public Guid Id { get; init; }

    public string Name { get; init; } = string.Empty;

    public string? Phone { get; init; }

    public string? Email { get; init; }

    public string Label =>
        string.IsNullOrWhiteSpace(Phone) ? Name : $"{Name} · {Phone}";
}

public sealed class CreateInstallmentPlanFormModel : IValidatableObject
{
    private const decimal MaxMoney = 999_999.99m;

    [Required]
    [Display(Name = "Customer")]
    public Guid CrmCustomerId { get; set; }

    [Display(Name = "Debit total (USD)")]
    public decimal TotalAmount { get; set; }

    [Display(Name = "Discount (USD)")]
    public decimal Discount { get; set; }

    [StringLength(2000)]
    [Display(Name = "Notes")]
    public string? Notes { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (CrmCustomerId == Guid.Empty)
            yield return new ValidationResult("Choose a customer.", new[] { nameof(CrmCustomerId) });

        if (TotalAmount <= 0m || TotalAmount > MaxMoney)
            yield return new ValidationResult($"Debit total must be between 0.01 and {MaxMoney:N2}.", new[] { nameof(TotalAmount) });

        if (Discount < 0m || Discount > MaxMoney)
            yield return new ValidationResult($"Discount must be between 0.00 and {MaxMoney:N2}.", new[] { nameof(Discount) });

        if (Discount > TotalAmount)
            yield return new ValidationResult("Discount cannot exceed the debit total.", new[] { nameof(Discount) });
        else if (TotalAmount > 0m && TotalAmount - Discount <= 0m)
            yield return new ValidationResult("Debit total must be greater than zero after discount.", new[] { nameof(Discount) });
    }
}

public sealed class InstallmentPlanDetailViewModel
{
    public Guid Id { get; init; }

    public string PlanNumber { get; init; } = string.Empty;

    public Guid CustomerId { get; init; }

    public string CustomerName { get; init; } = string.Empty;

    public string? CustomerPhone { get; init; }

    public string Description { get; init; } = string.Empty;

    public decimal TotalAmount { get; init; }

    public decimal DownPayment { get; init; }

    public decimal FinancedAmount { get; init; }

    public decimal AmountPaid { get; init; }

    public decimal BalanceDue { get; init; }

    public InstallmentPlanStatus Status { get; init; }

    public DateOnly StartDate { get; init; }

    public DateTimeOffset OpenedAtUtc { get; init; }

    public string? Notes { get; init; }

    public string? UserNotes { get; init; }

    public decimal DiscountAmount { get; init; }

    public decimal OpenedAmount { get; init; }

    public decimal LaterChargesAmount { get; init; }

    public int LaterChargeCount { get; init; }

    public string? OpeningJournalReference { get; init; }

    public IReadOnlyList<InstallmentPaymentRowViewModel> Payments { get; init; } =
        Array.Empty<InstallmentPaymentRowViewModel>();

    public IReadOnlyList<DebitHistoryRowViewModel> History { get; init; } =
        Array.Empty<DebitHistoryRowViewModel>();

    public RecordInstallmentPaymentFormModel PaymentForm { get; init; } = new();
}

public enum DebitHistoryKind
{
    Charge,
    Discount,
    Payment
}

public sealed class DebitHistoryRowViewModel
{
    public DateTimeOffset OccurredAtUtc { get; init; }

    public DebitHistoryKind Kind { get; init; }

    public string Title { get; init; } = string.Empty;

    public string? Detail { get; init; }

    public string? SaleNumber { get; init; }

    public string? Method { get; init; }

    public decimal ChargeAmount { get; set; }

    public decimal PaymentAmount { get; init; }

    public decimal BalanceAfter { get; set; }

    public int SortOrder { get; init; }

    public decimal SignedAmount => Kind == DebitHistoryKind.Payment
        ? -PaymentAmount
        : ChargeAmount;
}

public sealed class InstallmentScheduleRowViewModel
{
    public int Sequence { get; init; }

    public DateOnly DueDate { get; init; }

    public decimal AmountDue { get; init; }

    public decimal AmountPaid { get; init; }

    public decimal Remaining { get; init; }

    public InstallmentScheduleItemStatus Status { get; init; }
}

public sealed class InstallmentPaymentRowViewModel
{
    public DateTimeOffset ReceivedAtUtc { get; init; }

    public decimal Amount { get; init; }

    public string Method { get; init; } = string.Empty;

    public string? Notes { get; init; }
}

public sealed class DebitAccountStatementViewModel
{
    public Guid CustomerId { get; init; }

    public string CustomerName { get; init; } = string.Empty;

    public string? CustomerPhone { get; init; }

    public string? CustomerEmail { get; init; }

    public string StoreName { get; init; } = string.Empty;

    public string? ReceiptFooter { get; init; }

    public DateTime PrintedAtLocal { get; init; }

    public decimal TotalCharged { get; init; }

    public decimal TotalPaid { get; init; }

    public decimal BalanceDue { get; init; }

    public int DebitCount { get; init; }

    public IReadOnlyList<DebitAccountStatementLineViewModel> Lines { get; init; } =
        Array.Empty<DebitAccountStatementLineViewModel>();
}

public sealed class DebitAccountStatementLineViewModel
{
    public DateTimeOffset OccurredAtUtc { get; init; }

    public string PlanNumber { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string? Detail { get; init; }

    public IReadOnlyList<string> Items { get; init; } = Array.Empty<string>();

    public string? Note { get; init; }

    public decimal Charge { get; init; }

    public decimal Credit { get; init; }

    public decimal BalanceAfter { get; init; }
}

public sealed class RecordInstallmentPaymentFormModel : IValidatableObject
{
    private const decimal MaxMoney = 999_999.99m;

    public Guid PlanId { get; set; }

    [Display(Name = "Amount (USD)")]
    public decimal? Amount { get; set; }

    [Required]
    [Display(Name = "Payment method")]
    public string Method { get; set; } = "Cash";

    [StringLength(512)]
    [Display(Name = "Notes")]
    public string? Notes { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Amount is null or <= 0m || Amount > MaxMoney)
            yield return new ValidationResult($"Amount must be between 0.01 and {MaxMoney:N2}.", new[] { nameof(Amount) });
    }
}
