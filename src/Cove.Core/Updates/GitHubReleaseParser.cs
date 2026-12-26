using System.Security.Cryptography;
using System.Text.Json;
using Cove.Core.Contracts;

namespace Cove.Core.Updates;

/// <summary>
/// Pure, unit-tested GitHub Releases parser, SemVer comparator, and SHA-256 verifier.
/// </summary>
public static class GitHubReleaseParser
{
    public const string CurrentAppVersion = "2.3.0";

    public static AppReleaseInfo? ParseLatestRelease(string json, string currentVersion)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (TryGetBool(root, "draft") || TryGetBool(root, "prerelease"))
                return null;

            string tag = TryGetString(root, "tag_name") ?? string.Empty;
            string cleanVer = NormalizeVersionString(tag);
            if (string.IsNullOrEmpty(cleanVer) || !IsNewerVersion(cleanVer, currentVersion))
                return null;

            string? downloadUrl = null;
            string? sha256 = null;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = TryGetString(asset, "name") ?? string.Empty;
                    if (!name.Equals("Cove.exe", StringComparison.OrdinalIgnoreCase))
                        continue;

                    downloadUrl = TryGetString(asset, "browser_download_url");
                    string? digest = TryGetString(asset, "digest");
                    if (!string.IsNullOrWhiteSpace(digest) &&
                        digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    {
                        sha256 = digest["sha256:".Length..].Trim().ToLowerInvariant();
                    }
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(downloadUrl))
                return null;

            string title = TryGetString(root, "name") ?? $"Cove {cleanVer}";
            string notes = TryGetString(root, "body") ?? string.Empty;
            string htmlUrl = TryGetString(root, "html_url") ?? string.Empty;
            DateTimeOffset published = DateTimeOffset.TryParse(TryGetString(root, "published_at"), out var dt)
                ? dt.ToUniversalTime()
                : DateTimeOffset.UtcNow;

            return new AppReleaseInfo(cleanVer, tag, title, notes, downloadUrl, sha256, htmlUrl, published);
        }
        catch
        {
            return null;
        }
    }

    public static string NormalizeVersionString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
            s = s[1..];
        int dash = s.IndexOf('-');
        if (dash > 0) s = s[..dash];
        return s.Trim();
    }

    public static bool IsNewerVersion(string candidate, string current)
    {
        if (!TryParseSemVer(candidate, out var candVer) || !TryParseSemVer(current, out var curVer))
            return false;
        return candVer > curVer;
    }

    public static bool VerifySha256Hex(ReadOnlySpan<byte> payload, string expectedHex)
    {
        if (string.IsNullOrWhiteSpace(expectedHex))
            return false;

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(payload, hash);
        string actual = Convert.ToHexString(hash).ToLowerInvariant();
        return string.Equals(actual, expectedHex.Trim().ToLowerInvariant(), StringComparison.Ordinal);
    }

    public static bool MatchesExpectedVersionOutput(string? stdout, string expectedVersion)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return false;

        string expected = $"Cove {NormalizeVersionString(expectedVersion)}";
        return stdout.Trim().StartsWith(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseSemVer(string raw, out Version version)
    {
        string clean = NormalizeVersionString(raw);
        if (Version.TryParse(clean, out var parsed))
        {
            version = new Version(
                Math.Max(0, parsed.Major),
                Math.Max(0, parsed.Minor),
                Math.Max(0, parsed.Build));
            return true;
        }
        version = new Version(0, 0, 0);
        return false;
    }

    private static string? TryGetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool TryGetBool(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.True;
}
