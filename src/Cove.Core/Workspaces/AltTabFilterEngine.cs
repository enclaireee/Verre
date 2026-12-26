using Cove.Core.Contracts;
using Cove.Core.Spotlight;

namespace Cove.Core.Workspaces;

/// <summary>
/// Pure, allocation-light fuzzy filter for the Alt+Tab window switcher.
/// Matches against window title, app name, and executable filename, ranking best matches first
/// while preserving MRU window order on ties.
/// </summary>
public static class AltTabFilterEngine
{
    public static IReadOnlyList<WorkspaceWindowInfo> Filter(
        IReadOnlyList<WorkspaceWindowInfo> windows,
        string? query)
    {
        if (windows.Count == 0 || string.IsNullOrWhiteSpace(query))
            return windows;

        string trimmed = query.Trim();
        var scored = new List<(WorkspaceWindowInfo Window, int Score, int OriginalIndex)>(windows.Count);

        for (int i = 0; i < windows.Count; i++)
        {
            var win = windows[i];
            int best = int.MinValue;

            if (!string.IsNullOrWhiteSpace(win.AppName))
            {
                var appMatch = FuzzyMatcher.Match(trimmed, win.AppName);
                if (appMatch.IsMatch)
                    best = Math.Max(best, appMatch.Score + 18); // Slight preference for app name hits
            }

            if (!string.IsNullOrWhiteSpace(win.WindowTitle))
            {
                var titleMatch = FuzzyMatcher.Match(trimmed, win.WindowTitle);
                if (titleMatch.IsMatch)
                    best = Math.Max(best, titleMatch.Score);
            }

            if (!string.IsNullOrWhiteSpace(win.ExecutablePath))
            {
                string exeName = Path.GetFileNameWithoutExtension(win.ExecutablePath);
                if (!string.IsNullOrEmpty(exeName))
                {
                    var exeMatch = FuzzyMatcher.Match(trimmed, exeName);
                    if (exeMatch.IsMatch)
                        best = Math.Max(best, exeMatch.Score + 10);
                }
            }

            if (best > int.MinValue)
                scored.Add((win, best, i));
        }

        if (scored.Count == 0)
            return Array.Empty<WorkspaceWindowInfo>();

        scored.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.OriginalIndex.CompareTo(b.OriginalIndex);
        });

        var result = new WorkspaceWindowInfo[scored.Count];
        for (int i = 0; i < scored.Count; i++)
            result[i] = scored[i].Window;
        return result;
    }
}
