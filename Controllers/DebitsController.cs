using System.Globalization;
using Biktal.Domain.Crm;
using Biktal.Infrastructure.Finance;
using Biktal.Infrastructure.Persistence;
using Biktal.WebMVC.Models;
using Biktal.WebMVC.Security;
using Biktal.WebMVC.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Biktal.WebMVC.Controllers;

[Authorize(Roles = AppRoleGroups.Sales)]
public sealed class DebitsController : Controller
{
    private readonly ApplicationDbContext _db;
    private readonly InstallmentPlanService _installments;
    private readonly CashboxSessionService _cashbox;
    private readonly DebitAccountStatementService _statements;

    public DebitsController(
        ApplicationDbContext db,
        InstallmentPlanService installments,
        CashboxSessionService cashbox,
        DebitAccountStatementService statements)
    {
        _db = db;
        _installments = installments;
        _cashbox = cashbox;
        _statements = statements;
    }

    [HttpGet]
    public async Task<IActionResult> Index(bool add, Guid? customerId, CancellationToken cancellationToken)
    {
        var form = new CreateInstallmentPlanFormModel();
        if (customerId is { } cid && cid != Guid.Empty)
            form.CrmCustomerId = cid;

        var openModal = add || form.CrmCustomerId != Guid.Empty;
        return View(await BuildIndexPageAsync(form, openModal, cancellationToken));
    }

