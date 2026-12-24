using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Verre.Core.Contracts;

namespace Verre.Core.Spotlight;

public sealed record InlineEvaluation(
    SpotlightItemKind Kind,
    string PrimaryValue,
    string Subtitle,
    string CopyText,
    string BadgeText,
    string IconGlyph,
    string? ColorHex = null,
    IReadOnlyList<KeyValuePair<string, string>>? Details = null);

/// <summary>
/// Zero-dependency inline calculator, unit/currency converter, color inspector,
/// and developer utility evaluator for Verre Spotlight.
/// </summary>
public static partial class InlineToolEvaluator
{
    private static readonly Dictionary<string, (string Group, double ToBase)> UnitFactors = new(StringComparer.OrdinalIgnoreCase)
    {
        // Length (base: meter)
        ["mm"] = ("length", 0.001), ["cm"] = ("length", 0.01), ["m"] = ("length", 1.0), ["km"] = ("length", 1000.0),
        ["in"] = ("length", 0.0254), ["inch"] = ("length", 0.0254), ["ft"] = ("length", 0.3048),
        ["yd"] = ("length", 0.9144), ["mi"] = ("length", 1609.344),
        // Mass (base: kilogram)
        ["mg"] = ("mass", 1e-6), ["g"] = ("mass", 0.001), ["kg"] = ("mass", 1.0),
        ["oz"] = ("mass", 0.028349523125), ["lb"] = ("mass", 0.45359237), ["lbs"] = ("mass", 0.45359237),
        // Data (base: byte, binary 1024)
        ["b"] = ("data", 1.0), ["kb"] = ("data", 1024.0), ["mb"] = ("data", 1024.0 * 1024.0),
        ["gb"] = ("data", 1024.0 * 1024.0 * 1024.0), ["tb"] = ("data", 1024.0 * 1024.0 * 1024.0 * 1024.0),
        // CSS (base: px, 1rem = 16px)
        ["px"] = ("css", 1.0), ["rem"] = ("css", 16.0), ["em"] = ("css", 16.0), ["pt"] = ("css", 96.0 / 72.0),
        // Time (base: second)
        ["ms"] = ("time", 0.001), ["s"] = ("time", 1.0), ["sec"] = ("time", 1.0),
        ["min"] = ("time", 60.0), ["m_time"] = ("time", 60.0), ["h"] = ("time", 3600.0), ["hr"] = ("time", 3600.0), ["d"] = ("time", 86400.0)
    };

