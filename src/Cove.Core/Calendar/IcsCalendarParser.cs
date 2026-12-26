using System.Globalization;
using System.Text;
using Cove.Core.Contracts;

namespace Cove.Core.Calendar;

/// <summary>
/// Pure, zero-dependency RFC 5545 iCalendar (.ics) parser supporting line unfolding,
/// VEVENT extraction, UTC/TZID/floating/all-day timestamps, DURATION, and common RRULE
/// recurrences (DAILY, WEEKLY+BYDAY, MONTHLY, YEARLY with COUNT/UNTIL).
/// </summary>
public static class IcsCalendarParser
{
    public static IReadOnlyList<CalendarEventItem> Parse(
        string icsContent,
        string sourceLabel,
        DateTime windowStartLocal,
        DateTime windowEndLocal)
    {
        if (string.IsNullOrWhiteSpace(icsContent))
            return Array.Empty<CalendarEventItem>();

        var lines = UnfoldLines(icsContent);
        var results = new List<CalendarEventItem>();

        bool inEvent = false;
        string? uid = null;
        string? summary = null;
        string? dtStartRaw = null;
        string? dtStartParams = null;
        string? dtEndRaw = null;
        string? dtEndParams = null;
        string? durationRaw = null;
        string? rruleRaw = null;

        void FlushEvent()
        {
            if (string.IsNullOrWhiteSpace(summary) || string.IsNullOrWhiteSpace(dtStartRaw))
                return;

            if (!TryParseIcsDateTime(dtStartRaw, dtStartParams, out var startLocal, out bool isAllDay))
                return;

            DateTimeOffset endLocal;
            if (!string.IsNullOrWhiteSpace(dtEndRaw) && TryParseIcsDateTime(dtEndRaw, dtEndParams, out var parsedEnd, out _))
            {
                endLocal = parsedEnd > startLocal ? parsedEnd : startLocal.AddHours(1);
            }
            else if (!string.IsNullOrWhiteSpace(durationRaw) && TryParseDuration(durationRaw, out var dur))
            {
                endLocal = startLocal.Add(dur);
            }
            else
            {
                endLocal = isAllDay ? startLocal.AddDays(1) : startLocal.AddHours(1);
            }

            string cleanTitle = UnescapeIcsText(summary);
            string baseId = string.IsNullOrWhiteSpace(uid)
                ? $"ics:{sourceLabel}:{startLocal.Ticks}:{cleanTitle.GetHashCode():X8}"
                : $"ics:{uid}";

            if (string.IsNullOrWhiteSpace(rruleRaw))
            {
                if (endLocal.DateTime >= windowStartLocal && startLocal.DateTime <= windowEndLocal)
                {
                    results.Add(new CalendarEventItem(
                        baseId, cleanTitle, startLocal, endLocal, isAllDay, sourceLabel, IsLocal: false));
                }
            }
            else
            {
                ExpandRRule(baseId, cleanTitle, startLocal, endLocal - startLocal, isAllDay, sourceLabel, rruleRaw, windowStartLocal, windowEndLocal, results);
            }
        }

        foreach (string line in lines)
        {
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                uid = summary = dtStartRaw = dtStartParams = dtEndRaw = dtEndParams = durationRaw = rruleRaw = null;
                continue;
            }

            if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (inEvent) FlushEvent();
                inEvent = false;
                continue;
            }

            if (!inEvent) continue;

            int colon = line.IndexOf(':');
            if (colon <= 0) continue;

            string keyPart = line[..colon];
            string valuePart = line[(colon + 1)..];
            int semi = keyPart.IndexOf(';');
            string propName = semi >= 0 ? keyPart[..semi] : keyPart;
            string propParams = semi >= 0 ? keyPart[(semi + 1)..] : string.Empty;

