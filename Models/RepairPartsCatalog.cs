namespace Biktal.WebMVC.Models;

public static class RepairPartsCatalog
{
    public const string CategoryName = "Repair Parts";

    public const string CategoryDescription = "Screens, batteries, and other parts used on repair tickets.";

    public static bool IsRepairPartsCategory(string? category) =>
        string.Equals(category?.Trim(), CategoryName, StringComparison.OrdinalIgnoreCase);
}
