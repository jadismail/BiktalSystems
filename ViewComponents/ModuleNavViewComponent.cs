using Biktal.WebMVC.Security;
using Microsoft.AspNetCore.Mvc;

namespace Biktal.WebMVC.ViewComponents;

public sealed record ModuleNavLink(
    string Label,
    string Action,
    string? Controller = null,
    IReadOnlyList<ModuleNavLink>? Children = null);

public sealed class ModuleNavViewModel
{
    public required string Controller { get; init; }

    public required string ActiveAction { get; init; }

    public required IReadOnlyList<ModuleNavLink> Links { get; init; }

    public bool ShowInventoryExcel { get; init; }

    public bool UseModuleBar { get; init; }

    public string NavTitle { get; init; } = string.Empty;

    public IReadOnlyList<ModuleNavLink> SubLinks { get; init; } = [];

    public string? EndActionLabel { get; init; }

    public string? EndAction { get; init; }

    public string? EndController { get; init; }
}

public sealed class ModuleNavViewComponent : ViewComponent
{
    private static readonly HashSet<string> ProductActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "Products", "UsedDevices", "NewUsedDevice", "EditUsedDevice", "UsedDevice",
        "SaveUsedDevice", "RepairParts", "NewRepairPart", "EditRepairPart", "RepairPart",
        "SaveRepairPart", "Categories", "Brands", "Import"
    };

    private static readonly HashSet<string> PurchaseActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "PurchaseOrders", "PurchaseOrderDetail", "SupplierNotes", "Suppliers"
    };

    private static readonly Dictionary<string, ModuleNavLink[]> Map =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Inventory"] =
            [
                new("Products", "Products"),
                new("Purchase orders", "PurchaseOrders"),
                new("Return", "Returns"),
                new("Stock", "Stock")
            ],
            ["Repairs"] =
            [
                new("Tickets", "Tickets")
            ],
            ["Crm"] =
            [
                new("Customer", "Customers", Children:
                [
                    new("All customers", "Customers"),
                    new("Debits", "Index", "Debits")
                ]),
                new("Complaints", "Complaints"),
                new("Loyalty Program", "Loyalty")
            ],
            ["Debits"] =
            [
                new("Customer", "Customers", "Crm", Children:
                [
                    new("All customers", "Customers", "Crm"),
                    new("Debits", "Index", "Debits")
                ]),
                new("Complaints", "Complaints", "Crm"),
                new("Loyalty Program", "Loyalty", "Crm")
            ],
            ["Operations"] =
            [
                new("Admin", "Index", "Admin"),
                new("Operations hub", "Index"),
                new("Daily sales", "DailySales"),
                new("Monthly sales", "MonthlySales"),
                new("Sales", "Sales"),
                new("Inventory", "Inventory"),
                new("Low stock", "LowStock"),
                new("Repair revenue", "Repairs"),
                new("Purchase orders", "PurchaseOrders"),
                new("Stock movement", "StockMovement")
            ],
            ["Insights"] =
            [
                new("Daily", "Daily"),
                new("Monthly", "Monthly"),
                new("Yearly", "Yearly")
            ],
            ["Whish"] =
            [
                new("Balance", "Balance"),
                new("Prepaid Vouchers", "Index"),
                new("Airtime ($)", "Airtime"),
                new("Credits on Mobile", "CreditsOnMobile"),
                new("Validity Days", "ValidityDays"),
                new("History", "History")
            ],
            ["Admin"] =
            [
                new("Overview", "Index"),
                new("Settings", "Settings"),
                new("Branches", "Branches"),
                new("Tax & currency", "Tax"),
                new("Users & roles", "Users"),
                new("Backups", "Backups"),
                new("Reset data", "DataReset"),
                new("Operations", "Index", "Operations")
            ],

            ["Staff"] =
            [
                new("Overview", "Index"),
                new("Team", "Team"),
                new("New member", "NewMember"),
                new("Attendance", "Attendance"),
                new("Payroll", "Payroll"),
                new("Activity log", "Activity")
            ]
        };

    private static readonly ModuleNavLink[] ProductSubLinks =
    [
        new("All products", "Products"),
        new("Used devices", "UsedDevices"),
        new("Repair parts", "RepairParts"),
        new("Categories", "Categories"),
        new("Brands", "Brands")
    ];

    private static readonly ModuleNavLink[] PurchaseSubLinks =
    [
        new("Invoice entry", "PurchaseOrders"),
        new("Supplier notes", "SupplierNotes"),
        new("Suppliers", "Suppliers")
    ];

    public IViewComponentResult Invoke()
    {
        var controller = ViewContext.RouteData.Values["controller"]?.ToString() ?? "";
        if (!Map.TryGetValue(controller, out var links) || links.Length <= 1)
            return Content(string.Empty);

        IReadOnlyList<ModuleNavLink> visible = links;
        var principal = HttpContext?.User;
        if (string.Equals(controller, "Insights", StringComparison.OrdinalIgnoreCase)
            && principal?.CanAccessInsightsPeriods() != true)
        {
            visible = links.Where(l => string.Equals(l.Action, "Daily", StringComparison.OrdinalIgnoreCase)).ToArray();
        }

        if (visible.Count <= 1)
            return Content(string.Empty);

        var action = ViewContext.RouteData.Values["action"]?.ToString() ?? "Index";
        var isInventory = string.Equals(controller, "Inventory", StringComparison.OrdinalIgnoreCase);
        var isCrm = string.Equals(controller, "Crm", StringComparison.OrdinalIgnoreCase)
            || string.Equals(controller, "Debits", StringComparison.OrdinalIgnoreCase);
        var isRepairs = string.Equals(controller, "Repairs", StringComparison.OrdinalIgnoreCase);
        IReadOnlyList<ModuleNavLink> sub = [];
        if (isInventory)
        {
            visible = visible.Select(link => link.Action switch
            {
                "Products" => link with { Children = ProductSubLinks },
                "PurchaseOrders" => link with { Children = PurchaseSubLinks },
                _ => link
            }).ToArray();

            if (ProductActions.Contains(action))
                sub = ProductSubLinks;
            else if (PurchaseActions.Contains(action))
                sub = PurchaseSubLinks;
        }

        var viewData = ViewContext.ViewData;
        var vm = new ModuleNavViewModel
        {
            Controller = controller,
            ActiveAction = action,
            Links = visible,
            ShowInventoryExcel = isInventory,
            UseModuleBar = isInventory || isCrm || isRepairs,
            NavTitle = isInventory ? "Inventory" : isCrm ? "CRM" : isRepairs ? "Repairs" : string.Empty,
            SubLinks = sub,
            EndActionLabel = viewData["ModuleNavEndLabel"] as string,
            EndAction = viewData["ModuleNavEndAction"] as string,
            EndController = viewData["ModuleNavEndController"] as string
        };

        return View(vm);
    }
}
