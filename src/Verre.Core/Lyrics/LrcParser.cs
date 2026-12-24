using System.Globalization;
using System.Text.RegularExpressions;

namespace Verre.Core.Lyrics;

public sealed record LyricLine(TimeSpan Timestamp, string Text);

public sealed record LyricsDocument(
    bool Found,
    bool IsSynced,
    IReadOnlyList<LyricLine> SyncedLines,
    string PlainText)
{
    public static LyricsDocument NotFound { get; } = new(false, false, Array.Empty<LyricLine>(), string.Empty);

    public int FindActiveLineIndex(TimeSpan position)
    {
        if (!IsSynced || SyncedLines.Count == 0)
            return -1;

        int lo = 0;
        int hi = SyncedLines.Count - 1;
        int result = -1;

        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (SyncedLines[mid].Timestamp <= position)
            {
                result = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return result;
    }
}

public static partial class LrcParser
{
    [GeneratedRegex(@"\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled)]
    private static partial Regex TimestampRegex();

    public static IReadOnlyList<LyricLine> Parse(string? lrcContent)
    {
        if (string.IsNullOrWhiteSpace(lrcContent))
            return Array.Empty<LyricLine>();

        var lines = new List<LyricLine>();
        using var reader = new StringReader(lrcContent);
        string? rawLine;

        while ((rawLine = reader.ReadLine()) is not null)
        {
            var matches = TimestampRegex().Matches(rawLine);
            if (matches.Count == 0)
                continue;

            string text = TimestampRegex().Replace(rawLine, string.Empty).Trim();
            foreach (Match m in matches)
            {
                int minutes = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                int seconds = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                int milliseconds = 0;

                if (m.Groups[3].Success)
                {
                    string frac = m.Groups[3].Value;
                    milliseconds = frac.Length switch
                    {
                        1 => int.Parse(frac, CultureInfo.InvariantCulture) * 100,
                        2 => int.Parse(frac, CultureInfo.InvariantCulture) * 10,
                        _ => int.Parse(frac[..3], CultureInfo.InvariantCulture)
                    };
                }

                var ts = new TimeSpan(0, 0, minutes, seconds, milliseconds);
                lines.Add(new LyricLine(ts, string.IsNullOrEmpty(text) ? "···" : text));
            }
        }

        lines.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        return lines;
    }
}
