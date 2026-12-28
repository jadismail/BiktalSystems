using System.Globalization;
using Biktal.Infrastructure;
using Biktal.Infrastructure.Finance;
using Biktal.Infrastructure.Identity;
using Biktal.Infrastructure.Persistence;
using Biktal.WebMVC.Data;
using Biktal.WebMVC.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Serilog;

// Money forms use HTML number inputs and en-US formatting ($1.00). Lock culture so
// decimals never render/bind as 1,00 (which browsers reject as non-numeric).
var moneyCulture = CultureInfo.GetCultureInfo("en-US");
CultureInfo.DefaultThreadCurrentCulture = moneyCulture;
CultureInfo.DefaultThreadCurrentUICulture = moneyCulture;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((ctx, services, cfg) =>
{
    cfg.ReadFrom.Configuration(ctx.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext();
});

builder.Services.AddInfrastructure(builder.Configuration);

// Keep passwords simple for store staff accounts.
builder.Services.Configure<IdentityOptions>(options =>
{
    options.Password.RequiredLength = 1;
    options.Password.RequireDigit = false;
    options.Password.RequireLowercase = false;
    options.Password.RequireUppercase = false;
    options.Password.RequireNonAlphanumeric = false;
    options.Password.RequiredUniqueChars = 0;
});

// InstallmentPlanService attaches new payments via plan.Payments.Add(...) with client GUIDs,
// so EF tracks them as Modified and SaveChanges issues a 0-row UPDATE (DbUpdateConcurrencyException).
// NewRowInsertFixInterceptor flips those to Added — it must be wired with AddInterceptors
// (DI registration alone is not enough).
builder.Services.AddSingleton<NewRowInsertFixInterceptor>();
builder.Services.ConfigureDbContext<ApplicationDbContext>((sp, options) =>
{
    options.AddInterceptors(sp.GetRequiredService<NewRowInsertFixInterceptor>());
});

builder.Services.AddScoped<CashboxSessionService>();
builder.Services.AddScoped<InstallmentPlanService>();
builder.Services.AddScoped<DebitAccountStatementService>();
builder.Services.Configure<BackupOptions>(builder.Configuration.GetSection(BackupOptions.SectionName));
builder.Services.AddScoped<DatabaseBackupService>();
builder.Services.AddHostedService<WeeklyBackupHostedService>();
builder.Services.AddScoped<CancelledRepairCleanupService>();
builder.Services.AddHostedService<CancelledRepairCleanupHostedService>();
builder.Services.AddScoped<RepairTicketPaymentExtrasStore>();
builder.Services.AddScoped<RepairTicketPartsService>();
builder.Services.AddScoped<RepairDebitAccountService>();
builder.Services.AddScoped<RepairDeliveryOrchestrator>();
builder.Services.AddSingleton<Biktal.WebMVC.Services.WhishVoucherPriceStore>();
builder.Services.AddSingleton<Biktal.WebMVC.Services.WhishAirtimePriceStore>();
builder.Services.AddSingleton<Biktal.WebMVC.Services.WhishMobileCreditsPriceStore>();
builder.Services.AddSingleton<Biktal.WebMVC.Services.WhishMobileCreditsBalanceStore>();
builder.Services.AddSingleton<Biktal.WebMVC.Services.WhishValidityDaysPriceStore>();
builder.Services.AddSingleton<Biktal.WebMVC.Services.WhishBalanceSessionStore>();
builder.Services.AddSingleton<Biktal.WebMVC.Services.WhishSaleHistoryStore>();
builder.Services.AddSingleton<Biktal.WebMVC.Services.UsedDeviceStore>();
builder.Services.AddSingleton<Biktal.WebMVC.Services.SupplierNoteStore>();
builder.Services.AddScoped<Biktal.WebMVC.Services.UsedDeviceCatalogSyncService>();
builder.Services.AddScoped<Biktal.WebMVC.Services.InventoryLedgerHelper>();

builder.Services.AddAuthorization();

builder.Services.AddControllersWithViews();

builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    options.DefaultRequestCulture = new RequestCulture(moneyCulture);
    options.SupportedCultures = [moneyCulture];
    options.SupportedUICultures = [moneyCulture];
});

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}
else
{
    app.UseDeveloperExceptionPage();
}

app.UseSerilogRequestLogging();
app.UseHttpsRedirection();

app.UseRequestLocalization();
app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

app.MapStaticAssets();

