using System.Text.Json;
using System.Text.Json.Serialization;

namespace Biktal.WebMVC.Services;

public sealed class SupplierNoteRecord
{
    public Guid Id { get; set; }

    public Guid? SupplierId { get; set; }

    public string SupplierName { get; set; } = string.Empty;

    public string Body { get; set; } = string.Empty;

    public bool IsDone { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset? ModifiedAtUtc { get; set; }
}

public sealed class SupplierNoteStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SupplierNoteStore(IWebHostEnvironment env)
    {
        var dir = Path.Combine(env.ContentRootPath, "App_Data");
        Directory.CreateDirectory(dir);
        _filePath = Path.Combine(dir, "supplier-notes.json");
    }

    public async Task<IReadOnlyList<SupplierNoteRecord>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var list = await ReadAllUnlockedAsync(cancellationToken);
            return list
                .OrderBy(n => n.IsDone)
                .ThenBy(n => n.SupplierName, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(n => n.CreatedAtUtc)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpsertAsync(SupplierNoteRecord record, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var list = await ReadAllUnlockedAsync(cancellationToken);
            var idx = list.FindIndex(n => n.Id == record.Id);
            if (idx >= 0)
                list[idx] = record;
            else
                list.Add(record);
            await WriteAllUnlockedAsync(list, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SupplierNoteRecord?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var list = await ReadAllUnlockedAsync(cancellationToken);
            return list.FirstOrDefault(n => n.Id == id);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var list = await ReadAllUnlockedAsync(cancellationToken);
            var removed = list.RemoveAll(n => n.Id == id) > 0;
            if (removed)
                await WriteAllUnlockedAsync(list, cancellationToken);
            return removed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<SupplierNoteRecord>> ReadAllUnlockedAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath))
            return [];

        await using var stream = File.OpenRead(_filePath);
        var list = await JsonSerializer.DeserializeAsync<List<SupplierNoteRecord>>(stream, JsonOptions, cancellationToken);
        return list ?? [];
    }

    private async Task WriteAllUnlockedAsync(List<SupplierNoteRecord> list, CancellationToken cancellationToken)
    {
        var tmp = _filePath + ".tmp";
        await using (var stream = File.Create(tmp))
        {
            await JsonSerializer.SerializeAsync(stream, list, JsonOptions, cancellationToken);
        }

        File.Move(tmp, _filePath, overwrite: true);
    }
}
