namespace Cove.Core.Contracts;

public enum ClipboardContentKind
{
    Text,
    Code,
    Url,
    Image,
    Files
}

public sealed record ClipboardEntry(
    string Id,
    string Hash,
    ClipboardContentKind Kind,
    string PreviewText,
    string? FullText,
    string? ImagePath,
    IReadOnlyList<string>? FilePaths,
    string? SourceApp,
    DateTimeOffset CapturedAtUtc,
    bool IsPinned);

public sealed record SnippetItem(
    string Id,
    string Keyword,
    string Title,
    string Content);

public interface IClipboardHistoryService : IDisposable
{
    bool IsPaused { get; set; }
    IReadOnlyList<ClipboardEntry> GetEntries();
    event EventHandler? HistoryChanged;

    void Start();
    void RememberForegroundBeforePopup();
    void CopyText(string text);
    void CopyImageFile(string imagePath);
    void PasteEntry(ClipboardEntry entry, bool plainTextOnly = false);
    void PasteTextDirectly(string text);
    void TogglePin(string entryId);
    void DeleteEntry(string entryId);
    void ClearUnpinned();
}

public interface ISnippetStore
{
    IReadOnlyList<SnippetItem> GetAll();
    void Upsert(SnippetItem snippet);
    void Delete(string id);
    string ExpandTokens(string template, string? currentClipboardText = null);
}
