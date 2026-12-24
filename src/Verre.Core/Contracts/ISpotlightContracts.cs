namespace Verre.Core.Contracts;

public enum SpotlightItemKind
{
    App,
    File,
    Folder,
    Calculator,
    UnitConversion,
    Currency,
    Color,
    DevTool,
    Clipboard,
    Snippet,
    Shell,
    Process,
    Bookmark,
    WebSearch,
    SystemCommand,
    WindowsSetting
}

public sealed record SpotlightPreview(
    string Title,
    string? Subtitle = null,
    string? BodyText = null,
    string? FilePath = null,
    string? ColorHex = null,
    byte[]? ImageBytes = null,
    IReadOnlyList<KeyValuePair<string, string>>? Metadata = null);

public sealed record SpotlightAction(
    string Id,
    string Label,
    string IconGlyph,
    string? ShortcutHint,
    bool IsDanger,
    Action Execute);

public sealed record SpotlightResult(
    string Id,
    string Title,
    string Subtitle,
    SpotlightItemKind Kind,
    int Score,
    int[] MatchedTitleIndices,
    string? IconGlyph,
    string? IconSourcePath,
    string? BadgeText,
    Action ExecutePrimary,
    Func<IReadOnlyList<SpotlightAction>>? BuildActions = null,
    SpotlightPreview? Preview = null,
    string? AccentHex = null,
    Func<SpotlightPreview?>? LoadPreview = null,
    bool AutoOpenPreview = false,
    string? QuickCopyText = null);

public interface ISpotlightProvider
{
    string Id { get; }
    int Priority { get; }
    Task<IReadOnlyList<SpotlightResult>> QueryAsync(string rawQuery, CancellationToken ct);
}

public sealed record EverythingFileHit(
    string FullPath,
    string FileName,
    string DirectoryPath,
    bool IsFolder,
    long SizeBytes,
    DateTime? ModifiedUtc);

public interface IEverythingSearchService : IDisposable
{
    bool IsAvailable { get; }
    Task<IReadOnlyList<EverythingFileHit>> SearchAsync(string query, int maxResults, CancellationToken ct);
}