            if (propName.Equals("UID", StringComparison.OrdinalIgnoreCase)) uid = valuePart.Trim();
            else if (propName.Equals("SUMMARY", StringComparison.OrdinalIgnoreCase)) summary = valuePart.Trim();
            else if (propName.Equals("DTSTART", StringComparison.OrdinalIgnoreCase)) { dtStartRaw = valuePart.Trim(); dtStartParams = propParams; }
            else if (propName.Equals("DTEND", StringComparison.OrdinalIgnoreCase)) { dtEndRaw = valuePart.Trim(); dtEndParams = propParams; }
            else if (propName.Equals("DURATION", StringComparison.OrdinalIgnoreCase)) durationRaw = valuePart.Trim();
            else if (propName.Equals("RRULE", StringComparison.OrdinalIgnoreCase)) rruleRaw = valuePart.Trim();
        }

        results.Sort(static (a, b) => a.StartLocal.CompareTo(b.StartLocal));
        return results;
    }

    private static List<string> UnfoldLines(string content)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
            {
                current.Append(line.AsSpan(1));
            }
            else
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
                current.Append(line);
            }
        }
        if (current.Length > 0)
            result.Add(current.ToString());
        return result;
    }

    private static bool TryParseIcsDateTime(string raw, string? propParams, out DateTimeOffset localResult, out bool isAllDay)
    {
        localResult = default;
        isAllDay = false;
        raw = raw.Trim();

        // Date-only (YYYYMMDD) -> all-day local event
        if (raw.Length == 8 && DateTime.TryParseExact(raw, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            isAllDay = true;
            localResult = new DateTimeOffset(dateOnly, TimeZoneInfo.Local.GetUtcOffset(dateOnly));
            return true;
        }

        // UTC timestamp (YYYYMMDDTHHMMSSZ)
        if (raw.EndsWith('Z') &&
            DateTime.TryParseExact(raw, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utcDt))
        {
            localResult = new DateTimeOffset(utcDt, TimeSpan.Zero).ToLocalTime();
            return true;
        }

        // Local or TZID timestamp (YYYYMMDDTHHMMSS)
        if (DateTime.TryParseExact(raw, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            if (!string.IsNullOrEmpty(propParams))
            {
                string? tzid = ExtractParam(propParams, "TZID");
                if (!string.IsNullOrWhiteSpace(tzid) && TryResolveTimeZone(tzid, out var tz))
                {
                    var offset = tz.GetUtcOffset(dt);
                    localResult = new DateTimeOffset(dt, offset).ToLocalTime();
                    return true;
                }
            }

            localResult = new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
            return true;
        }

        return false;
    }

    private static string? ExtractParam(string paramStr, string key)
    {
        foreach (string part in paramStr.Split(';'))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && part[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                return part[(eq + 1)..].Trim().Trim('"');
        }
        return null;
    }

    private static bool TryResolveTimeZone(string tzid, out TimeZoneInfo tz)
    {
        try
        {
            tz = TimeZoneInfo.FindSystemTimeZoneById(tzid);
            return true;
        }
        catch
        {
            tz = TimeZoneInfo.Local;
            return false;
        }
    }

    private static bool TryParseDuration(string raw, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        raw = raw.Trim().ToUpperInvariant();
        if (!raw.StartsWith('P') && !raw.StartsWith("+P"))
            return false;

        int days = 0, hours = 0, minutes = 0;
        int num = 0;
        bool inTime = false;
        foreach (char c in raw)
        {
            if (c == 'T') { inTime = true; continue; }
            if (char.IsAsciiDigit(c)) { num = (num * 10) + (c - '0'); continue; }
            switch (c)
            {
                case 'W': days += num * 7; num = 0; break;
                case 'D': days += num; num = 0; break;
                case 'H': hours += num; num = 0; break;
                case 'M' when inTime: minutes += num; num = 0; break;
                default: num = 0; break;
            }
        }

        duration = new TimeSpan(days, hours, minutes, 0);
        return duration > TimeSpan.Zero;
    }

    private static void ExpandRRule(
        string baseId,
        string title,
        DateTimeOffset dtStart,
        TimeSpan duration,
        bool isAllDay,
        string sourceLabel,
        string rrule,
        DateTime windowStart,
        DateTime windowEnd,
        List<CalendarEventItem> output)
    {
        string freq = string.Empty;
        int interval = 1;
        int? count = null;
        DateTimeOffset? until = null;
        HashSet<DayOfWeek>? byDay = null;

        foreach (string kv in rrule.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = kv.IndexOf('=');
            if (eq <= 0) continue;
            string k = kv[..eq].Trim().ToUpperInvariant();
            string v = kv[(eq + 1)..].Trim().ToUpperInvariant();
            switch (k)
            {
                case "FREQ": freq = v; break;
                case "INTERVAL" when int.TryParse(v, out int iv) && iv > 0: interval = iv; break;
                case "COUNT" when int.TryParse(v, out int c) && c > 0: count = c; break;
                case "UNTIL" when TryParseIcsDateTime(v, null, out var u, out _): until = u; break;
                case "BYDAY":
                    byDay = new HashSet<DayOfWeek>();
                    foreach (string d in v.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        string code = d.Length >= 2 ? d[^2..] : d;
                        if (TryParseDayOfWeek(code, out var dow))
                            byDay.Add(dow);
                    }
                    break;
            }
        }

        if (string.IsNullOrEmpty(freq))
            return;

        int emitted = 0;
        int safetyMax = 400;
        var cursor = dtStart;

        for (int step = 0; step < safetyMax; step++)
        {
            if (count.HasValue && emitted >= count.Value) break;
            if (until.HasValue && cursor > until.Value) break;
            if (cursor.DateTime > windowEnd) break;

            if (freq == "WEEKLY" && byDay is { Count: > 0 })
            {
                // Enumerate all matching weekdays within the current cursor's week
                DateTime weekStart = cursor.DateTime.Date.AddDays(-((int)cursor.DayOfWeek));
                for (int d = 0; d < 7; d++)
                {
                    var dayDt = weekStart.AddDays(d).Add(dtStart.TimeOfDay);
                    var occ = new DateTimeOffset(dayDt, TimeZoneInfo.Local.GetUtcOffset(dayDt));
                    if (occ < dtStart) continue;
                    if (!byDay.Contains(occ.DayOfWeek)) continue;
                    if (count.HasValue && emitted >= count.Value) break;
                    if (until.HasValue && occ > until.Value) break;
                    emitted++;

                    var end = occ.Add(duration);
                    if (end.DateTime >= windowStart && occ.DateTime <= windowEnd)
                        output.Add(new CalendarEventItem($"{baseId}#{occ.Ticks}", title, occ, end, isAllDay, sourceLabel, IsLocal: false));
                }
                cursor = cursor.AddDays(7 * interval);
                continue;
            }

            emitted++;
            var occEnd = cursor.Add(duration);
            if (occEnd.DateTime >= windowStart && cursor.DateTime <= windowEnd)
                output.Add(new CalendarEventItem($"{baseId}#{cursor.Ticks}", title, cursor, occEnd, isAllDay, sourceLabel, IsLocal: false));

            cursor = freq switch
            {
                "DAILY" => cursor.AddDays(interval),
                "WEEKLY" => cursor.AddDays(7 * interval),
                "MONTHLY" => cursor.AddMonths(interval),
                "YEARLY" => cursor.AddYears(interval),
                _ => windowEnd.AddDays(1)
            };
        }
    }

    private static bool TryParseDayOfWeek(string code, out DayOfWeek dow)
    {
        dow = code switch
        {
            "MO" => DayOfWeek.Monday,
            "TU" => DayOfWeek.Tuesday,
            "WE" => DayOfWeek.Wednesday,
            "TH" => DayOfWeek.Thursday,
            "FR" => DayOfWeek.Friday,
            "SA" => DayOfWeek.Saturday,
            "SU" => DayOfWeek.Sunday,
            _ => (DayOfWeek)(-1)
        };
        return (int)dow >= 0;
    }

    private static string UnescapeIcsText(string text) =>
        text.Replace("\\n", " ", StringComparison.OrdinalIgnoreCase)
            .Replace("\\,", ",", StringComparison.Ordinal)
            .Replace("\\;", ";", StringComparison.Ordinal)
            .Replace("\\\\", "\\", StringComparison.Ordinal)
            .Trim();
}
