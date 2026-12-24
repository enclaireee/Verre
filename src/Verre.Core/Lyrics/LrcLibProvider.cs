using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Verre.Core.Lyrics;

public interface ILyricsProvider
{
    Task<LyricsDocument> GetLyricsAsync(string title, string artist, string album, TimeSpan duration, CancellationToken ct);
}

public sealed class LrcLibProvider : ILyricsProvider, IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly ConcurrentDictionary<string, LyricsDocument> _cache = new(StringComparer.OrdinalIgnoreCase);

    public LrcLibProvider(HttpClient? httpClient = null)
    {
        _ownsClient = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("VerreShell/0.1 (+https://local.verre)");
        }
    }

    public async Task<LyricsDocument> GetLyricsAsync(string title, string artist, string album, TimeSpan duration, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title))
            return LyricsDocument.NotFound;

        string cleanTitle = CleanTrackString(title);
        string cleanArtist = CleanTrackString(artist);
        string key = $"{cleanArtist}||{cleanTitle}";

        if (_cache.TryGetValue(key, out var cached))
            return cached;

        try
        {
            var doc = await QueryExactAsync(cleanTitle, cleanArtist, album, duration, ct).ConfigureAwait(false)
                      ?? await QuerySearchAsync(cleanTitle, cleanArtist, ct).ConfigureAwait(false)
                      ?? LyricsDocument.NotFound;

            if (_cache.Count > 64)
                _cache.Clear();

            _cache[key] = doc;
            return doc;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return LyricsDocument.NotFound;
        }
    }

    private async Task<LyricsDocument?> QueryExactAsync(string title, string artist, string album, TimeSpan duration, CancellationToken ct)
    {
        var query = new List<string> { $"track_name={Uri.EscapeDataString(title)}" };
        if (!string.IsNullOrWhiteSpace(artist))
            query.Add($"artist_name={Uri.EscapeDataString(artist)}");
        if (!string.IsNullOrWhiteSpace(album))
            query.Add($"album_name={Uri.EscapeDataString(album)}");
        if (duration.TotalSeconds >= 10)
            query.Add($"duration={(int)Math.Round(duration.TotalSeconds)}");

        string url = $"https://lrclib.net/api/get?{string.Join("&", query)}";
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        var dto = await resp.Content.ReadFromJsonAsync<LrcLibResponse>(cancellationToken: ct).ConfigureAwait(false);
        return ConvertDto(dto);
    }

    private async Task<LyricsDocument?> QuerySearchAsync(string title, string artist, CancellationToken ct)
    {
        string q = string.IsNullOrWhiteSpace(artist) ? title : $"{artist} {title}";
        string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(q)}";
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        var results = await resp.Content.ReadFromJsonAsync<List<LrcLibResponse>>(cancellationToken: ct).ConfigureAwait(false);
        if (results is null || results.Count == 0)
            return null;

        var best = results.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.SyncedLyrics)) ?? results[0];
        return ConvertDto(best);
    }

    private static LyricsDocument? ConvertDto(LrcLibResponse? dto)
    {
        if (dto is null)
            return null;

        if (!string.IsNullOrWhiteSpace(dto.SyncedLyrics))
        {
            var parsed = LrcParser.Parse(dto.SyncedLyrics);
            if (parsed.Count > 0)
                return new LyricsDocument(true, true, parsed, dto.PlainLyrics ?? string.Empty);
        }

        if (!string.IsNullOrWhiteSpace(dto.PlainLyrics))
            return new LyricsDocument(true, false, Array.Empty<LyricLine>(), dto.PlainLyrics);

        return null;
    }

    private static string CleanTrackString(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        string cleaned = input.Trim();
        // Strip common YouTube / player suffixes like "(Official Video)" or "[Lyric Video]"
        int idx = cleaned.IndexOf(" - YouTube", StringComparison.OrdinalIgnoreCase);
        if (idx > 0)
            cleaned = cleaned[..idx];

        return cleaned.Trim();
    }

    public void Dispose()
    {
        if (_ownsClient)
            _http.Dispose();
    }

    private sealed class LrcLibResponse
    {
        [JsonPropertyName("syncedLyrics")]
        public string? SyncedLyrics { get; set; }

        [JsonPropertyName("plainLyrics")]
        public string? PlainLyrics { get; set; }
    }
}