app.MapMethods("/Installments", new[] { "GET", "HEAD" }, (HttpContext context) =>
{
    var qs = context.Request.QueryString.HasValue ? context.Request.QueryString.Value : "";
    return Results.Redirect("/Debits" + qs);
});
app.MapMethods("/Installments/{**path}", new[] { "GET", "HEAD" }, (string path, HttpContext context) =>
{
    var qs = context.Request.QueryString.HasValue ? context.Request.QueryString.Value : "";
    return Results.Redirect("/Debits/" + path + qs);
});
app.MapMethods("/Katsh", new[] { "GET", "HEAD" }, (HttpContext context) =>
{
    var qs = context.Request.QueryString.HasValue ? context.Request.QueryString.Value : "";
    return Results.Redirect("/Whish" + qs);
});
app.MapMethods("/Katsh/{**path}", new[] { "GET", "HEAD" }, (string path, HttpContext context) =>
{
    var qs = context.Request.QueryString.HasValue ? context.Request.QueryString.Value : "";
    return Results.Redirect("/Whish/" + path + qs);
});

app.MapControllerRoute(
        name: "default",
        pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();

using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");

    try
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        await db.Database.MigrateAsync();
        await services.GetRequiredService<RepairTicketPaymentExtrasStore>()
            .EnsureSchemaAsync();
        try
        {
            await services.GetRequiredService<RepairDebitAccountService>().BackfillAsync();
        }
        catch (Exception ex)
        {
            db.ChangeTracker.Clear();
            logger.LogError(ex, "Could not add recorded repair debits to customer Debit accounts.");
        }
        await services.GetRequiredService<RepairTicketPartsService>()
            .EnsureReadyAsync();

        async Task RunSeedAsync(string name, Func<Task> seed)
        {
            try
            {
                await seed();
            }
            catch (Exception ex)
            {
                db.ChangeTracker.Clear();
                logger.LogError(ex, "Seed step '{SeedName}' failed; continuing with remaining seeds.", name);
            }
        }

        // Demo / sample catalog & CRM data should only load on a brand-new database.
        // After Admin → Reset data (settings are kept), restart must NOT refill sample rows.
        var seedDemoData = app.Configuration.GetValue("Seed:SeedDemoData", defaultValue: true);
        var storeAlreadyInitialized = await db.TenantSettings.AsNoTracking().AnyAsync();
        var runDemoSeed = seedDemoData && !storeAlreadyInitialized;

        if (runDemoSeed)
        {
            await RunSeedAsync("CatalogProduct", () => CatalogProductSeeder.SeedIfEmptyAsync(db));
            await RunSeedAsync("CatalogCategory", () => CatalogCategorySeeder.SeedIfEmptyAsync(db));
            await RunSeedAsync("CatalogBrand", () => CatalogBrandSeeder.SeedIfEmptyAsync(db));
            await RunSeedAsync("CatalogWarehouse", () => CatalogWarehouseSeeder.SeedIfEmptyAsync(db));
            await RunSeedAsync("CatalogSupplier", () => CatalogSupplierSeeder.SeedIfEmptyAsync(db));
            await RunSeedAsync("RepairTicket", () => RepairTicketSeeder.SeedIfEmptyAsync(db));
            await RunSeedAsync("Crm", () => SafeCrmDataSeeder.SeedIfEmptyAsync(db));
            await RunSeedAsync("Staff", () => StaffDataSeeder.SeedIfEmptyAsync(db));
        }
        else
        {
            logger.LogInformation(
                "Skipping demo data seed (Seed:SeedDemoData={SeedDemoData}, storeInitialized={StoreInitialized}).",
                seedDemoData,
                storeAlreadyInitialized);
        }

        await RunSeedAsync("Finance", () => FinanceDataSeeder.SeedIfEmptyAsync(db));
        await RunSeedAsync("FinanceSalesTax", () => FinanceDataSeeder.EnsureSalesTaxPayableAccountAsync(db));
        await RunSeedAsync("FinanceInventoryAccounts", () => FinanceDataSeeder.EnsureInventoryMovementAccountsAsync(db));
        await RunSeedAsync("FinanceCashboxNames", () => FinanceDataSeeder.EnsureCashboxAccountDisplayNamesAsync(db));
        await RunSeedAsync("Admin", () => AdminDataSeeder.SeedIfEmptyAsync(db));
        await RunSeedAsync("Identity", () => IdentitySeeder.SeedAsync(services));
    }
    catch (Exception ex)
    {
        logger.LogError(ex,
            "Database migration or seed failed. Check PostgreSQL is running and ConnectionStrings:DefaultConnection is correct.");
        logger.LogWarning("Continuing without a successful migration/seed. Auth and data pages may fail until the database is available.");
    }
}

app.Run();
