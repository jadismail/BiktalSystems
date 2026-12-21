using System.Text.Json;
using System.Text.Json.Serialization;

namespace Biktal.WebMVC.Services;

public sealed class WhishMobileCreditsBalances
{
    public int TouchCredits { get; set; }
    public int AlfaCredits { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public string? UpdatedBy { get; set; }
}

public sealed class WhishMobileCreditsBalanceResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public WhishMobileCreditsBalances? Balances { get; init; }

    public static WhishMobileCreditsBalanceResult Ok(WhishMobileCreditsBalances balances) =>
        new() { Success = true, Balances = balances };

    public static WhishMobileCreditsBalanceResult Fail(string error) =>
        new() { Success = false, Error = error };
}

/// <summary>
/// Independent Touch / Alfa credit inventory for Credits on Mobile.
/// Not connected to the Whish USD/LBP float.
/// </summary>
public sealed class WhishMobileCreditsBalanceStore
{
    public static readonly string[] Providers = ["Touch", "Alfa"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WhishMobileCreditsBalanceStore(IWebHostEnvironment env)
    {
        var dir = Path.Combine(env.ContentRootPath, "App_Data");
        Directory.CreateDirectory(dir);
        _filePath = Path.Combine(dir, "whish-mobile-credits-balances.json");
    }

    public async Task<WhishMobileCreditsBalances> GetAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ReadAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public int GetProviderBalance(WhishMobileCreditsBalances balances, string provider) =>
        IsAlfa(provider) ? balances.AlfaCredits : balances.TouchCredits;

    public async Task<WhishMobileCreditsBalanceResult> AddAsync(
        int touchCredits,
        int alfaCredits,
        string? updatedBy,
        CancellationToken cancellationToken = default)
    {
        if (touchCredits < 0 || alfaCredits < 0)
            return WhishMobileCreditsBalanceResult.Fail("Credits to add cannot be negative.");

        if (touchCredits == 0 && alfaCredits == 0)
            return WhishMobileCreditsBalanceResult.Fail("Enter credits to add for Touch and/or Alfa.");

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var current = await ReadAsync(cancellationToken);
            current.TouchCredits = checked(current.TouchCredits + touchCredits);
            current.AlfaCredits = checked(current.AlfaCredits + alfaCredits);
            current.UpdatedAtUtc = DateTime.UtcNow;
            current.UpdatedBy = updatedBy;
            await WriteAsync(current, cancellationToken);
            return WhishMobileCreditsBalanceResult.Ok(current);
        }
        catch (OverflowException)
        {
            return WhishMobileCreditsBalanceResult.Fail("Credit balance is too large.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<WhishMobileCreditsBalanceResult> SetAsync(
        int touchCredits,
        int alfaCredits,
        string? updatedBy,
        CancellationToken cancellationToken = default)
    {
        if (touchCredits < 0 || alfaCredits < 0)
            return WhishMobileCreditsBalanceResult.Fail("Balances cannot be negative.");

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var current = new WhishMobileCreditsBalances
            {
                TouchCredits = touchCredits,
                AlfaCredits = alfaCredits,
                UpdatedAtUtc = DateTime.UtcNow,
                UpdatedBy = updatedBy
            };
            await WriteAsync(current, cancellationToken);
            return WhishMobileCreditsBalanceResult.Ok(current);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<WhishMobileCreditsBalanceResult> DeductAsync(
        string provider,
        int credits,
        CancellationToken cancellationToken = default)
    {
        if (credits < 1)
            return WhishMobileCreditsBalanceResult.Fail("Credits to deduct must be at least 1.");

        var normalized = NormalizeProvider(provider);
        if (normalized is null)
            return WhishMobileCreditsBalanceResult.Fail("Choose Touch or Alfa.");

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var current = await ReadAsync(cancellationToken);
            if (IsAlfa(normalized))
            {
                if (current.AlfaCredits < credits)
                    return WhishMobileCreditsBalanceResult.Fail(
                        $"Not enough Alfa credits (have {current.AlfaCredits}, need {credits}).");

                current.AlfaCredits -= credits;
            }
            else
            {
                if (current.TouchCredits < credits)
                    return WhishMobileCreditsBalanceResult.Fail(
                        $"Not enough Touch credits (have {current.TouchCredits}, need {credits}).");

                current.TouchCredits -= credits;
            }

            current.UpdatedAtUtc = DateTime.UtcNow;
            await WriteAsync(current, cancellationToken);
            return WhishMobileCreditsBalanceResult.Ok(current);
        }
        finally
        {
            _gate.Release();
        }
    }

    public static string? NormalizeProvider(string? provider)
    {
        if (string.Equals(provider, "Touch", StringComparison.OrdinalIgnoreCase))
            return "Touch";
        if (string.Equals(provider, "Alfa", StringComparison.OrdinalIgnoreCase))
            return "Alfa";
        return null;
    }

    private static bool IsAlfa(string provider) =>
        string.Equals(provider, "Alfa", StringComparison.OrdinalIgnoreCase);

    private async Task<WhishMobileCreditsBalances> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath))
            return new WhishMobileCreditsBalances();

        await using var stream = File.OpenRead(_filePath);
        var dto = await JsonSerializer.DeserializeAsync<WhishMobileCreditsBalances>(
            stream, JsonOptions, cancellationToken);

        return dto ?? new WhishMobileCreditsBalances();
    }

    private async Task WriteAsync(WhishMobileCreditsBalances balances, CancellationToken cancellationToken)
    {
        await using var stream = File.Create(_filePath);
        await JsonSerializer.SerializeAsync(stream, balances, JsonOptions, cancellationToken);
    }
}
