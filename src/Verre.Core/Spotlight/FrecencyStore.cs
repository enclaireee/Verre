using System.Text.Json;

namespace Verre.Core.Spotlight;

/// <summary>
/// Exponential-decay frecency (frequency + recency) ranker persisted locally so
/// frequently chosen apps, files, and commands snap straight to #1 on 1-2 keystrokes.
/// </summary>
public sealed class FrecencyStore : IDisposable
{
    private const double HalfLifeDays = 14.0;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly string _filePath;
    private readonly object _sync = new();
    private readonly Dictionary<string, FrecencyRecord> _records = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _saveTimer;

    public FrecencyStore(string? customPath = null)
    {
        string dir = customPath is null
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Verre")
            : Path.GetDirectoryName(customPath) ?? ".";
        Directory.CreateDirectory(dir);
        _filePath = customPath ?? Path.Combine(dir, "frecency.json");
        Load();
    }

    public void RecordUse(string itemId, string? query = null, DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        string normalizedQuery = (query ?? string.Empty).Trim().ToLowerInvariant();

        lock (_sync)
        {
            if (!_records.TryGetValue(itemId, out var rec))
                rec = new FrecencyRecord();

            rec.UseCount++;
            rec.LastUsedUtc = now;

            if (normalizedQuery.Length is >= 1 and <= 24)
            {
                rec.QueryHits.TryGetValue(normalizedQuery, out int qCount);
                rec.QueryHits[normalizedQuery] = qCount + 1;
            }

            _records[itemId] = rec;
            ScheduleSave();
        }
    }

    public int GetBoost(string itemId, string? query = null, DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return 0;

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        string normalizedQuery = (query ?? string.Empty).Trim().ToLowerInvariant();

        lock (_sync)
        {
            if (!_records.TryGetValue(itemId, out var rec))
                return 0;

            double ageDays = Math.Max(0, (now - rec.LastUsedUtc).TotalDays);
            double decay = Math.Pow(0.5, ageDays / HalfLifeDays);
            double baseBoost = Math.Min(8, rec.UseCount) * 48.0 * decay;

            double queryBonus = 0;
            if (!string.IsNullOrEmpty(normalizedQuery))
            {
                if (rec.QueryHits.TryGetValue(normalizedQuery, out int exactHits))
                    queryBonus = Math.Min(6, exactHits) * 140.0 * decay;
                else
                {
                    foreach (var kv in rec.QueryHits)
                    {
                        if (kv.Key.StartsWith(normalizedQuery, StringComparison.Ordinal))
                        {
                            queryBonus = Math.Max(queryBonus, Math.Min(4, kv.Value) * 75.0 * decay);
                        }
                    }
                }
            }

            return (int)Math.Round(baseBoost + queryBonus);
        }
    }

    public bool Remove(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return false;

        lock (_sync)
        {
            if (!_records.Remove(itemId))
                return false;
            ScheduleSave();
            return true;
        }
    }

    public void Flush()
    {
        lock (_sync)
            SaveInternalUnsafe();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            var loaded = JsonSerializer.Deserialize<Dictionary<string, FrecencyRecord>>(File.ReadAllText(_filePath), JsonOpts);
            if (loaded is null) return;
            foreach (var kv in loaded)
                _records[kv.Key] = kv.Value;
        }
        catch { }
    }

    private void ScheduleSave()
    {
        _saveTimer?.Dispose();
        _saveTimer = new Timer(_ =>
        {
            lock (_sync) SaveInternalUnsafe();
        }, null, 600, Timeout.Infinite);
    }

    private void SaveInternalUnsafe()
    {
        try
        {
            File.WriteAllText(_filePath, JsonSerializer.Serialize(_records, JsonOpts));
        }
        catch { }
    }

    public void Dispose()
    {
        _saveTimer?.Dispose();
        Flush();
    }

    private sealed class FrecencyRecord
    {
        public int UseCount { get; set; }
        public DateTimeOffset LastUsedUtc { get; set; }
        public Dictionary<string, int> QueryHits { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
