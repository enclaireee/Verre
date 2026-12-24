using System.Text.Json;
using Verre.Core.Contracts;

namespace Verre.Core.Clipboard;

public sealed class SnippetStore : ISnippetStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _filePath;
    private readonly object _sync = new();
    private List<SnippetItem> _items = new();

    public SnippetStore(string? customPath = null)
    {
        string dir = customPath is null
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Verre")
            : Path.GetDirectoryName(customPath) ?? ".";
        Directory.CreateDirectory(dir);
        _filePath = customPath ?? Path.Combine(dir, "snippets.json");
        Load();
    }

    public IReadOnlyList<SnippetItem> GetAll()
    {
        lock (_sync)
            return _items.ToList();
    }

    public void Upsert(SnippetItem snippet)
    {
        lock (_sync)
        {
            int idx = _items.FindIndex(s => string.Equals(s.Id, snippet.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) _items[idx] = snippet;
            else _items.Add(snippet);
            SaveUnsafe();
        }
    }

    public void Delete(string id)
    {
        lock (_sync)
        {
            _items.RemoveAll(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            SaveUnsafe();
        }
    }

    public string ExpandTokens(string template, string? currentClipboardText = null)
    {
        if (string.IsNullOrEmpty(template)) return string.Empty;
        var now = DateTime.Now;
        return template
            .Replace("{date}", now.ToString("yyyy-MM-dd"), StringComparison.OrdinalIgnoreCase)
            .Replace("{time}", now.ToString("HH:mm"), StringComparison.OrdinalIgnoreCase)
            .Replace("{datetime}", now.ToString("yyyy-MM-dd HH:mm"), StringComparison.OrdinalIgnoreCase)
            .Replace("{clipboard}", currentClipboardText ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var loaded = JsonSerializer.Deserialize<List<SnippetItem>>(File.ReadAllText(_filePath), JsonOpts);
                if (loaded is not null)
                {
                    _items = loaded;
                    return;
                }
            }
        }
        catch { }

        // Helpful starter snippets (editable/deletable by user)
        _items =
        [
            new SnippetItem("date-iso", ";date", "Today's ISO Date", "{date}"),
            new SnippetItem("timestamp", ";now", "Current Date & Time", "{datetime}"),
            new SnippetItem("shrug", ";shrug", "Shrug", @"¯\_(ツ)_/¯")
        ];
        SaveUnsafe();
    }

    private void SaveUnsafe()
    {
        try { File.WriteAllText(_filePath, JsonSerializer.Serialize(_items, JsonOpts)); }
        catch { }
    }
}
