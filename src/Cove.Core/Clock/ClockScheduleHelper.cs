namespace Cove.Core.Clock;

/// <summary>
/// Pure clock-scheduling helper that detects whether a .NET DateTime format string displays
/// seconds/sub-seconds and aligns top-bar clock timers to minute boundaries when seconds are omitted.
/// </summary>
public static class ClockScheduleHelper
{
    public static bool FormatDisplaysSeconds(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
            return false;

        string fmt = format.Trim();
        if (fmt.Length == 1)
        {
            return fmt[0] is 'T' or 'G' or 'F' or 'u' or 'U' or 'o' or 'O' or 'r' or 'R' or 's';
        }

        bool inSingleQuote = false;
        bool inDoubleQuote = false;
        for (int i = 0; i < fmt.Length; i++)
        {
            char c = fmt[i];
            if (c == '\\' && !inSingleQuote && !inDoubleQuote)
            {
                i++; // skip escaped literal char
                continue;
            }
            if (c == '\'' && !inDoubleQuote)
            {
                inSingleQuote = !inSingleQuote;
                continue;
            }
            if (c == '"' && !inSingleQuote)
            {
                inDoubleQuote = !inDoubleQuote;
                continue;
            }
            if (!inSingleQuote && !inDoubleQuote && c is 's' or 'f' or 'F')
                return true;
        }

        return false;
    }

    public static TimeSpan ComputeNextTickDelay(DateTime now, string? format)
    {
        if (FormatDisplaysSeconds(format))
        {
            int msUntilNextSec = Math.Max(150, 1000 - now.Millisecond + 25);
            return TimeSpan.FromMilliseconds(msUntilNextSec);
        }

        int msUntilNextMin = Math.Max(250, ((60 - now.Second) * 1000) - now.Millisecond + 40);
        return TimeSpan.FromMilliseconds(msUntilNextMin);
    }
}
