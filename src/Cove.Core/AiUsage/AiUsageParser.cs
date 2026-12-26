using System.Globalization;
using System.Text.Json;
using Cove.Core.Contracts;

namespace Cove.Core.AiUsage;

/// <summary>
/// Pure, zero-dependency parser for local AI usage limit files (open JSON schema, Claude Code status JSON,
/// and T3 Code / Codex cache snapshots) with pace projection and reset countdown formatting.
/// </summary>
public static class AiUsageParser
{
    public static IReadOnlyList<AiUsageAccount> ParseJson(
        string json,
        string defaultProvider,
        DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Array.Empty<AiUsageAccount>();

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var accounts = new List<AiUsageAccount>();

            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in root.EnumerateArray())
                    TryParseAccountElement(el, defaultProvider, nowUtc, accounts);
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("accounts", out var accArr) && accArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in accArr.EnumerateArray())
                        TryParseAccountElement(el, defaultProvider, nowUtc, accounts);
                }
                else
                {
                    TryParseAccountElement(root, defaultProvider, nowUtc, accounts);
                }
            }

            return accounts;
        }
        catch
        {
            return Array.Empty<AiUsageAccount>();
        }
    }

    private static void TryParseAccountElement(
        JsonElement el,
        string defaultProvider,
        DateTimeOffset nowUtc,
        List<AiUsageAccount> output)
    {
        if (el.ValueKind != JsonValueKind.Object)
            return;

        string name = TryGetString(el, "name")
            ?? TryGetString(el, "account")
            ?? TryGetString(el, "email")
            ?? defaultProvider;
        string provider = TryGetString(el, "provider") ?? defaultProvider;

        var windows = new List<AiUsageWindow>();

        // 1. Open schema: { "name": "Budget", "windows": [{ "label": "Tokens", "used": 40, "of": 200, "resets_at": "...", "minutes": 43200 }] }
        if (el.TryGetProperty("windows", out var winArr) && winArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var w in winArr.EnumerateArray())
            {
                if (TryParseWindow(w, nowUtc) is { } parsed)
                    windows.Add(parsed);
            }
        }
        else
        {
            // 2. Claude Code / rate-limit style named windows (five_hour / seven_day / session / weekly)
            TryParseNamedWindow(el, "five_hour", "5h Window", 300, nowUtc, windows);
            TryParseNamedWindow(el, "seven_day", "7d Window", 10080, nowUtc, windows);
            TryParseNamedWindow(el, "session", "Session", 300, nowUtc, windows);
            TryParseNamedWindow(el, "weekly", "Weekly", 10080, nowUtc, windows);
        }

        if (windows.Count > 0)
            output.Add(new AiUsageAccount(name, provider, windows, nowUtc));
    }

    private static void TryParseNamedWindow(
        JsonElement parent,
        string propName,
        string fallbackLabel,
        int defaultMinutes,
        DateTimeOffset nowUtc,
        List<AiUsageWindow> output)
    {
        if (!parent.TryGetProperty(propName, out var obj) || obj.ValueKind != JsonValueKind.Object)
            return;

        double? pct = TryGetDouble(obj, "utilization")
            ?? TryGetDouble(obj, "used_percent")
            ?? TryGetDouble(obj, "used");
        if (pct is null) return;

        // Normalize 0..1 fractions vs 0..100 percentages
        double usedPct = pct.Value <= 1.0 && pct.Value > 0.0 && !obj.TryGetProperty("of", out _)
            ? pct.Value * 100.0
            : pct.Value;

        DateTimeOffset? resetsAt = TryParseTimestamp(obj, "resets_at") ?? TryParseTimestamp(obj, "reset_at");
        output.Add(BuildWindow(fallbackLabel, usedPct, null, resetsAt, defaultMinutes, nowUtc));
    }

    private static AiUsageWindow? TryParseWindow(JsonElement w, DateTimeOffset nowUtc)
    {
        if (w.ValueKind != JsonValueKind.Object) return null;

        string label = TryGetString(w, "label") ?? TryGetString(w, "name") ?? "Usage";
        double? used = TryGetDouble(w, "used") ?? TryGetDouble(w, "used_percent") ?? TryGetDouble(w, "utilization");
        if (used is null) return null;

        double? total = TryGetDouble(w, "of") ?? TryGetDouble(w, "limit") ?? TryGetDouble(w, "total");
        double usedPct;
        string? detail = null;

        if (total is > 0)
        {
            usedPct = Math.Clamp((used.Value / total.Value) * 100.0, 0.0, 100.0);
            detail = $"{FormatCompactNumber(used.Value)} / {FormatCompactNumber(total.Value)}";
        }
        else
        {
            usedPct = Math.Clamp(used.Value, 0.0, 100.0);
        }

        DateTimeOffset? resetsAt = TryParseTimestamp(w, "resets_at") ?? TryParseTimestamp(w, "reset_at");
        int? minutes = TryGetDouble(w, "minutes") is double m && m > 0 ? (int)Math.Round(m) : null;

        return BuildWindow(label, usedPct, detail, resetsAt, minutes, nowUtc);
    }

    private static AiUsageWindow BuildWindow(
        string label,
        double usedPct,
        string? detail,
        DateTimeOffset? resetsAtUtc,
        int? windowMinutes,
        DateTimeOffset nowUtc)
    {
        double clampedUsed = Math.Clamp(usedPct, 0.0, 100.0);
        double remaining = Math.Clamp(100.0 - clampedUsed, 0.0, 100.0);

        string? paceSummary = null;
        bool isOverPace = false;

        if (resetsAtUtc is { } reset && windowMinutes is > 0)
        {
            double timeLeftMin = (reset - nowUtc).TotalMinutes;
            if (timeLeftMin > 0 && timeLeftMin < windowMinutes.Value)
            {
                double elapsedFrac = Math.Clamp((windowMinutes.Value - timeLeftMin) / windowMinutes.Value, 0.02, 1.0);
                double projectedTotalUsed = clampedUsed / elapsedFrac;

                if (clampedUsed >= 99.5)
                {
                    isOverPace = true;
                    paceSummary = $"Limit reached · resets in {FormatCountdown(reset - nowUtc)}";
                }
                else if (projectedTotalUsed > 108.0 && clampedUsed >= 15.0)
                {
                    isOverPace = true;
                    double ratePerMin = clampedUsed / (windowMinutes.Value - timeLeftMin);
                    double minsToEmpty = ratePerMin > 0 ? remaining / ratePerMin : timeLeftMin;
                    paceSummary = $"Fast pace · ~{FormatCountdown(TimeSpan.FromMinutes(minsToEmpty))} left";
                }
                else
                {
                    paceSummary = $"On pace · resets in {FormatCountdown(reset - nowUtc)}";
                }
            }
            else if (timeLeftMin > 0)
            {
                paceSummary = $"Resets in {FormatCountdown(reset - nowUtc)}";
            }
        }
        else if (resetsAtUtc is { } resetOnly && resetOnly > nowUtc)
        {
            paceSummary = $"Resets in {FormatCountdown(resetOnly - nowUtc)}";
        }

        return new AiUsageWindow(label, clampedUsed, remaining, detail, resetsAtUtc, windowMinutes, paceSummary, isOverPace);
    }

    public static string FormatCountdown(TimeSpan span)
    {
        if (span.TotalMinutes < 1) return "<1m";
        if (span.TotalHours < 1) return $"{(int)Math.Ceiling(span.TotalMinutes)}m";
        if (span.TotalDays < 1) return $"{(int)span.TotalHours}h {span.Minutes}m";
        return $"{(int)span.TotalDays}d {span.Hours}h";
    }

    private static string FormatCompactNumber(double val) =>
        val >= 1_000_000 ? $"{val / 1_000_000.0:0.#}M"
        : val >= 1_000 ? $"{val / 1_000.0:0.#}k"
        : val.ToString("0.#", CultureInfo.InvariantCulture);

    private static string? TryGetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? TryGetDouble(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return d;
        return null;
    }

    private static DateTimeOffset? TryParseTimestamp(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long unix))
        {
            try { return unix > 10_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(unix) : DateTimeOffset.FromUnixTimeSeconds(unix); }
            catch { return null; }
        }
        if (v.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            return parsed.ToUniversalTime();
        return null;
    }
}
