using Cove.Core.Contracts;

namespace Cove.Core.Dock;

/// <summary>
/// Pure matcher tying a Dock application entry to the active Windows SMTC media session
/// so hover previews can show inline Play/Pause/Prev/Next transport controls only on the
/// app actually playing media.
/// </summary>
public static class DockMediaMatcher
{
    public static bool Matches(DockAppInfo app, MediaSnapshot media)
    {
        if (!media.HasSession || string.IsNullOrWhiteSpace(media.SourceAppId))
            return false;

        string source = NormalizeToken(media.SourceAppId);
        if (string.IsNullOrEmpty(source))
            return false;

        string exeBase = string.IsNullOrWhiteSpace(app.ExecutablePath)
            ? string.Empty
            : NormalizeToken(Path.GetFileNameWithoutExtension(app.ExecutablePath));
        string appName = NormalizeToken(app.Name);

        if (!string.IsNullOrEmpty(exeBase) && MatchesToken(source, exeBase))
            return true;

        if (!string.IsNullOrEmpty(appName) && appName.Length >= 3 && MatchesToken(source, appName))
            return true;

        return false;
    }

    private static bool MatchesToken(string sourceAppId, string token)
    {
        if (string.Equals(sourceAppId, token, StringComparison.OrdinalIgnoreCase))
            return true;

        // Handle AUMIDs like "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify" or "Chrome.exe"
        if (token.Length >= 3 && sourceAppId.Contains(token, StringComparison.OrdinalIgnoreCase))
            return true;

        // Handle known aliases (e.g. msedge <-> edge, zen <-> zenbrowser, applemusic <-> music)
        return (token, sourceAppId) switch
        {
            ("msedge", var s) when s.Contains("edge", StringComparison.OrdinalIgnoreCase) => true,
            ("edge", var s) when s.Contains("msedge", StringComparison.OrdinalIgnoreCase) => true,
            ("zen", var s) when s.Contains("zen", StringComparison.OrdinalIgnoreCase) => true,
            ("firefox", var s) when s.Contains("mozilla", StringComparison.OrdinalIgnoreCase) => true,
            _ => false
        };
    }

    private static string NormalizeToken(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return trimmed;
    }
}
