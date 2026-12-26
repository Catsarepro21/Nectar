using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Nectar.WinUI.Services;

public enum SmartLensMatchKind
{
    Currency,
    Unit,
    Timezone,
    Math,
    CleanUrl,
    Color,
    Email,
    FilePath
}

public sealed record SmartLensMatch(
    SmartLensMatchKind Kind,
    string SourceText,
    string DisplayText,
    string CopyValue);

public sealed record SmartLensResult(
    string OcrText,
    IReadOnlyList<SmartLensMatch> Matches,
    string? DominantHex,
    double DominantContrastOnBlack,
    double DominantContrastOnWhite)
{
    public string PrimaryCopyText =>
        Matches.FirstOrDefault(m => m.Kind == SmartLensMatchKind.CleanUrl)?.CopyValue
        ?? (!string.IsNullOrWhiteSpace(OcrText) ? OcrText : DominantHex ?? string.Empty);

    public string BuildSummaryToast()
    {
        if (Matches.Count > 0)
        {
            var top = Matches[0];
            string extra = Matches.Count > 1 ? $" (+{Matches.Count - 1} more)" : string.Empty;
            return $"{top.DisplayText}{extra}";
        }

        if (!string.IsNullOrWhiteSpace(OcrText))
        {
            string colorSuffix = string.IsNullOrEmpty(DominantHex) ? string.Empty : $" · {DominantHex}";
            return $"Copied {OcrText.Length} chars{colorSuffix}";
        }

        if (!string.IsNullOrEmpty(DominantHex))
        {
            return $"Sampled {DominantHex} (W {DominantContrastOnWhite:0.0}:1 / B {DominantContrastOnBlack:0.0}:1)";
        }

        return "No text or insights detected";
    }
}