    [HttpGet]
    public IActionResult New(Guid? customerId)
    {
        return RedirectToAction(nameof(Index), new { add = true, customerId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(
        [Bind(Prefix = nameof(InstallmentsIndexViewModel.Form))] CreateInstallmentPlanFormModel model,
        CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Debits";
        ViewData["Module"] = "CRM";
        ViewData["ModuleSubtitle"] = "Customer balances owed and payments received.";

        var page = await BuildIndexPageAsync(model, openNewModal: true, cancellationToken);

        var debitTotal = InstallmentPlanService.RoundMoney(model.TotalAmount);
        var discount = InstallmentPlanService.RoundMoney(model.Discount);
        var total = InstallmentPlanService.RoundMoney(debitTotal - discount);

        if (!ModelState.IsValid)
            return View("Index", page);

        var description = BuildDebitDescription(model.Notes);
        var notes = BuildDebitNotes(model.Notes, discount);

        var result = await _installments.CreatePlanAsync(new CreateInstallmentPlanCommand
        {
            CrmCustomerId = model.CrmCustomerId,
            Description = description,
            TotalAmount = total,
            DownPayment = 0m,
            InstallmentCount = 1,
            FirstDueDate = DateOnly.FromDateTime(DateTime.UtcNow),
            DownPaymentMethod = "Cash",
            Notes = notes
        }, cancellationToken);

        if (!result.Success)
        {
            ModelState.AddModelError(string.Empty, result.Error ?? "Could not create debit.");
            return View("Index", await BuildIndexPageAsync(model, openNewModal: true, cancellationToken));
        }

        TempData["CrmMessage"] = $"Debit {result.PlanNumber} was created.";
        return RedirectToAction(nameof(Detail), new { id = result.PlanId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateCustomer(
        [FromForm] CreateCrmCustomerFormModel model,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(model.FullName))
            return Json(new { ok = false, error = "Full name is required." });

        if (!string.IsNullOrWhiteSpace(model.Email) &&
            !new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(model.Email.Trim()))
            return Json(new { ok = false, error = "Enter a valid email address." });

        var customer = new CrmCustomer
        {
            FullName = model.FullName.Trim(),
            Phone = string.IsNullOrWhiteSpace(model.Phone) ? null : model.Phone.Trim(),
            Email = string.IsNullOrWhiteSpace(model.Email) ? null : model.Email.Trim(),
            Company = null,
            Notes = null,
            LoyaltyPoints = 0,
            MarketingOptIn = false,
            IsActive = true,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        _db.CrmCustomers.Add(customer);
        await _db.SaveChangesAsync(cancellationToken);

        var option = new DebitCustomerOptionViewModel
        {
            Id = customer.Id,
            Name = customer.FullName,
            Phone = customer.Phone,
            Email = customer.Email
        };
        return Json(new
        {
            ok = true,
            customer = new
            {
                id = option.Id,
                name = option.Name,
                phone = option.Phone,
                email = option.Email,
                label = option.Label
            }
        });
    }

    [HttpGet]
    public async Task<IActionResult> Detail(Guid id, CancellationToken cancellationToken)
    {
        var plan = await _db.CustomerInstallmentPlans.AsNoTracking()
            .AsSplitQuery()
            .Include(p => p.CrmCustomer)
            .Include(p => p.Schedule)
            .Include(p => p.Payments)
            .Include(p => p.OpeningJournalEntry)
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

        if (plan is null)
            return NotFound();

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        InstallmentPlanService.RefreshScheduleStatuses(plan, today);

        var parsedNotes = DebitStatement.ParseNotes(plan.Notes, plan.Description);
        var saleNumbers = parsedNotes.PosSaleNumbers.ToList();
        var posSales = await _db.PosSales.AsNoTracking()
            .Include(s => s.Payments)
            .Where(s =>
                saleNumbers.Contains(s.SaleNumber)
                || (plan.PosSaleId != null && s.Id == plan.PosSaleId))
            .ToListAsync(cancellationToken);

        var statement = DebitStatement.Build(
            plan.CreatedAtUtc,
            plan.Description,
            plan.Notes,
            plan.TotalAmount,
            plan.PosSaleId,
            plan.Schedule
                .Select(s => new DebitScheduleRef(s.Sequence, s.DueDate, s.AmountDue))
                .ToList(),
            plan.Payments
                .Select(p => new DebitPaymentRef(p.ReceivedAtUtc, p.Amount, p.Method, p.Notes))
                .ToList(),
            posSales
                .Select(s => new DebitPosSaleRef(
                    s.Id,
                    s.SaleNumber,
                    s.CompletedAtUtc,
                    s.Payments
                        .Where(p => string.Equals(p.Method, "Debit", StringComparison.OrdinalIgnoreCase))
                        .Sum(p => p.Amount)))
                .ToList());

        ViewData["Title"] = plan.PlanNumber;
        ViewData["Module"] = "CRM";
        ViewData["ModuleSubtitle"] = plan.CrmCustomer.FullName;

        return View(new InstallmentPlanDetailViewModel
        {
            Id = plan.Id,
            PlanNumber = plan.PlanNumber,
            CustomerId = plan.CrmCustomerId,
            CustomerName = plan.CrmCustomer.FullName,
            CustomerPhone = plan.CrmCustomer.Phone,
            Description = plan.Description,
            TotalAmount = plan.TotalAmount,
            DownPayment = plan.DownPayment,
            FinancedAmount = plan.FinancedAmount,
            AmountPaid = plan.AmountPaid,
            BalanceDue = InstallmentPlanService.RoundMoney(plan.TotalAmount - plan.AmountPaid),
            Status = plan.Status,
            StartDate = plan.StartDate,
            OpenedAtUtc = plan.CreatedAtUtc,
            Notes = plan.Notes,
            UserNotes = statement.UserNotes,
            DiscountAmount = statement.DiscountAmount,
            OpenedAmount = statement.OpenedAmount,
            LaterChargesAmount = statement.LaterChargesAmount,
            LaterChargeCount = statement.LaterChargeCount,
            OpeningJournalReference = plan.OpeningJournalEntry?.Reference,
            Payments = plan.Payments
                .OrderByDescending(p => p.ReceivedAtUtc)
                .Select(p => new InstallmentPaymentRowViewModel
                {
                    ReceivedAtUtc = p.ReceivedAtUtc,
                    Amount = p.Amount,
                    Method = p.Method,
                    Notes = p.Notes
                })
                .ToList(),
            History = statement.History,
            PaymentForm = new RecordInstallmentPaymentFormModel { PlanId = plan.Id }
        });
    }

    [HttpGet]
    public async Task<IActionResult> Account(Guid id, CancellationToken cancellationToken)
    {
        var statement = await _statements.BuildAsync(id, cancellationToken);
        if (statement is null)
            return NotFound();

        return View(statement);
    }

    [HttpGet]
    public async Task<IActionResult> Print(Guid id, CancellationToken cancellationToken)
    {
        var customerId = await _db.CustomerInstallmentPlans.AsNoTracking()
            .Where(p => p.Id == id)
            .Select(p => (Guid?)p.CrmCustomerId)
            .FirstOrDefaultAsync(cancellationToken);

        if (customerId is null)
            return NotFound();

        return RedirectToAction(nameof(Account), new { id = customerId.Value });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RecordPayment(
        [Bind(Prefix = nameof(InstallmentPlanDetailViewModel.PaymentForm))] RecordInstallmentPaymentFormModel model,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            TempData["CrmError"] = "Enter a valid payment amount.";
            return RedirectToAction(nameof(Detail), new { id = model.PlanId });
        }

        if (AffectsDrawer(model.Method) && await _cashbox.GetOpenSessionAsync(cancellationToken) is null)
        {
            TempData["CrmError"] = "Open today’s Accounts session before recording a cash or Whish debit payment.";
            return RedirectToAction(nameof(Detail), new { id = model.PlanId });
        }

        var result = await _installments.RecordPaymentAsync(new RecordInstallmentPaymentCommand
        {
            PlanId = model.PlanId,
            Amount = model.Amount!.Value,
            Method = model.Method,
            Notes = model.Notes
        }, cancellationToken);

        if (!result.Success)
        {
            TempData["CrmError"] = result.Error;
            return RedirectToAction(nameof(Detail), new { id = model.PlanId });
        }

        TempData["CrmMessage"] = $"Payment of {model.Amount.Value:C} recorded on debit {result.PlanNumber}.";
        return RedirectToAction(nameof(Detail), new { id = model.PlanId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var plan = await _db.CustomerInstallmentPlans
            .Include(p => p.Schedule)
            .Include(p => p.Payments)
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

        if (plan is null)
            return RedirectToAction(nameof(Index));

        var number = plan.PlanNumber;
        try
        {
            _db.CustomerInstallmentPlans.Remove(plan);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            TempData["CrmError"] = $"Debit {number} could not be deleted.";
            return RedirectToAction(nameof(Index));
        }

        TempData["CrmMessage"] = $"Debit {number} was deleted.";
        return RedirectToAction(nameof(Index));
    }

    private async Task<InstallmentsIndexViewModel> BuildIndexPageAsync(
        CreateInstallmentPlanFormModel form,
        bool openNewModal,
        CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Debits";
        ViewData["Module"] = "CRM";
        ViewData["ModuleSubtitle"] = "Customer balances owed and payments received.";

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var plans = await _db.CustomerInstallmentPlans.AsNoTracking()
            .Include(p => p.CrmCustomer)
            .Include(p => p.Schedule)
            .OrderByDescending(p => p.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        foreach (var plan in plans)
            InstallmentPlanService.RefreshScheduleStatuses(plan, today);

        var rows = plans.Select(p =>
        {
            var nextDue = p.Schedule
                .Where(s => s.Status is not InstallmentScheduleItemStatus.Paid)
                .OrderBy(s => s.DueDate)
                .Select(s => (DateOnly?)s.DueDate)
                .FirstOrDefault();

            return new InstallmentPlanListRowViewModel
            {
                Id = p.Id,
                PlanNumber = p.PlanNumber,
                CustomerName = p.CrmCustomer.FullName,
                CustomerId = p.CrmCustomerId,
                Description = p.Description,
                TotalAmount = p.TotalAmount,
                BalanceDue = InstallmentPlanService.RoundMoney(p.TotalAmount - p.AmountPaid),
                Status = p.Status,
                NextDueDate = nextDue,
                CreatedAtUtc = p.CreatedAtUtc
            };
        }).ToList();

        var active = rows.Where(r => r.Status == InstallmentPlanStatus.Active).ToList();
        var customers = await LoadDebitCustomersAsync(cancellationToken);

        return new InstallmentsIndexViewModel
        {
            TotalOutstanding = active.Sum(r => r.BalanceDue),
            ActivePlanCount = active.Count,
            OverdueInstallmentCount = plans
                .SelectMany(p => p.Schedule)
                .Count(s => s.Status == InstallmentScheduleItemStatus.Overdue),
            Plans = rows,
            Customers = customers,
            Form = form,
            OpenNewModal = openNewModal
        };
    }

    private async Task<IReadOnlyList<DebitCustomerOptionViewModel>> LoadDebitCustomersAsync(
        CancellationToken cancellationToken)
    {
        return await _db.CrmCustomers.AsNoTracking()
            .Where(c => c.IsActive)
            .OrderBy(c => c.FullName)
            .Select(c => new DebitCustomerOptionViewModel
            {
                Id = c.Id,
                Name = c.FullName,
                Phone = c.Phone,
                Email = c.Email
            })
            .ToListAsync(cancellationToken);
    }

    private static string BuildDebitDescription(string? notes)
    {
        var text = string.IsNullOrWhiteSpace(notes) ? "Customer debit" : notes.Trim();
        if (text.Length <= 512)
            return text;
        return text[..509] + "...";
    }

    private static bool AffectsDrawer(string? method) =>
        string.Equals(method, "Cash", StringComparison.OrdinalIgnoreCase)
        || string.Equals(method, "Whish", StringComparison.OrdinalIgnoreCase);

    private static string? BuildDebitNotes(string? notes, decimal discount)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(notes))
            parts.Add(notes.Trim());
        if (discount > 0m)
            parts.Add($"Discount: {discount.ToString("C", CultureInfo.GetCultureInfo("en-US"))}");

        if (parts.Count == 0)
            return null;

        var text = string.Join(" · ", parts);
        return text.Length <= 2000 ? text : text[..2000];
    }
}
