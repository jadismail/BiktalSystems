using System.Globalization;
using System.Security.Cryptography;
using Biktal.Domain.Crm;
using Biktal.Domain.Finance;
using Biktal.Domain.Repairs;
using Biktal.Infrastructure.Finance;
using Biktal.Infrastructure.Persistence;
using Biktal.WebMVC.Models;
using Biktal.WebMVC.Security;
using Biktal.WebMVC.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Biktal.WebMVC.Controllers;

[Authorize(Roles = AppRoleGroups.Floor)]
public sealed class RepairsController : Controller
{
    private const decimal MaxRepairEstimate = 999_999.99m;

    private readonly ApplicationDbContext _db;
    private readonly RepairDeliveryOrchestrator _repairDelivery;
    private readonly RepairDebitAccountService _repairDebits;
    private readonly RepairTicketPaymentExtrasStore _paymentExtras;
    private readonly RepairTicketPartsService _repairParts;
    private readonly CancelledRepairCleanupService _cancelledCleanup;
    private readonly CashboxSessionService _cashbox;

    public RepairsController(
        ApplicationDbContext db,
        RepairDeliveryOrchestrator repairDelivery,
        RepairDebitAccountService repairDebits,
        RepairTicketPaymentExtrasStore paymentExtras,
        RepairTicketPartsService repairParts,
        CancelledRepairCleanupService cancelledCleanup,
        CashboxSessionService cashbox)
    {
        _db = db;
        _repairDelivery = repairDelivery;
        _repairDebits = repairDebits;
        _paymentExtras = paymentExtras;
        _repairParts = repairParts;
        _cancelledCleanup = cancelledCleanup;
        _cashbox = cashbox;
    }

    [HttpGet]
    public IActionResult Index() => RedirectToAction(nameof(Tickets));

    [HttpGet]
    public async Task<IActionResult> Tickets(bool add, Guid? customerId, CancellationToken cancellationToken)
    {
        await _cancelledCleanup.PurgeExpiredAsync(cancellationToken);

        var form = new NewRepairTicketFormModel();
        if (customerId is { } cid && cid != Guid.Empty)
            form.CrmCustomerId = cid;

        var openModal = add || form.CrmCustomerId != Guid.Empty;
        return View(await BuildRepairTicketsPageAsync(form, openModal, cancellationToken));
    }

    [HttpGet]
    public IActionResult New(Guid? customerId)
    {
        return RedirectToAction(nameof(Tickets), new { add = true, customerId });
    }

