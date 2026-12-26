using System.Text.RegularExpressions;

namespace Cove.Core.Notifications;

public sealed record OtpExtractionMatch(
    string RawCode,
    string DisplayCode);

/// <summary>
/// Pure, offline heuristic extractor for 2FA / OTP verification codes from notification text.
/// Designed for high precision: requires explicit verification/login context and rejects
/// years, timestamps, currency amounts, phone numbers, and URLs.
/// </summary>
public static partial class OtpCodeExtractor
{
    // Context keywords indicating a login / verification / 2FA message
    [GeneratedRegex(
        @"\b(code|otp|passcode|pin|verif(?:y|ication)|2fa|mfa|login|log[\s-]?in|sign[\s-]?in|one[\s-]?time|security|auth(?:entication|enticator)?|confirm(?:ation)?|token|kode|verifikasi)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContextKeywordRegex();

    // Strong explicit pattern: "code is 482910", "OTP: 123-456", "G-482910", "verification code 849 201"
    [GeneratedRegex(
        @"(?:\b(?:code|otp|passcode|pin|token|kode)\b\s*(?:is|:|#|=|-|–|—)?\s*|\bG-)(\d{3}[\s-]\d{3}|\d{4,8})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitCodeRegex();

    // Reverse explicit pattern: "482910 is your verification code", "123-456 is your Google code"
    [GeneratedRegex(
        @"\b(\d{3}[\s-]\d{3}|\d{4,8})\b(?=\s+(?:is|as)\s+(?:your|the)\s+(?:[\w-]+\s+){0,3}(?:code|otp|passcode|pin|verification|security|login|sign[\s-]?in|one[\s-]?time|token)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReverseExplicitCodeRegex();

    // Generic standalone 6-8 digit or 3+3 split candidate (only accepted when ContextKeywordRegex matches)
    [GeneratedRegex(
        @"(?<![\w/$€£¥@#.:+-])(\d{3}[\s-]\d{3}|\d{5,8})(?![\w%.:/-])",
        RegexOptions.CultureInvariant)]
    private static partial Regex GenericCodeRegex();

    // Strip URLs so numeric IDs inside links aren't mistaken for OTP codes
    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    public static OtpExtractionMatch? TryExtract(string? title, string? body)
    {
        string combined = string.IsNullOrWhiteSpace(title)
            ? (body ?? string.Empty)
            : string.IsNullOrWhiteSpace(body)
                ? title
                : $"{title}\n{body}";

        if (string.IsNullOrWhiteSpace(combined))
            return null;

        // Avoid scanning huge non-notification blobs
        if (combined.Length > 2000)
            combined = combined[..2000];

        string sanitized = UrlRegex().Replace(combined, " ");
        if (!ContextKeywordRegex().IsMatch(sanitized))
            return null;

        // 1. Prefer explicit "code is X" / "G-XXXXXX" match
        var explicitMatch = ExplicitCodeRegex().Match(sanitized);
        if (explicitMatch.Success && TryNormalizeCandidate(explicitMatch.Groups[1].Value, sanitized, explicitMatch.Groups[1].Index, allowFourDigit: true, out var res1))
            return res1;

        // 2. Reverse explicit "XXXXXX is your verification code"
        var reverseMatch = ReverseExplicitCodeRegex().Match(sanitized);
        if (reverseMatch.Success && TryNormalizeCandidate(reverseMatch.Groups[1].Value, sanitized, reverseMatch.Groups[1].Index, allowFourDigit: true, out var res2))
            return res2;

        // 3. Fallback: standalone 5-8 digit or 3+3 split code in a message containing OTP context
        foreach (Match m in GenericCodeRegex().Matches(sanitized))
        {
            if (TryNormalizeCandidate(m.Groups[1].Value, sanitized, m.Groups[1].Index, allowFourDigit: false, out var res3))
                return res3;
        }

        return null;
    }

    private static bool TryNormalizeCandidate(
        string rawCandidate,
        string fullText,
        int index,
        bool allowFourDigit,
        out OtpExtractionMatch match)
    {
        match = default!;
        string digits = new(rawCandidate.Where(char.IsAsciiDigit).ToArray());

        int minLen = allowFourDigit ? 4 : 5;
        if (digits.Length < minLen || digits.Length > 8)
            return false;

        // Reject common calendar years (e.g. 2025, 2026) unless explicitly 5+ digits
        if (digits.Length == 4 && int.TryParse(digits, out int yearVal) && yearVal is >= 1990 and <= 2039)
        {
            // Only accept a 4-digit year-like number if directly preceded by ':' or 'is '
            int lookbackStart = Math.Max(0, index - 8);
            string prefix = fullText[lookbackStart..index];
            if (!prefix.Contains(':') && !prefix.Contains("is ", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        // Reject if immediately preceded by currency symbol
        if (index > 0)
        {
            char prev = fullText[index - 1];
            if (prev is '$' or '€' or '£' or '¥')
                return false;
        }

        // Reject if immediately followed by currency or unit words (e.g. "12345 USD", "12345 px")
        int afterIdx = index + rawCandidate.Length;
        if (afterIdx < fullText.Length)
        {
            string tail = fullText[afterIdx..Math.Min(fullText.Length, afterIdx + 8)].TrimStart();
            if (tail.StartsWith("USD", StringComparison.OrdinalIgnoreCase) ||
                tail.StartsWith("EUR", StringComparison.OrdinalIgnoreCase) ||
                tail.StartsWith("GBP", StringComparison.OrdinalIgnoreCase) ||
                tail.StartsWith("IDR", StringComparison.OrdinalIgnoreCase) ||
                tail.StartsWith("%", StringComparison.Ordinal))
            {
                return false;
            }
        }

        // Format 6-digit codes as "123 456" for effortless readability while copying raw "123456"
        string display = digits.Length == 6
            ? $"{digits[..3]} {digits[3..]}"
            : digits;

        match = new OtpExtractionMatch(digits, display);
        return true;
    }
}
