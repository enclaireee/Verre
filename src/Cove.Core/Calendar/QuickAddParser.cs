using System.Globalization;
using System.Text.RegularExpressions;
using Cove.Core.Contracts;

namespace Cove.Core.Calendar;

/// <summary>
/// Pure natural-language quick-add event parser.
/// Understands phrases like:
///   "Dentist at 3 pm tomorrow"
///   "Standup 9:30am"
///   "Deploy Friday 14:00"
///   "Call Alex in 2 days at 10am"
///   "Doctor on Jan 15 at 2:30 pm"
/// </summary>
public static partial class QuickAddParser
{
    [GeneratedRegex(@"\b(?:at\s+)?(\d{1,2})(?::(\d{2}))?\s*(am|pm)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Time12Regex();

    [GeneratedRegex(@"\b(?:at\s+)?([01]?\d|2[0-3]):([0-5]\d)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Time24Regex();

    [GeneratedRegex(@"\bin\s+(\d{1,3})\s+days?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InDaysRegex();

    [GeneratedRegex(@"\b(?:on\s+)?(today|tomorrow|tmr|next\s+(?:mon(?:day)?|tue(?:sday)?|wed(?:nesday)?|thu(?:rsday)?|fri(?:day)?|sat(?:urday)?|sun(?:day)?)|mon(?:day)?|tue(?:sday)?|wed(?:nesday)?|thu(?:rsday)?|fri(?:day)?|sat(?:urday)?|sun(?:day)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RelativeDayRegex();

    [GeneratedRegex(@"\b(?:on\s+)?(jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:tember)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)\s+(\d{1,2})(?:st|nd|rd|th)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MonthDayRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultiSpaceRegex();

    public static CalendarEventItem? TryParse(string? input, DateTimeOffset nowLocal)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        string working = input.Trim();
        DateTime targetDate = nowLocal.Date;
        bool hasExplicitDate = false;
        int hour = 9;
        int minute = 0;
        bool hasExplicitTime = false;

        // 1. Parse time (12h with am/pm first, then 24h HH:mm)
        var t12 = Time12Regex().Match(working);
        if (t12.Success)
        {
            int h = int.Parse(t12.Groups[1].Value, CultureInfo.InvariantCulture);
            int m = t12.Groups[2].Success ? int.Parse(t12.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            bool isPm = t12.Groups[3].Value.Equals("pm", StringComparison.OrdinalIgnoreCase);
            if (h is >= 1 and <= 12 && m is >= 0 and <= 59)
            {
                hour = isPm ? (h == 12 ? 12 : h + 12) : (h == 12 ? 0 : h);
                minute = m;
                hasExplicitTime = true;
                working = working.Remove(t12.Index, t12.Length);
            }
        }
        else
        {
            var t24 = Time24Regex().Match(working);
            if (t24.Success)
            {
                hour = int.Parse(t24.Groups[1].Value, CultureInfo.InvariantCulture);
                minute = int.Parse(t24.Groups[2].Value, CultureInfo.InvariantCulture);
                hasExplicitTime = true;
                working = working.Remove(t24.Index, t24.Length);
            }
        }

        // 2. Parse date ("in N days", "Jan 15", "tomorrow", "Friday", etc.)
        var inDays = InDaysRegex().Match(working);
        if (inDays.Success)
        {
            int n = int.Parse(inDays.Groups[1].Value, CultureInfo.InvariantCulture);
            targetDate = nowLocal.Date.AddDays(n);
            hasExplicitDate = true;
            working = working.Remove(inDays.Index, inDays.Length);
        }
        else
        {
            var md = MonthDayRegex().Match(working);
            if (md.Success && TryParseMonth(md.Groups[1].Value, out int month))
            {
                int day = int.Parse(md.Groups[2].Value, CultureInfo.InvariantCulture);
                int year = nowLocal.Year;
                int maxDay = DateTime.DaysInMonth(year, month);
                if (day >= 1 && day <= maxDay)
                {
                    var candidate = new DateTime(year, month, day);
                    if (candidate < nowLocal.Date)
                        candidate = new DateTime(year + 1, month, Math.Min(day, DateTime.DaysInMonth(year + 1, month)));
                    targetDate = candidate;
                    hasExplicitDate = true;
                    working = working.Remove(md.Index, md.Length);
                }
            }
            else
            {
                var rel = RelativeDayRegex().Match(working);
                if (rel.Success)
                {
                    string token = rel.Groups[1].Value.ToLowerInvariant().Trim();
                    if (token == "today")
                    {
                        targetDate = nowLocal.Date;
                        hasExplicitDate = true;
                    }
                    else if (token is "tomorrow" or "tmr")
                    {
                        targetDate = nowLocal.Date.AddDays(1);
                        hasExplicitDate = true;
                    }
                    else
                    {
                        bool forceNextWeek = token.StartsWith("next ", StringComparison.Ordinal);
                        string dayWord = forceNextWeek ? token[5..].Trim() : token;
                        if (TryParseWeekday(dayWord, out var targetDow))
                        {
                            int delta = ((int)targetDow - (int)nowLocal.DayOfWeek + 7) % 7;
                            if (delta == 0 || forceNextWeek) delta += 7;
                            targetDate = nowLocal.Date.AddDays(delta);
                            hasExplicitDate = true;
                        }
                    }
                    working = working.Remove(rel.Index, rel.Length);
                }
            }
        }

        // If time was specified without a date and already passed today, schedule for tomorrow
        if (hasExplicitTime && !hasExplicitDate)
        {
            var candidateToday = targetDate.AddHours(hour).AddMinutes(minute);
            if (candidateToday <= nowLocal.DateTime)
                targetDate = targetDate.AddDays(1);
        }

        // Clean leftover filler prepositions at ends
        string title = MultiSpaceRegex().Replace(working, " ").Trim(' ', '-', ',', ':');
        if (title.EndsWith(" at", StringComparison.OrdinalIgnoreCase))
            title = title[..^3].Trim();
        if (title.EndsWith(" on", StringComparison.OrdinalIgnoreCase))
            title = title[..^3].Trim();
        if (string.IsNullOrWhiteSpace(title))
            title = input.Trim();

        DateTime startDt = hasExplicitTime
            ? targetDate.AddHours(hour).AddMinutes(minute)
            : targetDate;

        var startOffset = new DateTimeOffset(startDt, nowLocal.Offset);
        var endOffset = hasExplicitTime ? startOffset.AddHours(1) : startOffset.AddDays(1);

        return new CalendarEventItem(
            Id: $"local:{Guid.NewGuid():N}"[..18],
            Title: title,
            StartLocal: startOffset,
            EndLocal: endOffset,
            IsAllDay: !hasExplicitTime,
            SourceLabel: "Local",
            IsLocal: true);
    }

    private static bool TryParseWeekday(string word, out DayOfWeek dow)
    {
        dow = word switch
        {
            "mon" or "monday" => DayOfWeek.Monday,
            "tue" or "tuesday" => DayOfWeek.Tuesday,
            "wed" or "wednesday" => DayOfWeek.Wednesday,
            "thu" or "thursday" => DayOfWeek.Thursday,
            "fri" or "friday" => DayOfWeek.Friday,
            "sat" or "saturday" => DayOfWeek.Saturday,
            "sun" or "sunday" => DayOfWeek.Sunday,
            _ => (DayOfWeek)(-1)
        };
        return (int)dow >= 0;
    }

    private static bool TryParseMonth(string word, out int month)
    {
        month = word.ToLowerInvariant()[..3] switch
        {
            "jan" => 1, "feb" => 2, "mar" => 3, "apr" => 4,
            "may" => 5, "jun" => 6, "jul" => 7, "aug" => 8,
            "sep" => 9, "oct" => 10, "nov" => 11, "dec" => 12,
            _ => 0
        };
        return month > 0;
    }
}