    [HttpGet]
    public async Task<IActionResult> NextBarcode(CancellationToken cancellationToken)
    {
        var barcode = await AllocateRepairBarcodeAsync(cancellationToken);
        return Json(new { barcode });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateTicket(
        [Bind(Prefix = nameof(RepairTicketsPageViewModel.Form))] NewRepairTicketFormModel model,
        CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Tickets";
        ViewData["Module"] = "Repairs";

        if (!ModelState.IsValid)
            return View("Tickets", await BuildRepairTicketsPageAsync(model, openNewModal: true, cancellationToken));

        var customer = await _db.CrmCustomers.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == model.CrmCustomerId && c.IsActive, cancellationToken);
        if (customer is null)
        {
            ModelState.AddModelError(
                $"{nameof(RepairTicketsPageViewModel.Form)}.{nameof(NewRepairTicketFormModel.CrmCustomerId)}",
                "Choose a customer.");
            return View("Tickets", await BuildRepairTicketsPageAsync(model, openNewModal: true, cancellationToken));
        }

        var phoneRaw = string.IsNullOrWhiteSpace(model.Phone) ? customer.Phone : model.Phone.Trim();
        var phone = string.IsNullOrWhiteSpace(phoneRaw)
            ? null
            : new string(phoneRaw.Where(char.IsDigit).ToArray());
        if (!string.IsNullOrWhiteSpace(model.Phone) && model.Phone.Any(c => !char.IsDigit(c)))
        {
            ModelState.AddModelError(
                $"{nameof(RepairTicketsPageViewModel.Form)}.{nameof(NewRepairTicketFormModel.Phone)}",
                "Phone number must contain digits only.");
            return View("Tickets", await BuildRepairTicketsPageAsync(model, openNewModal: true, cancellationToken));
        }

        var barcode = await AllocateRepairBarcodeAsync(cancellationToken);
        var ticketNumber = await AllocateRepairTicketNumberAsync(cancellationToken);

        var ticket = new RepairTicket
        {
            TicketNumber = ticketNumber,
            Barcode = barcode,
            CustomerName = customer.FullName,
            Phone = string.IsNullOrWhiteSpace(phone) ? null : phone,
            Email = string.IsNullOrWhiteSpace(customer.Email) ? null : customer.Email,
            DeviceSummary = model.DeviceSummary.Trim(),
            SerialOrImei = string.IsNullOrWhiteSpace(model.SerialOrImei) ? null : model.SerialOrImei.Trim(),
            IssueDescription = model.IssueDescription.Trim(),
            AccessoriesNotes = string.IsNullOrWhiteSpace(model.AccessoriesNotes) ? null : model.AccessoriesNotes.Trim(),
            EstimatedPrice = null,
            PartsCost = null,
            Status = RepairTicketStatus.Intake,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        _db.RepairTickets.Add(ticket);
        await _db.SaveChangesAsync(cancellationToken);

        TempData["RepairMessage"] = $"Repair ticket {ticket.TicketNumber} created. Print the barcode label and place it on the device.";
        return RedirectToAction(nameof(Ticket), new { id = ticket.Id, printBarcode = 1 });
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

        var phoneInput = model.Phone?.Trim() ?? string.Empty;
        var phone = string.IsNullOrEmpty(phoneInput) ? null : new string(phoneInput.Where(char.IsDigit).ToArray());
        if (phoneInput.Length > 0 && (string.IsNullOrEmpty(phone) || phone.Length != phoneInput.Length))
            return Json(new { ok = false, error = "Phone number must contain digits only." });

        var customer = new CrmCustomer
        {
            FullName = model.FullName.Trim(),
            Phone = string.IsNullOrEmpty(phone) ? null : phone,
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
    public async Task<IActionResult> Ticket(Guid id, CancellationToken cancellationToken)
    {
        await _cancelledCleanup.PurgeExpiredAsync(cancellationToken);

        var ticket = await _db.RepairTickets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

        if (ticket is null)
            return NotFound();

        var extras = await _paymentExtras.LoadAsync(id, cancellationToken);
        var customers = await LoadPaymentCustomersAsync(cancellationToken);
        string? paymentCustomerLabel = null;
        if (extras.PaymentCrmCustomerId is Guid cid)
        {
            paymentCustomerLabel = customers.FirstOrDefault(c => c.Id == cid)?.Label;
            if (paymentCustomerLabel is null)
            {
                var crm = await _db.CrmCustomers.AsNoTracking()
                    .Where(c => c.Id == cid)
                    .Select(c => new { c.FullName, c.Phone })
                    .FirstOrDefaultAsync(cancellationToken);
                if (crm is not null)
                    paymentCustomerLabel = string.IsNullOrWhiteSpace(crm.Phone)
                        ? crm.FullName
                        : $"{crm.FullName} · {crm.Phone}";
            }
        }

        string? debitPlanNumber = null;
        if (extras.DebitPlanId is Guid debitPlanId)
        {
            debitPlanNumber = await _db.CustomerInstallmentPlans.AsNoTracking()
                .Where(p => p.Id == debitPlanId)
                .Select(p => p.PlanNumber)
                .FirstOrDefaultAsync(cancellationToken);
        }

        var vm = new RepairTicketDetailViewModel
        {
            Id = ticket.Id,
            TicketNumber = ticket.TicketNumber,
            Barcode = ticket.Barcode,
            Status = ticket.Status,
            CustomerName = ticket.CustomerName,
            Phone = ticket.Phone,
            Email = ticket.Email,
            DeviceSummary = ticket.DeviceSummary,
            SerialOrImei = ticket.SerialOrImei,
            IssueDescription = ticket.IssueDescription,
            AccessoriesNotes = ticket.AccessoriesNotes,
            EstimatedPrice = ticket.EstimatedPrice,
            PartsCost = ticket.PartsCost,
            AmountPaidCash = ticket.AmountPaidCash,
            AmountPaidWhish = ticket.AmountPaidWhish,
            AmountPaidDebit = extras.AmountPaidDebit,
            PaymentCrmCustomerId = extras.PaymentCrmCustomerId,
            PaymentCrmCustomerLabel = paymentCustomerLabel,
            DebitPlanId = debitPlanNumber is null ? null : extras.DebitPlanId,
            DebitPlanNumber = debitPlanNumber,
            Customers = customers,
            RepairParts = await _repairParts.LoadCatalogAsync(cancellationToken),
            SelectedParts = await _repairParts.LoadLinesAsync(ticket.Id, cancellationToken),
            IsPostedToAccounts = ticket.JournalEntryId is not null,
            CreatedAtUtc = ticket.CreatedAtUtc,
            CanDelete = ticket.Status == RepairTicketStatus.Intake || ticket.Status == RepairTicketStatus.Cancelled
        };

        ViewData["PrintBarcode"] = string.Equals(Request.Query["printBarcode"], "1", StringComparison.Ordinal);
        return View(vm);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateTicketStatus(Guid id, RepairTicketStatus status, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(typeof(RepairTicketStatus), status))
        {
            TempData["RepairError"] = "Invalid status.";
            return RedirectToAction(nameof(Ticket), new { id });
        }

        if (status == RepairTicketStatus.Delivered)
        {
            TempData["RepairError"] = "Use Delivered with Cash, Whish, and Debit amounts from Payment.";
            return RedirectToAction(nameof(Ticket), new { id });
        }

        var ticket = await _db.RepairTickets.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (ticket is null)
            return NotFound();

        if (ticket.JournalEntryId is not null && ticket.Status == RepairTicketStatus.Delivered)
        {
            TempData["RepairError"] = "This repair was already posted to Accounts and cannot change status.";
            return RedirectToAction(nameof(Ticket), new { id });
        }

        if (ticket.Status == status)
            return RedirectToAction(nameof(Ticket), new { id });

        if (status == RepairTicketStatus.Cancelled)
        {
            var restored = await _repairParts.RestoreConsumedStockAsync(
                id,
                $"Repair {ticket.TicketNumber} cancelled",
                cancellationToken);
            if (!restored.Success)
            {
                TempData["RepairError"] = restored.Message;
                return RedirectToAction(nameof(Ticket), new { id });
            }
        }
        else if (ticket.Status == RepairTicketStatus.Cancelled)
        {
            var consumed = await _repairParts.ConsumeListedStockAsync(
                id,
                $"Repair {ticket.TicketNumber} reopened",
                cancellationToken);
            if (!consumed.Success)
            {
                TempData["RepairError"] = consumed.Message;
                return RedirectToAction(nameof(Ticket), new { id });
            }
        }

        var reopeningCancelled = ticket.Status == RepairTicketStatus.Cancelled;
        ticket.Status = status;
        ticket.ModifiedAtUtc = DateTimeOffset.UtcNow;

        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
        if (status == RepairTicketStatus.Cancelled || reopeningCancelled)
        {
            var extras = await _paymentExtras.LoadAsync(id, cancellationToken);
            var debit = status == RepairTicketStatus.Cancelled ? 0m : extras.AmountPaidDebit;
            var debitSync = await _repairDebits.SyncAsync(
                ticket,
                debit,
                debit > 0m ? extras.PaymentCrmCustomerId : null,
                cancellationToken);
            if (!debitSync.Success)
            {
                await tx.RollbackAsync(cancellationToken);
                TempData["RepairError"] = debitSync.Error;
                return RedirectToAction(nameof(Ticket), new { id });
            }

            await _db.SaveChangesAsync(cancellationToken);
            await _paymentExtras.SaveDebitLinkAsync(
                id,
                debitSync.PlanId,
                debitSync.ScheduleItemId,
                debitSync.JournalEntryId,
                debitSync.JournalStandalone,
                cancellationToken);
        }
        else
        {
            await _db.SaveChangesAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        TempData["RepairMessage"] = $"Status updated to {RepairTicketStatusLabels.Title(status)}.";
        return RedirectToAction(nameof(Ticket), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeliverTicket(
        Guid id,
        string? amountPaidCash,
        string? amountPaidWhish,
        string? amountPaidDebit,
        Guid? paymentCrmCustomerId,
        CancellationToken cancellationToken)
    {
        if (!TryParseOptionalMoney(amountPaidCash, out var cash, out var cashError))
        {
            TempData["RepairError"] = cashError!;
            return RedirectToAction(nameof(Ticket), new { id });
        }

        if (!TryParseOptionalMoney(amountPaidWhish, out var whish, out var whishError))
        {
            TempData["RepairError"] = whishError!;
            return RedirectToAction(nameof(Ticket), new { id });
        }

        if (!TryParseOptionalMoney(amountPaidDebit, out var debit, out var debitError))
        {
            TempData["RepairError"] = debitError!;
            return RedirectToAction(nameof(Ticket), new { id });
        }

        var result = await _repairDelivery.DeliverAsync(
            id,
            cash ?? 0m,
            whish ?? 0m,
            debit ?? 0m,
            paymentCrmCustomerId,
            cancellationToken);

        if (!result.Success)
        {
            TempData["RepairError"] = result.Error;
            return RedirectToAction(nameof(Ticket), new { id });
        }

        var money = CultureInfo.GetCultureInfo("en-US");
        var sessionNote = result.LinkedToCashboxSession
            ? "Posted to the open Accounts session."
            : "Posted to the ledger (no open Accounts session).";
        var debitNote = result.AmountPaidDebit > 0m && !string.IsNullOrWhiteSpace(result.DebitPlanNumber)
            ? $" Debit {result.AmountPaidDebit.ToString("C", money)} opened as {result.DebitPlanNumber}."
            : result.AmountPaidDebit > 0m
                ? $" Debit {result.AmountPaidDebit.ToString("C", money)}."
                : "";
        TempData["RepairMessage"] =
            $"Delivered — Cash {result.AmountPaidCash.ToString("C", money)}, Whish {result.AmountPaidWhish.ToString("C", money)}.{debitNote} {sessionNote}";

        return RedirectToAction(nameof(Ticket), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateTicketEstimate(
        Guid id,
        string? estimatedPrice,
        string? amountPaidCash,
        string? amountPaidWhish,
        string? amountPaidDebit,
        Guid? paymentCrmCustomerId,
        CancellationToken cancellationToken)
    {
        if (!TryParseOptionalMoney(estimatedPrice, out var price, out var priceError))
        {
            TempData["RepairError"] = priceError!;
            return RedirectToAction(nameof(Ticket), new { id });
        }

        if (!TryParseOptionalMoney(amountPaidCash, out var cash, out var cashError))
        {
            TempData["RepairError"] = cashError!;
            return RedirectToAction(nameof(Ticket), new { id });
        }

        if (!TryParseOptionalMoney(amountPaidWhish, out var whish, out var whishError))
        {
            TempData["RepairError"] = whishError!;
            return RedirectToAction(nameof(Ticket), new { id });
        }

        if (!TryParseOptionalMoney(amountPaidDebit, out var debit, out var debitError))
        {
            TempData["RepairError"] = debitError!;
            return RedirectToAction(nameof(Ticket), new { id });
        }

        var ticketForCost = await _db.RepairTickets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (ticketForCost is null)
            return NotFound();

        if (price is decimal p && ticketForCost.PartsCost is decimal c && c > p)
        {
            TempData["RepairError"] = "Parts cost cannot exceed the customer quote.";
            return RedirectToAction(nameof(Ticket), new { id });
        }

        var paidCash = cash ?? 0m;
        var paidWhish = whish ?? 0m;
        var paidDebit = debit ?? 0m;
        if (price is decimal quote && quote > 0m && paidCash + paidWhish + paidDebit > quote + 0.01m)
        {
            TempData["RepairError"] = "Cash + Whish + Debit cannot exceed the customer quote.";
            return RedirectToAction(nameof(Ticket), new { id });
        }

        if (paidDebit > 0m && (paymentCrmCustomerId is null || paymentCrmCustomerId == Guid.Empty))
        {
            TempData["RepairError"] = "Choose a registered customer when putting any amount on debit.";
            return RedirectToAction(nameof(Ticket), new { id });
        }

        if (paidDebit > 0m && paymentCrmCustomerId is Guid customerId)
        {
            var customerExists = await _db.CrmCustomers.AsNoTracking()
                .AnyAsync(c => c.Id == customerId && c.IsActive, cancellationToken);
            if (!customerExists)
            {
                TempData["RepairError"] = "Customer not found or inactive.";
                return RedirectToAction(nameof(Ticket), new { id });
            }
        }

        var ticket = await _db.RepairTickets.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (ticket is null)
            return NotFound();

        if (ticket.JournalEntryId is not null)
        {
            TempData["RepairError"] = "Pricing is locked after the repair was posted to Accounts.";
            return RedirectToAction(nameof(Ticket), new { id });
        }

        var previousExtras = await _paymentExtras.LoadAsync(id, cancellationToken);
        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
        var debitSync = await _repairDebits.SyncAsync(
            ticket,
            paidDebit,
            paidDebit > 0m ? paymentCrmCustomerId : null,
            cancellationToken);
        if (!debitSync.Success)
        {
            await tx.RollbackAsync(cancellationToken);
            TempData["RepairError"] = debitSync.Error;
            return RedirectToAction(nameof(Ticket), new { id });
        }

        var previousPaid = ticket.AmountPaidCash + ticket.AmountPaidWhish + previousExtras.AmountPaidDebit;
        var previousQuote = ticket.EstimatedPrice ?? 0m;
        var previousFullyPaid = previousQuote > 0m && previousPaid + 0.009m >= previousQuote;
        var newPaid = paidCash + paidWhish + paidDebit;
        var newQuote = price ?? 0m;
        var fullyPaid = newQuote > 0m && newPaid + 0.009m >= newQuote;
        var now = DateTimeOffset.UtcNow;

        ticket.EstimatedPrice = price;
        ticket.AmountPaidCash = paidCash;
        ticket.AmountPaidWhish = paidWhish;
        if (ticket.Status != RepairTicketStatus.Cancelled)
            ticket.ModifiedAtUtc = now;

        if (paidCash + paidWhish > 0m)
        {
            var openSession = await _cashbox.GetOpenSessionAsync(cancellationToken);
            if (openSession is not null)
                ticket.CashboxSessionId = openSession.Id;
        }
        else if (ticket.JournalEntryId is null)
        {
            ticket.CashboxSessionId = null;
        }

        await _db.SaveChangesAsync(cancellationToken);

        await _paymentExtras.SaveAsync(
            id,
            paidDebit,
            paidDebit > 0m ? paymentCrmCustomerId : null,
            cancellationToken);
        await _paymentExtras.SaveDebitLinkAsync(
            id,
            debitSync.PlanId,
            debitSync.ScheduleItemId,
            debitSync.JournalEntryId,
            debitSync.JournalStandalone,
            cancellationToken);
        await tx.CommitAsync(cancellationToken);

        DateTimeOffset? paidAt = previousExtras.PaidAtUtc;
        if (!fullyPaid)
            paidAt = null;
        else if (!previousFullyPaid || paidAt is null)
            paidAt = now;
        await _paymentExtras.StampPaidAtAsync(id, paidAt, cancellationToken);

        var money = CultureInfo.GetCultureInfo("en-US");
        if (price is null && ticket.PartsCost is null && paidCash == 0m && paidWhish == 0m && paidDebit == 0m)
        {
            TempData["RepairMessage"] = "Quote, parts cost, and payments cleared.";
        }
        else
        {
            var debitPart = paidDebit > 0m
                ? $", debit {paidDebit.ToString("C", money)} added to Debit {debitSync.PlanNumber}"
                : "";
            TempData["RepairMessage"] =
                $"Updated — quote {(price?.ToString("C", money) ?? "—")}, cash {paidCash.ToString("C", money)}, Whish {paidWhish.ToString("C", money)}{debitPart}.";
        }

        return RedirectToAction(nameof(Ticket), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddRepairPart(
        Guid id,
        Guid catalogProductId,
        CancellationToken cancellationToken)
    {
        var result = await _repairParts.AddAsync(id, catalogProductId, cancellationToken);
        TempData[result.Success ? "RepairMessage" : "RepairError"] = result.Message;
        return RedirectToAction(nameof(Ticket), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateRepairPartQuantity(
        Guid id,
        Guid lineId,
        int quantity,
        CancellationToken cancellationToken)
    {
        var result = await _repairParts.SetQuantityAsync(id, lineId, quantity, cancellationToken);
        TempData[result.Success ? "RepairMessage" : "RepairError"] = result.Message;
        return RedirectToAction(nameof(Ticket), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveRepairPart(
        Guid id,
        Guid lineId,
        CancellationToken cancellationToken)
    {
        var result = await _repairParts.RemoveAsync(id, lineId, cancellationToken);
        TempData[result.Success ? "RepairMessage" : "RepairError"] = result.Message;
        return RedirectToAction(nameof(Ticket), new { id });
    }

    private async Task<IReadOnlyList<DebitCustomerOptionViewModel>> LoadPaymentCustomersAsync(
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

    private static bool TryParseOptionalMoney(string? rawInput, out decimal? value, out string? error)
    {
        value = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawInput))
            return true;

        var raw = rawInput.Trim();
        if (!decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            && !decimal.TryParse(raw, NumberStyles.Number, CultureInfo.CurrentCulture, out parsed))
        {
            error = "Enter a valid amount, or leave the field blank to clear.";
            return false;
        }

        if (parsed < 0m || parsed > MaxRepairEstimate)
        {
            error = $"Amount must be between 0 and {MaxRepairEstimate:N2}.";
            return false;
        }

        value = parsed;
        return true;
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteRepairTicket(Guid id, CancellationToken cancellationToken)
    {
        var ticket = await _db.RepairTickets.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (ticket is null)
            return NotFound();

        if (ticket.Status != RepairTicketStatus.Intake && ticket.Status != RepairTicketStatus.Cancelled)
        {
            TempData["RepairError"] = "Only intake or cancelled tickets can be deleted.";
            return RedirectToAction(nameof(Ticket), new { id });
        }

        var restored = await _repairParts.RestoreConsumedStockAsync(
            id,
            $"Repair {ticket.TicketNumber} deleted",
            cancellationToken);
        if (!restored.Success)
        {
            TempData["RepairError"] = restored.Message;
            return RedirectToAction(nameof(Ticket), new { id });
        }

        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
        var debitSync = await _repairDebits.SyncAsync(ticket, 0m, null, cancellationToken);
        if (!debitSync.Success)
        {
            await tx.RollbackAsync(cancellationToken);
            TempData["RepairError"] = debitSync.Error;
            return RedirectToAction(nameof(Ticket), new { id });
        }

        _db.RepairTickets.Remove(ticket);
        await _db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        TempData["RepairMessage"] = $"Ticket {ticket.TicketNumber} removed.";
        return RedirectToAction(nameof(Tickets));
    }

    private async Task<RepairTicketsPageViewModel> BuildRepairTicketsPageAsync(
        NewRepairTicketFormModel form,
        bool openNewModal,
        CancellationToken cancellationToken)
    {
        var list = await _db.RepairTickets.AsNoTracking()
            .OrderByDescending(t => t.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        static RepairTicketCardViewModel Map(RepairTicket t) => new()
        {
            Id = t.Id,
            TicketNumber = t.TicketNumber,
            Barcode = t.Barcode,
            CustomerName = t.CustomerName,
            Phone = t.Phone,
            DeviceSummary = t.DeviceSummary,
            Status = t.Status
        };

        if (form.CrmCustomerId != Guid.Empty && string.IsNullOrWhiteSpace(form.Phone))
        {
            var phone = await _db.CrmCustomers.AsNoTracking()
                .Where(c => c.Id == form.CrmCustomerId)
                .Select(c => c.Phone)
                .FirstOrDefaultAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(phone))
                form.Phone = new string(phone.Where(char.IsDigit).ToArray());
        }

        return new RepairTicketsPageViewModel
        {
            Tickets = list.Select(Map).ToList(),
            Customers = await LoadPaymentCustomersAsync(cancellationToken),
            Form = form,
            OpenNewModal = openNewModal
        };
    }

    private async Task<string> AllocateRepairTicketNumberAsync(CancellationToken cancellationToken)
    {
        var prefix = $"RT-{DateTime.UtcNow:yyyyMMdd}-";

        var last = await _db.RepairTickets.AsNoTracking()
            .Where(t => t.TicketNumber.StartsWith(prefix))
            .OrderByDescending(t => t.TicketNumber)
            .Select(t => t.TicketNumber)
            .FirstOrDefaultAsync(cancellationToken);

        var next = 1;
        if (!string.IsNullOrWhiteSpace(last) && last.Length >= prefix.Length + 4)
        {
            var suffix = last.AsSpan(prefix.Length);
            if (suffix.Length == 4 && int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                next = n + 1;
        }

        if (next > 9999)
            throw new InvalidOperationException("Daily repair ticket sequence exhausted.");

        return $"{prefix}{next:D4}";
    }

    private async Task<string> AllocateRepairBarcodeAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var candidate = GenerateRepairBarcode();
            var exists = await _db.RepairTickets.AsNoTracking()
                .AnyAsync(t => t.Barcode == candidate, cancellationToken);
            if (!exists)
                return candidate;
        }

        throw new InvalidOperationException("Could not allocate a unique repair barcode.");
    }

    private static string GenerateRepairBarcode()
    {
        Span<byte> bytes = stackalloc byte[5];
        RandomNumberGenerator.Fill(bytes);
        var n = ((ulong)bytes[0] << 32)
                | ((ulong)bytes[1] << 24)
                | ((ulong)bytes[2] << 16)
                | ((ulong)bytes[3] << 8)
                | bytes[4];
        // Compact Code128-friendly value, e.g. BK4829173056
        return $"BK{(n % 10_000_000_000UL):D10}";
    }
}