    // Approximate fallback rates vs USD (updated live if CurrencyRateCache refreshes online)
    private static readonly Dictionary<string, double> DefaultUsdRates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["USD"] = 1.0,
        ["EUR"] = 0.92,
        ["GBP"] = 0.79,
        ["JPY"] = 154.0,
        ["IDR"] = 15900.0,
        ["SGD"] = 1.34,
        ["MYR"] = 4.45,
        ["AUD"] = 1.54,
        ["CAD"] = 1.40,
        ["CHF"] = 0.88,
        ["CNY"] = 7.25,
        ["KRW"] = 1400.0,
        ["INR"] = 84.5
    };

    public static InlineEvaluation? TryEvaluate(string? rawQuery, IReadOnlyDictionary<string, double>? liveUsdRates = null)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
            return null;

        string q = rawQuery.Trim();

        // 1. Developer utilities (uuid, epoch, b64, url)
        if (TryEvaluateDevTool(q) is { } dev) return dev;

        // 2. Color inspector (#hex, rgb(), hsl())
        if (TryEvaluateColor(q) is { } color) return color;

        // 3. Unit / Temperature / Currency conversion ("100 usd to idr", "5km in mi", "72f to c")
        if (TryEvaluateConversion(q, liveUsdRates ?? DefaultUsdRates) is { } conv) return conv;

        // 4. Math expression evaluator
        if (TryEvaluateMath(q) is { } math) return math;

        return null;
    }

    private static InlineEvaluation? TryEvaluateDevTool(string q)
    {
        string lower = q.ToLowerInvariant();
        if (lower is "uuid" or "guid")
        {
            string id = Guid.NewGuid().ToString();
            return new InlineEvaluation(
                SpotlightItemKind.DevTool, id, "Generated UUID v4 · Enter to copy", id, "UUID", "\uE943",
                Details: [new("Lowercase", id), new("Uppercase", id.ToUpperInvariant()), new("No dashes", id.Replace("-", ""))]);
        }

        if (lower is "now" or "epoch" or "unix" or "timestamp")
        {
            var now = DateTimeOffset.Now;
            string unix = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            return new InlineEvaluation(
                SpotlightItemKind.DevTool, unix, $"Unix timestamp · {now:yyyy-MM-dd HH:mm:ss zzz}", unix, "Time", "\uE823",
                Details:
                [
                    new("Unix (s)", unix),
                    new("Unix (ms)", now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)),
                    new("ISO 8601 UTC", now.UtcDateTime.ToString("O")),
                    new("Local", now.ToString("ddd, dd MMM yyyy HH:mm:ss"))
                ]);
        }

        if (lower.StartsWith("epoch ") && long.TryParse(q[6..].Trim(), out long ts))
        {
            var dto = Math.Abs(ts) > 99_999_999_999L
                ? DateTimeOffset.FromUnixTimeMilliseconds(ts)
                : DateTimeOffset.FromUnixTimeSeconds(ts);
            string local = dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz");
            return new InlineEvaluation(
                SpotlightItemKind.DevTool, local, $"UTC: {dto.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z", local, "Time", "\uE823",
                Details: [new("Local", local), new("UTC", dto.UtcDateTime.ToString("O"))]);
        }

        if (lower.StartsWith("b64 ") && q.Length > 4)
        {
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(q[4..]));
            return new InlineEvaluation(SpotlightItemKind.DevTool, encoded, "Base64 encoded · Enter to copy", encoded, "Base64", "\uE943");
        }

        if (lower.StartsWith("unb64 ") && q.Length > 6)
        {
            try
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(q[6..].Trim()));
                return new InlineEvaluation(SpotlightItemKind.DevTool, decoded, "Base64 decoded · Enter to copy", decoded, "Base64", "\uE943");
            }
            catch { }
        }

        if (lower.StartsWith("url ") && q.Length > 4)
        {
            string enc = Uri.EscapeDataString(q[4..]);
            return new InlineEvaluation(SpotlightItemKind.DevTool, enc, "URL encoded · Enter to copy", enc, "URL", "\uE71B");
        }

        if (lower.StartsWith("unurl ") && q.Length > 6)
        {
            string dec = Uri.UnescapeDataString(q[6..]);
            return new InlineEvaluation(SpotlightItemKind.DevTool, dec, "URL decoded · Enter to copy", dec, "URL", "\uE71B");
        }

        return null;
    }

    private static InlineEvaluation? TryEvaluateColor(string q)
    {
        byte r = 0, g = 0, b = 0;
        bool parsed = false;

        var hexMatch = HexColorRegex().Match(q);
        if (hexMatch.Success)
        {
            string hex = hexMatch.Groups[1].Value;
            if (hex.Length == 3)
                hex = $"{hex[0]}{hex[0]}{hex[1]}{hex[1]}{hex[2]}{hex[2]}";

            r = byte.Parse(hex[..2], NumberStyles.HexNumber);
            g = byte.Parse(hex[2..4], NumberStyles.HexNumber);
            b = byte.Parse(hex[4..6], NumberStyles.HexNumber);
            parsed = true;
        }
        else
        {
            var rgbMatch = RgbColorRegex().Match(q);
            if (rgbMatch.Success &&
                int.TryParse(rgbMatch.Groups[1].Value, out int ri) &&
                int.TryParse(rgbMatch.Groups[2].Value, out int gi) &&
                int.TryParse(rgbMatch.Groups[3].Value, out int bi) &&
                ri is >= 0 and <= 255 && gi is >= 0 and <= 255 && bi is >= 0 and <= 255)
            {
                r = (byte)ri; g = (byte)gi; b = (byte)bi;
                parsed = true;
            }
        }

        if (!parsed) return null;

        string hexStr = $"#{r:X2}{g:X2}{b:X2}";
        string rgbStr = $"rgb({r}, {g}, {b})";
        var (h, s, l) = RgbToHsl(r, g, b);
        string hslStr = $"hsl({Math.Round(h)}, {Math.Round(s * 100)}%, {Math.Round(l * 100)}%)";

        double lum = new RgbColor(r, g, b).RelativeLuminance;
        double contrastWhite = (1.0 + 0.05) / (lum + 0.05);
        double contrastBlack = (lum + 0.05) / 0.05;

        return new InlineEvaluation(
            SpotlightItemKind.Color,
            hexStr,
            $"{rgbStr} · {hslStr}",
            hexStr,
            "Color",
            "\uE790",
            ColorHex: hexStr,
            Details:
            [
                new("HEX", hexStr),
                new("RGB", rgbStr),
                new("HSL", hslStr),
                new("Contrast (White)", $"{contrastWhite:0.0}:1"),
                new("Contrast (Black)", $"{contrastBlack:0.0}:1")
            ]);
    }

    public static (double H, double S, double L) RgbToHsl(byte r, byte g, byte b)
    {
        double rf = r / 255.0, gf = g / 255.0, bf = b / 255.0;
        double max = Math.Max(rf, Math.Max(gf, bf));
        double min = Math.Min(rf, Math.Min(gf, bf));
        double l = (max + min) / 2.0;
        if (Math.Abs(max - min) < 1e-6)
            return (0, 0, l);

        double d = max - min;
        double s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        double h = max == rf
            ? (gf - bf) / d + (gf < bf ? 6 : 0)
            : max == gf
                ? (bf - rf) / d + 2
                : (rf - gf) / d + 4;
        return (h * 60.0, s, l);
    }

    private static InlineEvaluation? TryEvaluateConversion(string q, IReadOnlyDictionary<string, double> usdRates)
    {
        var m = ConversionRegex().Match(q);
        if (!m.Success) return null;

        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount))
            return null;

        string from = m.Groups[2].Value.Trim();
        string to = m.Groups[3].Value.Trim();

        // Temperature
        if (IsTempUnit(from) && IsTempUnit(to))
        {
            double celsius = from.ToLowerInvariant() switch
            {
                "f" or "fahrenheit" => (amount - 32.0) * 5.0 / 9.0,
                "k" or "kelvin" => amount - 273.15,
                _ => amount
            };
            double result = to.ToLowerInvariant() switch
            {
                "f" or "fahrenheit" => (celsius * 9.0 / 5.0) + 32.0,
                "k" or "kelvin" => celsius + 273.15,
                _ => celsius
            };
            string formatted = $"{FormatNumber(result)} °{char.ToUpperInvariant(to[0])}";
            return new InlineEvaluation(
                SpotlightItemKind.UnitConversion,
                formatted,
                $"{FormatNumber(amount)} °{char.ToUpperInvariant(from[0])} = {formatted}",
                FormatNumber(result),
                "Temp",
                "\uE9CA");
        }

        // Standard physical/CSS/data units
        if (UnitFactors.TryGetValue(from, out var uFrom) &&
            UnitFactors.TryGetValue(to, out var uTo) &&
            uFrom.Group == uTo.Group)
        {
            double converted = (amount * uFrom.ToBase) / uTo.ToBase;
            string formatted = $"{FormatNumber(converted)} {to.ToLowerInvariant()}";
            return new InlineEvaluation(
                SpotlightItemKind.UnitConversion,
                formatted,
                $"{FormatNumber(amount)} {from.ToLowerInvariant()} = {formatted}",
                FormatNumber(converted),
                "Unit",
                "\uECC6");
        }

        // Currency
        if (usdRates.TryGetValue(from.ToUpperInvariant(), out double rFrom) &&
            usdRates.TryGetValue(to.ToUpperInvariant(), out double rTo))
        {
            double converted = (amount / rFrom) * rTo;
            string toCode = to.ToUpperInvariant();
            string formatted = $"{converted:N2} {toCode}";
            return new InlineEvaluation(
                SpotlightItemKind.Currency,
                formatted,
                $"{amount:N2} {from.ToUpperInvariant()} ≈ {formatted}",
                Math.Round(converted, 2).ToString(CultureInfo.InvariantCulture),
                "FX",
                "\uE8C7");
        }

        return null;
    }

    private static bool IsTempUnit(string u) =>
        u.Equals("c", StringComparison.OrdinalIgnoreCase) ||
        u.Equals("f", StringComparison.OrdinalIgnoreCase) ||
        u.Equals("k", StringComparison.OrdinalIgnoreCase) ||
        u.Equals("celsius", StringComparison.OrdinalIgnoreCase) ||
        u.Equals("fahrenheit", StringComparison.OrdinalIgnoreCase) ||
        u.Equals("kelvin", StringComparison.OrdinalIgnoreCase);

    private static InlineEvaluation? TryEvaluateMath(string q)
    {
        // Require at least one operator, hex/bin prefix, function call, or percent phrase so plain numbers don't hijack searches
        string expr = q;
        var pctOf = PercentOfRegex().Match(expr);
        if (pctOf.Success)
            expr = $"({pctOf.Groups[1].Value}/100)*({pctOf.Groups[2].Value})";

        bool hasMathSignal =
            expr.IndexOfAny(['+', '-', '*', '/', '^', '%', '(']) >= 0 ||
            expr.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
            expr.StartsWith("0b", StringComparison.OrdinalIgnoreCase) ||
            expr.StartsWith("=", StringComparison.Ordinal);

        if (!hasMathSignal)
            return null;

        if (expr.StartsWith('='))
            expr = expr[1..].Trim();

        try
        {
            var parser = new MathParser(expr);
            double value = parser.ParseExpression();
            if (!parser.IsAtEnd || double.IsNaN(value) || double.IsInfinity(value))
                return null;

            string formatted = FormatNumber(value);
            var details = new List<KeyValuePair<string, string>>
            {
                new("Expression", q),
                new("Result", formatted)
            };
            if (value == Math.Truncate(value) && Math.Abs(value) < 1e15)
            {
                long intVal = (long)value;
                details.Add(new("Hex", $"0x{intVal:X}"));
                if (intVal is >= 0 and <= 65535)
                    details.Add(new("Binary", $"0b{Convert.ToString(intVal, 2)}"));
            }

            return new InlineEvaluation(
                SpotlightItemKind.Calculator,
                $"= {formatted}",
                $"{q} · Enter to copy",
                formatted,
                "Math",
                "\uE8EF",
                Details: details);
        }
        catch
        {
            return null;
        }
    }

    private static string FormatNumber(double v)
    {
        if (Math.Abs(v - Math.Round(v)) < 1e-10 && Math.Abs(v) < 1e14)
            return Math.Round(v).ToString("0", CultureInfo.InvariantCulture);

        return Math.Round(v, 8).ToString("G12", CultureInfo.InvariantCulture);
    }

    private sealed class MathParser(string input)
    {
        private readonly string _s = input;
        private int _pos;

        public bool IsAtEnd
        {
            get
            {
                SkipWs();
                return _pos >= _s.Length;
            }
        }

        public double ParseExpression()
        {
            double left = ParseTerm();
            while (true)
            {
                SkipWs();
                if (Match('+')) left += ParseTerm();
                else if (Match('-')) left -= ParseTerm();
                else break;
            }
            return left;
        }

        private double ParseTerm()
        {
            double left = ParsePower();
            while (true)
            {
                SkipWs();
                if (Match('*')) left *= ParsePower();
                else if (Match('/')) left /= ParsePower();
                else if (Match('%')) left %= ParsePower();
                else break;
            }
            return left;
        }

        private double ParsePower()
        {
            double left = ParseUnary();
            SkipWs();
            if (Match('^'))
                left = Math.Pow(left, ParsePower());
            return left;
        }

        private double ParseUnary()
        {
            SkipWs();
            if (Match('+')) return ParseUnary();
            if (Match('-')) return -ParseUnary();
            return ParsePrimary();
        }

        private double ParsePrimary()
        {
            SkipWs();
            if (Match('('))
            {
                double val = ParseExpression();
                SkipWs();
                if (!Match(')')) throw new FormatException("Missing ')'");
                return val;
            }

            // Hex / Binary literal
            if (_pos + 2 < _s.Length && _s[_pos] == '0' && _s[_pos + 1] is 'x' or 'X')
            {
                _pos += 2;
                int start = _pos;
                while (_pos < _s.Length && Uri.IsHexDigit(_s[_pos])) _pos++;
                return Convert.ToInt64(_s[start.._pos], 16);
            }
            if (_pos + 2 < _s.Length && _s[_pos] == '0' && _s[_pos + 1] is 'b' or 'B')
            {
                _pos += 2;
                int start = _pos;
                while (_pos < _s.Length && _s[_pos] is '0' or '1') _pos++;
                return Convert.ToInt64(_s[start.._pos], 2);
            }

            // Number
            if (_pos < _s.Length && (char.IsDigit(_s[_pos]) || _s[_pos] == '.'))
            {
                int start = _pos;
                while (_pos < _s.Length && (char.IsDigit(_s[_pos]) || _s[_pos] == '.')) _pos++;
                double num = double.Parse(_s[start.._pos], CultureInfo.InvariantCulture);
                SkipWs();
                if (Match('%')) num /= 100.0;
                return num;
            }

            // Identifier (function or constant)
            if (_pos < _s.Length && char.IsLetter(_s[_pos]))
            {
                int start = _pos;
                while (_pos < _s.Length && char.IsLetterOrDigit(_s[_pos])) _pos++;
                string ident = _s[start.._pos].ToLowerInvariant();
                if (ident == "pi") return Math.PI;
                if (ident == "e") return Math.E;

                SkipWs();
                if (!Match('(')) throw new FormatException("Expected '('");
                double arg = ParseExpression();
                SkipWs();
                if (!Match(')')) throw new FormatException("Expected ')'");

                return ident switch
                {
                    "sqrt" => Math.Sqrt(arg),
                    "abs" => Math.Abs(arg),
                    "sin" => Math.Sin(arg),
                    "cos" => Math.Cos(arg),
                    "tan" => Math.Tan(arg),
                    "log" => Math.Log10(arg),
                    "ln" => Math.Log(arg),
                    "round" => Math.Round(arg),
                    "floor" => Math.Floor(arg),
                    "ceil" => Math.Ceiling(arg),
                    _ => throw new FormatException($"Unknown function {ident}")
                };
            }

            throw new FormatException("Unexpected token");
        }

        private void SkipWs()
        {
            while (_pos < _s.Length && char.IsWhiteSpace(_s[_pos])) _pos++;
        }

        private bool Match(char c)
        {
            if (_pos < _s.Length && _s[_pos] == c)
            {
                _pos++;
                return true;
            }
            return false;
        }
    }

    [GeneratedRegex(@"^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$")]
    private static partial Regex HexColorRegex();

    [GeneratedRegex(@"^rgb\(\s*(\d{1,3})\s*,\s*(\d{1,3})\s*,\s*(\d{1,3})\s*\)$", RegexOptions.IgnoreCase)]
    private static partial Regex RgbColorRegex();

    [GeneratedRegex(@"^(-?\d+(?:\.\d+)?)\s*([a-zA-Z]+)\s+(?:to|in)\s+([a-zA-Z]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ConversionRegex();

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)%\s+of\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex PercentOfRegex();
}