/// <summary>
/// Pure, zero-dependency Smart Lens intelligence engine:
/// extracts inline currency, unit, timezone, math, tracking-free URLs, colors, emails, and paths
/// from offline OCR text and captured BGRA screen pixels, plus mosaic redaction for sensitive regions.
/// </summary>
public static class SmartLensEngine
{
    private static readonly HashSet<string> TrackingQueryParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "fbclid", "gclid", "dclid", "msclkid", "igshid", "mc_cid", "mc_eid",
        "si", "s", "ref_src", "ref_url", "spm", "yclid", "_hsenc", "_hsmi",
        "mkt_tok", "vero_id", "oly_anon_id", "oly_enc_id", "wickedid", "rb_clickid"
    };

    private static readonly Dictionary<string, double> UsdRates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["USD"] = 1.0,
        ["SAR"] = 3.75,
        ["EUR"] = 0.92,
        ["GBP"] = 0.79,
        ["JPY"] = 154.0,
        ["CAD"] = 1.40,
        ["AUD"] = 1.54,
        ["AED"] = 3.6725
    };

    private static readonly Dictionary<string, int> TzUtcOffsetMinutes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UTC"] = 0,
        ["GMT"] = 0,
        ["EST"] = -300,
        ["EDT"] = -240,
        ["CST"] = -360,
        ["CDT"] = -300,
        ["MST"] = -420,
        ["MDT"] = -360,
        ["PST"] = -480,
        ["PDT"] = -420,
        ["CET"] = 60,
        ["CEST"] = 120,
        ["BST"] = 60,
        ["AST"] = 180,
        ["GST"] = 240,
        ["IST"] = 330,
        ["JST"] = 540,
        ["KST"] = 540,
        ["AEST"] = 600
    };

    private static readonly Regex CurrencySymbolRegex = new(
        @"(?<sym>[\$€£¥])\s*(?<val>\d{1,3}(?:,\d{3})*(?:\.\d{1,2})?|\d+(?:\.\d{1,2})?)",
        RegexOptions.Compiled);

    private static readonly Regex CurrencyCodeRegex = new(
        @"\b(?<val>\d{1,3}(?:,\d{3})*(?:\.\d{1,2})?|\d+(?:\.\d{1,2})?)\s*(?<code>USD|EUR|GBP|JPY|SAR|AED|CAD|AUD)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex UnitRegex = new(
        @"\b(?<val>-?\d+(?:\.\d+)?)\s*(?<unit>°?[FC]|mph|km/h|kph|mi|miles|km|ft|feet|in|inches|cm|lb|lbs|kg|oz|gal|L)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TimezoneRegex = new(
        @"\b(?<hour>\d{1,2})(?::(?<min>\d{2}))?\s*(?<ampm>AM|PM)?\s*(?<tz>UTC|GMT|EST|EDT|CST|CDT|MST|MDT|PST|PDT|CET|CEST|BST|AST|GST|IST|JST|KST|AEST)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex UrlRegex = new(
        @"https?://[^\s<>""'\)\]]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex HexColorRegex = new(
        @"#(?<hex>[0-9A-Fa-f]{6})\b",
        RegexOptions.Compiled);

    private static readonly Regex EmailRegex = new(
        @"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b",
        RegexOptions.Compiled);

    private static readonly Regex PercentOfRegex = new(
        @"\b(?<pct>\d+(?:\.\d+)?)\s*%\s+of\s+(?<base>\d+(?:,\d{3})*(?:\.\d+)?)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SimpleBinaryMathRegex = new(
        @"(?<![\w\.])(?<a>-?\d+(?:\.\d+)?)\s*(?<op>[\+\-\*×/÷])\s*(?<b>-?\d+(?:\.\d+)?)(?![\w\.])",
        RegexOptions.Compiled);

    public static SmartLensResult Analyze(
        string? ocrText,
        byte[]? bgraPixels = null,
        int width = 0,
        int height = 0,
        TimeZoneInfo? localTimeZone = null,
        DateTimeOffset? referenceNow = null)
    {
        string normalized = NormalizeWhitespace(ocrText);
        var matches = new List<SmartLensMatch>();

        if (!string.IsNullOrEmpty(normalized))
        {
            ExtractCleanUrls(normalized, matches);
            ExtractCurrencies(normalized, matches);
            ExtractUnits(normalized, matches);
            ExtractTimezones(normalized, localTimeZone ?? TimeZoneInfo.Local, referenceNow ?? DateTimeOffset.Now, matches);
            ExtractMath(normalized, matches);
            ExtractHexColors(normalized, matches);
            ExtractEmails(normalized, matches);
        }

        string? dominantHex = null;
        double contrastBlack = 0;
        double contrastWhite = 0;
        if (bgraPixels is not null && width > 0 && height > 0 && bgraPixels.Length >= (long)width * height * 4)
        {
            var (r, g, b) = SampleDominantColor(bgraPixels, width, height);
            dominantHex = $"#{r:X2}{g:X2}{b:X2}";
            double lum = ComputeRelativeLuminance(r, g, b);
            contrastBlack = ComputeContrastRatio(lum, 0.0);
            contrastWhite = ComputeContrastRatio(1.0, lum);
        }

        return new SmartLensResult(normalized, matches, dominantHex, contrastBlack, contrastWhite);
    }

    /// <summary>
    /// Strips common tracking parameters (utm_*, fbclid, gclid, si, igshid, etc.) while preserving
    /// functional query params (v, t, q, id, etc.) and skipping signed/OAuth/localhost URLs.
    /// </summary>
    public static string StripTrackingParameters(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return rawUrl;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)) return rawUrl;
        if (uri.IsLoopback || string.IsNullOrEmpty(uri.Query)) return rawUrl.Trim();

        string query = uri.Query.TrimStart('?');
        var parts = query.Split('&', StringSplitOptions.RemoveEmptyEntries);

        // Preserve signed / OAuth URLs intact so we never break auth callbacks.
        foreach (var part in parts)
        {
            int eq = part.IndexOf('=');
            string rawKey = eq >= 0 ? part[..eq] : part;
            string key = Uri.UnescapeDataString(rawKey);
            if (key.Equals("sig", StringComparison.OrdinalIgnoreCase)
                || key.Equals("signature", StringComparison.OrdinalIgnoreCase)
                || key.Equals("X-Amz-Signature", StringComparison.OrdinalIgnoreCase)
                || key.Equals("X-Goog-Signature", StringComparison.OrdinalIgnoreCase)
                || key.Equals("oauth_signature", StringComparison.OrdinalIgnoreCase)
                || key.Equals("token", StringComparison.OrdinalIgnoreCase)
                || key.Equals("access_token", StringComparison.OrdinalIgnoreCase)
                || key.Equals("id_token", StringComparison.OrdinalIgnoreCase)
                || key.Equals("code", StringComparison.OrdinalIgnoreCase)
                || key.Equals("state", StringComparison.OrdinalIgnoreCase))
            {
                return rawUrl.Trim();
            }
        }

        var kept = new List<string>(parts.Length);
        bool removedAny = false;
        foreach (var part in parts)
        {
            int eq = part.IndexOf('=');
            string key = Uri.UnescapeDataString(eq >= 0 ? part[..eq] : part);
            if (key.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) || TrackingQueryParams.Contains(key))
            {
                removedAny = true;
                continue;
            }
            kept.Add(part);
        }

        if (!removedAny) return rawUrl.Trim();

        var builder = new UriBuilder(uri)
        {
            Query = kept.Count > 0 ? string.Join("&", kept) : string.Empty
        };
        // Strip default port if UriBuilder added :443 / :80
        if (uri.IsDefaultPort) builder.Port = -1;
        return builder.Uri.AbsoluteUri;
    }

    /// <summary>
    /// In-place mosaic pixelation of a BGRA8 buffer for fast, irreversible visual redaction.
    /// </summary>
    public static byte[] PixelateBgra(byte[] sourceBgra, int width, int height, int blockSize = 12)
    {
        if (sourceBgra is null) throw new ArgumentNullException(nameof(sourceBgra));
        if (width <= 0 || height <= 0 || sourceBgra.Length < (long)width * height * 4)
            return (byte[])sourceBgra.Clone();

        int block = Math.Clamp(blockSize, 4, 64);
        byte[] output = new byte[sourceBgra.Length];

        for (int by = 0; by < height; by += block)
        {
            int yEnd = Math.Min(by + block, height);
            for (int bx = 0; bx < width; bx += block)
            {
                int xEnd = Math.Min(bx + block, width);
                long sumB = 0, sumG = 0, sumR = 0;
                int count = 0;

                for (int y = by; y < yEnd; y++)
                {
                    int rowOffset = y * width * 4;
                    for (int x = bx; x < xEnd; x++)
                    {
                        int idx = rowOffset + x * 4;
                        sumB += sourceBgra[idx];
                        sumG += sourceBgra[idx + 1];
                        sumR += sourceBgra[idx + 2];
                        count++;
                    }
                }

                byte avgB = (byte)(sumB / Math.Max(1, count));
                byte avgG = (byte)(sumG / Math.Max(1, count));
                byte avgR = (byte)(sumR / Math.Max(1, count));

                for (int y = by; y < yEnd; y++)
                {
                    int rowOffset = y * width * 4;
                    for (int x = bx; x < xEnd; x++)
                    {
                        int idx = rowOffset + x * 4;
                        output[idx] = avgB;
                        output[idx + 1] = avgG;
                        output[idx + 2] = avgR;
                        output[idx + 3] = 255;
                    }
                }
            }
        }

        return output;
    }

    public static double ComputeRelativeLuminance(byte r, byte g, byte b)
    {
        static double Linearize(byte channel)
        {
            double s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(r) + 0.7152 * Linearize(g) + 0.0722 * Linearize(b);
    }

    public static double ComputeContrastRatio(double lumA, double lumB)
    {
        double lighter = Math.Max(lumA, lumB);
        double darker = Math.Min(lumA, lumB);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static (byte R, byte G, byte B) SampleDominantColor(byte[] bgra, int width, int height)
    {
        int totalPixels = width * height;
        int stride = Math.Max(1, totalPixels / 2048);
        var buckets = new Dictionary<int, (int Count, long R, long G, long B)>();

        for (int p = 0; p < totalPixels; p += stride)
        {
            int idx = p * 4;
            byte b = bgra[idx];
            byte g = bgra[idx + 1];
            byte r = bgra[idx + 2];

            // Quantize into 16-level buckets (4 bits per channel) for fast dominant mode
            int key = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
            if (buckets.TryGetValue(key, out var acc))
            {
                buckets[key] = (acc.Count + 1, acc.R + r, acc.G + g, acc.B + b);
            }
            else
            {
                buckets[key] = (1, r, g, b);
            }
        }

        var best = buckets.Values.OrderByDescending(v => v.Count).FirstOrDefault();
        if (best.Count <= 0) return (0, 0, 0);
        return ((byte)(best.R / best.Count), (byte)(best.G / best.Count), (byte)(best.B / best.Count));
    }

    private static void ExtractCleanUrls(string text, List<SmartLensMatch> matches)
    {
        foreach (Match m in UrlRegex.Matches(text))
        {
            string raw = m.Value.TrimEnd('.', ',', ';', ')');
            string cleaned = StripTrackingParameters(raw);
            string label = !string.Equals(raw, cleaned, StringComparison.Ordinal)
                ? $"Clean URL: {cleaned}"
                : $"URL: {cleaned}";
            matches.Add(new SmartLensMatch(SmartLensMatchKind.CleanUrl, raw, label, cleaned));
            break;
        }
    }

    private static void ExtractCurrencies(string text, List<SmartLensMatch> matches)
    {
        var symMatch = CurrencySymbolRegex.Match(text);
        if (symMatch.Success && TryParseNumber(symMatch.Groups["val"].Value, out double amount))
        {
            string code = symMatch.Groups["sym"].Value switch
            {
                "$" => "USD",
                "€" => "EUR",
                "£" => "GBP",
                "¥" => "JPY",
                _ => "USD"
            };
            AddCurrencyConversion(symMatch.Value, amount, code, matches);
            return;
        }

        var codeMatch = CurrencyCodeRegex.Match(text);
        if (codeMatch.Success && TryParseNumber(codeMatch.Groups["val"].Value, out double codeAmount))
        {
            AddCurrencyConversion(codeMatch.Value, codeAmount, codeMatch.Groups["code"].Value.ToUpperInvariant(), matches);
        }
    }

    private static void AddCurrencyConversion(string raw, double amount, string fromCode, List<SmartLensMatch> matches)
    {
        if (!UsdRates.TryGetValue(fromCode, out double fromRate) || fromRate <= 0) return;
        double usd = amount / fromRate;

        string target = fromCode.Equals("USD", StringComparison.OrdinalIgnoreCase) ? "EUR" : "USD";
        double converted = usd * UsdRates[target];
        string sarPart = !fromCode.Equals("SAR", StringComparison.OrdinalIgnoreCase)
            ? $" · ~{usd * UsdRates["SAR"]:0.00} SAR"
            : string.Empty;

        string display = $"{raw.Trim()} ≈ {converted:0.00} {target}{sarPart}";
        matches.Add(new SmartLensMatch(SmartLensMatchKind.Currency, raw.Trim(), display, $"{converted:0.00} {target}"));
    }

    private static void ExtractUnits(string text, List<SmartLensMatch> matches)
    {
        var m = UnitRegex.Match(text);
        if (!m.Success) return;
        if (!double.TryParse(m.Groups["val"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
            return;

        string unit = m.Groups["unit"].Value;
        string uLower = unit.ToLowerInvariant();
        string? converted = uLower switch
        {
            "°f" or "f" => $"{(val - 32.0) * 5.0 / 9.0:0.0} °C",
            "°c" or "c" => $"{val * 9.0 / 5.0 + 32.0:0.0} °F",
            "mi" or "miles" => $"{val * 1.60934:0.00} km",
            "km" => $"{val / 1.60934:0.00} mi",
            "mph" => $"{val * 1.60934:0.0} km/h",
            "km/h" or "kph" => $"{val / 1.60934:0.0} mph",
            "ft" or "feet" => $"{val * 0.3048:0.00} m",
            "in" or "inches" => $"{val * 2.54:0.00} cm",
            "cm" => $"{val / 2.54:0.00} in",
            "lb" or "lbs" => $"{val * 0.453592:0.00} kg",
            "kg" => $"{val / 0.453592:0.00} lb",
            "oz" => $"{val * 28.3495:0.0} g",
            "gal" => $"{val * 3.78541:0.00} L",
            "l" => $"{val / 3.78541:0.00} gal",
            _ => null
        };

        if (converted is not null)
        {
            matches.Add(new SmartLensMatch(SmartLensMatchKind.Unit, m.Value, $"{m.Value} = {converted}", converted));
        }
    }

    private static void ExtractTimezones(string text, TimeZoneInfo localTz, DateTimeOffset referenceNow, List<SmartLensMatch> matches)
    {
        var m = TimezoneRegex.Match(text);
        if (!m.Success) return;
        if (!int.TryParse(m.Groups["hour"].Value, out int hour)) return;
        int min = m.Groups["min"].Success && int.TryParse(m.Groups["min"].Value, out int parsedMin) ? parsedMin : 0;
        string ampm = m.Groups["ampm"].Value.ToUpperInvariant();
        string tz = m.Groups["tz"].Value.ToUpperInvariant();

        if (!TzUtcOffsetMinutes.TryGetValue(tz, out int srcOffsetMin)) return;

        if (ampm == "PM" && hour < 12) hour += 12;
        else if (ampm == "AM" && hour == 12) hour = 0;

        if (hour is < 0 or > 23 || min is < 0 or > 59) return;

        var srcOffset = TimeSpan.FromMinutes(srcOffsetMin);
        var srcTime = new DateTimeOffset(referenceNow.Year, referenceNow.Month, referenceNow.Day, hour, min, 0, srcOffset);
        var localTime = TimeZoneInfo.ConvertTime(srcTime, localTz);

        string formatted = localTime.ToString("h:mm tt", CultureInfo.InvariantCulture);
        matches.Add(new SmartLensMatch(
            SmartLensMatchKind.Timezone,
            m.Value,
            $"{m.Value} → {formatted} local",
            formatted));
    }

    private static void ExtractMath(string text, List<SmartLensMatch> matches)
    {
        var pct = PercentOfRegex.Match(text);
        if (pct.Success
            && double.TryParse(pct.Groups["pct"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double p)
            && TryParseNumber(pct.Groups["base"].Value, out double b))
        {
            double res = (p / 100.0) * b;
            string ans = FormatMathNumber(res);
            matches.Add(new SmartLensMatch(SmartLensMatchKind.Math, pct.Value, $"{pct.Value} = {ans}", ans));
            return;
        }

        var bin = SimpleBinaryMathRegex.Match(text);
        if (bin.Success
            && double.TryParse(bin.Groups["a"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double left)
            && double.TryParse(bin.Groups["b"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double right))
        {
            string op = bin.Groups["op"].Value;
            double? res = op switch
            {
                "+" => left + right,
                "-" => left - right,
                "*" or "×" => left * right,
                "/" or "÷" when Math.Abs(right) > 1e-12 => left / right,
                _ => null
            };
            if (res.HasValue)
            {
                string ans = FormatMathNumber(res.Value);
                matches.Add(new SmartLensMatch(SmartLensMatchKind.Math, bin.Value, $"{bin.Value} = {ans}", ans));
            }
        }
    }

    private static void ExtractHexColors(string text, List<SmartLensMatch> matches)
    {
        var m = HexColorRegex.Match(text);
        if (!m.Success) return;
        string hex = "#" + m.Groups["hex"].Value.ToUpperInvariant();
        byte r = Convert.ToByte(hex.Substring(1, 2), 16);
        byte g = Convert.ToByte(hex.Substring(3, 2), 16);
        byte b = Convert.ToByte(hex.Substring(5, 2), 16);
        matches.Add(new SmartLensMatch(SmartLensMatchKind.Color, hex, $"{hex} · rgb({r}, {g}, {b})", hex));
    }

    private static void ExtractEmails(string text, List<SmartLensMatch> matches)
    {
        var m = EmailRegex.Match(text);
        if (!m.Success) return;
        matches.Add(new SmartLensMatch(SmartLensMatchKind.Email, m.Value, $"Email: {m.Value}", m.Value));
    }

    private static bool TryParseNumber(string raw, out double value) =>
        double.TryParse(raw.Replace(",", string.Empty), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static string FormatMathNumber(double value)
    {
        double rounded = Math.Round(value, 4);
        return Math.Abs(rounded - Math.Truncate(rounded)) < 1e-9
            ? ((long)Math.Truncate(rounded)).ToString(CultureInfo.InvariantCulture)
            : rounded.ToString("0.####", CultureInfo.InvariantCulture);
    }

    private static string NormalizeWhitespace(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new StringBuilder(raw.Length);
        bool prevSpace = false;
        foreach (char c in raw.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }
        return sb.ToString();
    }
}
