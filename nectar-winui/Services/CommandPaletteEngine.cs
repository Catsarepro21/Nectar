using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Nectar.WinUI.Services;

public enum PaletteItemKind
{
    Calculator = 0,
    Window = 1,
    Action = 2,
    App = 3,
    Clipboard = 4
}

public sealed record PaletteItem(
    string Id,
    string Title,
    string Subtitle,
    string Glyph,
    PaletteItemKind Kind,
    string Badge,
    string Payload);

/// <summary>
/// Pure-C# Spotlight command palette ranking, fuzzy matching, live math evaluator,
/// and unit converter. Zero WinUI dependencies so it is 100% unit-testable.
/// </summary>
public static partial class CommandPaletteEngine
{
    [GeneratedRegex(@"^\s*(?:=\s*)?(?<val>-?\d+(?:\.\d+)?)\s*(?<from>°?f|°?c|km|mi|miles?|m|ft|feet|cm|in|inches|kg|lbs?|pounds?|gb|mb)\s+(?:to|in)\s+(?<to>°?f|°?c|km|mi|miles?|m|ft|feet|cm|in|inches|kg|lbs?|pounds?|gb|mb)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnitConversionRegex();

    [GeneratedRegex(@"^\s*(?:=\s*)?(?<pct>-?\d+(?:\.\d+)?)\s*%\s+of\s+(?<base>-?\d+(?:\.\d+)?)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PercentOfRegex();

    [GeneratedRegex(@"^\s*(?:=\s*)?0x(?<hex>[0-9a-fA-F]{1,12})\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex HexLiteralRegex();

    [GeneratedRegex(@"^\s*#(?<hex>[0-9a-fA-F]{3}|[0-9a-fA-F]{6})\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ColorHexRegex();

    [GeneratedRegex(@"^\s*rgb\(\s*(?<r>\d{1,3})\s*,\s*(?<g>\d{1,3})\s*,\s*(?<b>\d{1,3})\s*\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ColorRgbRegex();

    [GeneratedRegex(@"^\s*hsl\(\s*(?<h>\d{1,3})\s*,\s*(?<s>\d{1,3})%?\s*,\s*(?<l>\d{1,3})%?\s*\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ColorHslRegex();

    [GeneratedRegex(@"^\s*(?:contrast|wcag)\s+(?<c1>#[0-9a-fA-F]{3,6}|rgb\([^\)]+\))\s+(?:on|vs|/)?\s*(?<c2>#[0-9a-fA-F]{3,6}|rgb\([^\)]+\))\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContrastRegex();

    [GeneratedRegex(@"#(?<hex>[0-9a-fA-F]{6})", RegexOptions.CultureInvariant)]
    private static partial Regex HexExtractRegex();

    [GeneratedRegex(@"^\s*(?<ts>\d{10}|\d{13})\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex UnixTimestampRegex();

    public static IReadOnlyList<PaletteItem> Search(
        string? rawQuery,
        IReadOnlyList<PaletteItem> catalog,
        int maxResults = 8)
    {
        if (maxResults <= 0) return Array.Empty<PaletteItem>();

        string query = (rawQuery ?? string.Empty).Trim();
        var results = new List<PaletteItem>(maxResults);

        if (string.IsNullOrEmpty(query))
        {
            // Default curated view: live windows first, then top built-in actions
            foreach (var item in catalog
                         .OrderBy(i => i.Kind switch
                         {
                             PaletteItemKind.Action => 0,
                             PaletteItemKind.Window => 1,
                             PaletteItemKind.App => 2,
                             PaletteItemKind.Clipboard => 3,
                             _ => 4
                         })
                         .Take(maxResults))
            {
                results.Add(item);
            }
            return results;
        }

        // 0. Live Color Converter & WCAG Contrast Ratio evaluator (Raycast-grade, zero disk I/O)
        if (TryEvaluateColorOrContrast(query, out string colorTitle, out string colorDetail, out string colorPayload, out string colorBadge))
        {
            results.Add(new PaletteItem(
                Id: "color:result",
                Title: colorTitle,
                Subtitle: $"{colorDetail} · Press Enter to copy",
                Glyph: "\uE790",
                Kind: PaletteItemKind.Calculator,
                Badge: colorBadge,
                Payload: colorPayload));
        }

        // 0b. Pure-C# Developer Utilities (UUID, Unix Epoch, Base64)
        if (TryEvaluateUtility(query, out string utilTitle, out string utilDetail, out string utilPayload, out string utilBadge))
        {
            results.Add(new PaletteItem(
                Id: "util:result",
                Title: utilTitle,
                Subtitle: $"{utilDetail} · Press Enter to copy",
                Glyph: "\uE943",
                Kind: PaletteItemKind.Calculator,
                Badge: utilBadge,
                Payload: utilPayload));
        }

        // 1. Live Calculator / Unit Conversion at top slot
        if (TryEvaluateMathOrUnit(query, out string calcValue, out string calcDetail))
        {
            results.Add(new PaletteItem(
                Id: "calc:result",
                Title: calcValue,
                Subtitle: $"{calcDetail} · Press Enter to copy",
                Glyph: "\uE8EF",
                Kind: PaletteItemKind.Calculator,
                Badge: "Calc",
                Payload: calcValue));
        }

        // 2. Special prefix "clip " narrows directly to clipboard history
        bool clipOnly = query.StartsWith("clip ", StringComparison.OrdinalIgnoreCase);
        string effectiveQuery = clipOnly ? query[5..].Trim() : query;

        var scored = new List<(PaletteItem Item, int Score)>();
        foreach (var item in catalog)
        {
            if (clipOnly && item.Kind != PaletteItemKind.Clipboard) continue;

            int score;
            if (clipOnly && string.IsNullOrEmpty(effectiveQuery))
            {
                score = 100;
            }
            else
            {
                score = ScoreMatch(effectiveQuery, item.Title, item.Subtitle);
                if (score <= 0) continue;
            }

            // Slight priority bias: running windows & actions beat raw .lnk apps on ties
            score += item.Kind switch
            {
                PaletteItemKind.Window => 18,
                PaletteItemKind.Action => 14,
                PaletteItemKind.App => 6,
                PaletteItemKind.Clipboard => clipOnly ? 25 : 2,
                _ => 0
            };
            scored.Add((item, score));
        }

        int remaining = maxResults - results.Count;
        foreach (var entry in scored
                     .OrderByDescending(x => x.Score)
                     .ThenBy(x => x.Item.Title.Length)
                     .Take(remaining))
        {
            results.Add(entry.Item);
        }

        return results;
    }

    public static int ScoreMatch(string query, string title, string subtitle)
    {
        if (string.IsNullOrWhiteSpace(query)) return 0;

        int titleScore = ScoreSingleField(query, title);
        int subScore = ScoreSingleField(query, subtitle);
        if (titleScore <= 0 && subScore <= 0) return 0;

        // Title matches weigh substantially more than subtitle matches
        return Math.Max(titleScore * 2, subScore);
    }

    private static int ScoreSingleField(string query, string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        string q = query.Trim().ToLowerInvariant();
        string t = text.ToLowerInvariant();
        if (q.Length == 0) return 0;

        if (t == q) return 300;
        if (t.StartsWith(q, StringComparison.Ordinal)) return 220 - Math.Min(40, t.Length - q.Length);

        int idx = t.IndexOf(q, StringComparison.Ordinal);
        if (idx > 0)
        {
            bool wordBoundary = !char.IsLetterOrDigit(t[idx - 1]);
            return (wordBoundary ? 175 : 125) - Math.Min(30, idx);
        }

        // Ordered subsequence match (supports acronym/initialism queries like "srgb" -> "SignalRGB")
        int qi = 0;
        int boundaryHits = 0;
        int consecutive = 0;
        int maxConsecutive = 0;
        for (int ti = 0; ti < t.Length && qi < q.Length; ti++)
        {
            if (t[ti] == q[qi])
            {
                if (ti == 0 || !char.IsLetterOrDigit(t[ti - 1]) || (ti > 0 && char.IsUpper(text[ti]) && !char.IsUpper(text[ti - 1])))
                {
                    boundaryHits++;
                }
                consecutive++;
                if (consecutive > maxConsecutive) maxConsecutive = consecutive;
                qi++;
            }
            else
            {
                consecutive = 0;
            }
        }

        if (qi != q.Length) return 0;
        return 45 + (boundaryHits * 16) + (maxConsecutive * 8) - Math.Min(25, t.Length / 4);
    }

    public static bool TryEvaluateColorOrContrast(
        string input,
        out string title,
        out string detail,
        out string payload,
        out string badge)
    {
        title = string.Empty;
        detail = string.Empty;
        payload = string.Empty;
        badge = "Color";
        if (string.IsNullOrWhiteSpace(input)) return false;

        // 1. WCAG contrast ratio: "contrast #fff on #12F999"
        var cMatch = ContrastRegex().Match(input);
        if (cMatch.Success &&
            TryParseColor(cMatch.Groups["c1"].Value, out byte r1, out byte g1, out byte b1) &&
            TryParseColor(cMatch.Groups["c2"].Value, out byte r2, out byte g2, out byte b2))
        {
            double l1 = RelativeLuminance(r1, g1, b1);
            double l2 = RelativeLuminance(r2, g2, b2);
            double ratio = (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
            string grade = ratio >= 7.0 ? "AAA · AA"
                         : ratio >= 4.5 ? "AA · Large AAA"
                         : ratio >= 3.0 ? "Large AA only"
                         : "Fail";
            string ratioStr = $"{ratio:0.00}:1";
            title = $"{ratioStr} · {grade}";
            detail = $"#{r1:X2}{g1:X2}{b1:X2} on #{r2:X2}{g2:X2}{b2:X2}";
            payload = ratioStr;
            badge = "WCAG";
            return true;
        }

        // 2. Single color conversion (#HEX, rgb(...), hsl(...))
        if (TryParseColor(input, out byte r, out byte g, out byte b))
        {
            string hex = $"#{r:X2}{g:X2}{b:X2}";
            var (h, s, l) = RgbToHsl(r, g, b);
            string rgbStr = $"rgb({r}, {g}, {b})";
            string hslStr = $"hsl({h}, {s}%, {l}%)";
            bool startedAsHex = input.TrimStart().StartsWith('#');
            title = startedAsHex ? $"{rgbStr} · {hslStr}" : $"{hex} · {hslStr}";
            detail = startedAsHex ? $"{hex} color conversion" : $"{rgbStr} color conversion";
            payload = startedAsHex ? rgbStr : hex;
            badge = "Color";
            return true;
        }

        return false;
    }

    private static bool TryParseColor(string raw, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        var hm = ColorHexRegex().Match(raw);
        if (hm.Success)
        {
            string h = hm.Groups["hex"].Value;
            if (h.Length == 3)
            {
                h = $"{h[0]}{h[0]}{h[1]}{h[1]}{h[2]}{h[2]}";
            }
            r = byte.Parse(h[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            g = byte.Parse(h[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            b = byte.Parse(h[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return true;
        }

        var rm = ColorRgbRegex().Match(raw);
        if (rm.Success &&
            int.TryParse(rm.Groups["r"].Value, out int ri) && ri is >= 0 and <= 255 &&
            int.TryParse(rm.Groups["g"].Value, out int gi) && gi is >= 0 and <= 255 &&
            int.TryParse(rm.Groups["b"].Value, out int bi) && bi is >= 0 and <= 255)
        {
            r = (byte)ri;
            g = (byte)gi;
            b = (byte)bi;
            return true;
        }

        var slm = ColorHslRegex().Match(raw);
        if (slm.Success &&
            int.TryParse(slm.Groups["h"].Value, out int hi) && hi is >= 0 and <= 360 &&
            int.TryParse(slm.Groups["s"].Value, out int si) && si is >= 0 and <= 100 &&
            int.TryParse(slm.Groups["l"].Value, out int li) && li is >= 0 and <= 100)
        {
            (r, g, b) = HslToRgb(hi % 360, si / 100.0, li / 100.0);
            return true;
        }

        return false;
    }

    private static double RelativeLuminance(byte r, byte g, byte b)
    {
        static double Linear(byte c)
        {
            double s = c / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(r) + 0.7152 * Linear(g) + 0.0722 * Linear(b);
    }

    private static (int H, int S, int L) RgbToHsl(byte r, byte g, byte b)
    {
        double rd = r / 255.0, gd = g / 255.0, bd = b / 255.0;
        double max = Math.Max(rd, Math.Max(gd, bd));
        double min = Math.Min(rd, Math.Min(gd, bd));
        double l = (max + min) / 2.0;
        double h = 0, s = 0;
        if (Math.Abs(max - min) > 1e-9)
        {
            double d = max - min;
            s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
            if (Math.Abs(max - rd) < 1e-9) h = (gd - bd) / d + (gd < bd ? 6.0 : 0.0);
            else if (Math.Abs(max - gd) < 1e-9) h = (bd - rd) / d + 2.0;
            else h = (rd - gd) / d + 4.0;
            h *= 60.0;
        }
        return ((int)Math.Round(h) % 360, (int)Math.Round(s * 100.0), (int)Math.Round(l * 100.0));
    }

    private static (byte R, byte G, byte B) HslToRgb(double h, double s, double l)
    {
        double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        double m = l - c / 2.0;
        (double r1, double g1, double b1) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };
        return (
            (byte)Math.Clamp((int)Math.Round((r1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((g1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((b1 + m) * 255.0), 0, 255));
    }

    public static bool TryEvaluateUtility(
        string input,
        out string title,
        out string detail,
        out string payload,
        out string badge,
        DateTimeOffset? nowOverride = null,
        Func<string>? guidFactory = null)
    {
        title = string.Empty;
        detail = string.Empty;
        payload = string.Empty;
        badge = "Util";
        if (string.IsNullOrWhiteSpace(input)) return false;

        string trimmed = input.Trim();
        string lower = trimmed.ToLowerInvariant();

        // 1. UUID / GUID generator
        if (lower is "uuid" or "guid" or "uuid upper" or "guid upper" or "uuid short" or "guid short")
        {
            string rawGuid = guidFactory is not null ? guidFactory() : Guid.NewGuid().ToString("D");
            if (lower.EndsWith("short", StringComparison.Ordinal))
            {
                string compact = rawGuid.Replace("-", string.Empty);
                payload = compact.Length >= 8 ? compact[..8] : compact;
                title = payload;
                detail = "Short UUID (8-char hex)";
            }
            else if (lower.EndsWith("upper", StringComparison.Ordinal))
            {
                payload = rawGuid.ToUpperInvariant();
                title = payload;
                detail = "Random UUID v4 (UPPERCASE)";
            }
            else
            {
                payload = rawGuid.ToLowerInvariant();
                title = payload;
                detail = "Random UUID v4";
            }
            badge = "UUID";
            return true;
        }

        // 2. Current Unix timestamp ("now", "unix", "epoch")
        if (lower is "now" or "unix" or "epoch")
        {
            var now = nowOverride ?? DateTimeOffset.UtcNow;
            long unixSec = now.ToUnixTimeSeconds();
            payload = unixSec.ToString(CultureInfo.InvariantCulture);
            title = payload;
            detail = $"Unix Epoch · {now.ToUniversalTime():yyyy-MM-dd HH:mm:ss} UTC";
            badge = "Epoch";
            return true;
        }

        // 3. Decode 10-digit (seconds) or 13-digit (milliseconds) Unix timestamp
        var tsMatch = UnixTimestampRegex().Match(trimmed);
        if (tsMatch.Success && long.TryParse(tsMatch.Groups["ts"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long rawTs))
        {
            try
            {
                bool isMs = tsMatch.Groups["ts"].Value.Length == 13;
                DateTimeOffset dto = isMs
                    ? DateTimeOffset.FromUnixTimeMilliseconds(rawTs)
                    : DateTimeOffset.FromUnixTimeSeconds(rawTs);
                string utcStr = dto.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
                title = utcStr;
                detail = $"{(isMs ? "Unix ms" : "Unix sec")} · ISO {dto.ToUniversalTime():O}";
                payload = dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
                badge = "Epoch";
                return true;
            }
            catch { return false; }
        }

        // 4. Base64 encode ("b64 <text>" / "base64 <text>")
        if (lower.StartsWith("b64 ", StringComparison.Ordinal) || lower.StartsWith("base64 ", StringComparison.Ordinal))
        {
            int sp = trimmed.IndexOf(' ');
            string rawText = sp >= 0 ? trimmed[(sp + 1)..] : string.Empty;
            if (rawText.Length == 0) return false;
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawText));
            title = encoded;
            detail = $"Base64 encoded ({rawText.Length} chars)";
            payload = encoded;
            badge = "Base64";
            return true;
        }

        // 5. Base64 decode ("unb64 <text>" / "b64d <text>")
        if (lower.StartsWith("unb64 ", StringComparison.Ordinal) || lower.StartsWith("b64d ", StringComparison.Ordinal))
        {
            int sp = trimmed.IndexOf(' ');
            string rawB64 = sp >= 0 ? trimmed[(sp + 1)..].Trim() : string.Empty;
            if (rawB64.Length == 0) return false;
            try
            {
                byte[] bytes = Convert.FromBase64String(rawB64);
                string decoded = Encoding.UTF8.GetString(bytes);
                title = decoded;
                detail = $"Base64 decoded ({bytes.Length} bytes)";
                payload = decoded;
                badge = "Base64";
                return true;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    public static bool TryExtractSwatchColors(
        PaletteItem item,
        out (byte R, byte G, byte B) primary,
        out (byte R, byte G, byte B)? secondary)
    {
        primary = (0, 0, 0);
        secondary = null;
        if (item is null) return false;

        if (string.Equals(item.Badge, "WCAG", StringComparison.OrdinalIgnoreCase))
        {
            var matches = HexExtractRegex().Matches(item.Subtitle ?? string.Empty);
            if (matches.Count >= 2 &&
                TryParseColor("#" + matches[0].Groups["hex"].Value, out byte r1, out byte g1, out byte b1) &&
                TryParseColor("#" + matches[1].Groups["hex"].Value, out byte r2, out byte g2, out byte b2))
            {
                primary = (r1, g1, b1);
                secondary = (r2, g2, b2);
                return true;
            }
            return false;
        }

        if (string.Equals(item.Badge, "Color", StringComparison.OrdinalIgnoreCase))
        {
            string searchSpace = $"{item.Payload} {item.Title} {item.Subtitle}";
            var m = HexExtractRegex().Match(searchSpace);
            if (m.Success && TryParseColor("#" + m.Groups["hex"].Value, out byte r, out byte g, out byte b))
            {
                primary = (r, g, b);
                return true;
            }
        }

        return false;
    }

    public static string ShortenAudioDeviceName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "Output device";
        string trimmed = rawName.Trim();

        int open = trimmed.IndexOf('(');
        int close = trimmed.LastIndexOf(')');
        if (open > 0 && close > open)
        {
            string prefix = trimmed[..open].Trim();
            string inside = trimmed[(open + 1)..close].Trim();
            inside = inside.Replace("(R)", string.Empty, StringComparison.OrdinalIgnoreCase)
                           .Replace("High Definition Audio", "HD Audio", StringComparison.OrdinalIgnoreCase)
                           .Replace("Hands-Free AG Audio", "Hands-Free", StringComparison.OrdinalIgnoreCase)
                           .Trim();

            if (prefix.Equals("Headphones", StringComparison.OrdinalIgnoreCase) ||
                prefix.Equals("Headset", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(inside)) trimmed = inside;
            }
            else if (!string.IsNullOrWhiteSpace(inside))
            {
                trimmed = $"{prefix} · {inside}";
            }
        }

        return trimmed.Length > 26 ? trimmed[..25].TrimEnd() + "…" : trimmed;
    }

    public static bool MatchesClipboardQuery(string previewText, string fullContent, string kind, bool isPinned, string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery)) return true;
        string q = rawQuery.Trim();
        if (q.Equals("pinned", StringComparison.OrdinalIgnoreCase) || q.Equals("pin", StringComparison.OrdinalIgnoreCase))
        {
            return isPinned;
        }
        return (previewText?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (fullContent?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (kind?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    public static bool TryEvaluateMathOrUnit(string input, out string formattedResult, out string detail)
    {
        formattedResult = string.Empty;
        detail = string.Empty;
        if (string.IsNullOrWhiteSpace(input)) return false;

        // 1. Hex literal -> Decimal (e.g. "0xFF" -> "255")
        var hexMatch = HexLiteralRegex().Match(input);
        if (hexMatch.Success &&
            long.TryParse(hexMatch.Groups["hex"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hexVal))
        {
            formattedResult = hexVal.ToString("N0", CultureInfo.InvariantCulture);
            detail = $"0x{hexMatch.Groups["hex"].Value.ToUpperInvariant()} in decimal";
            return true;
        }

        // 2. Percentage of (e.g. "15% of 240" -> "36")
        var pctMatch = PercentOfRegex().Match(input);
        if (pctMatch.Success &&
            double.TryParse(pctMatch.Groups["pct"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct) &&
            double.TryParse(pctMatch.Groups["base"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double baseVal))
        {
            double val = (pct / 100.0) * baseVal;
            formattedResult = FormatNumber(val);
            detail = $"{pct}% of {baseVal}";
            return true;
        }

        // 3. Unit conversions (e.g. "72f to c", "100km to mi")
        var unitMatch = UnitConversionRegex().Match(input);
        if (unitMatch.Success &&
            double.TryParse(unitMatch.Groups["val"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double uVal))
        {
            string from = NormalizeUnit(unitMatch.Groups["from"].Value);
            string to = NormalizeUnit(unitMatch.Groups["to"].Value);
            if (TryConvertUnit(uVal, from, to, out double converted, out string outUnit))
            {
                formattedResult = $"{FormatNumber(converted)} {outUnit}";
                detail = $"{FormatNumber(uVal)} {from} → {outUnit}";
                return true;
            }
        }

        // 4. Arithmetic expression (must contain at least one operator or start with '=')
        string expr = input.Trim();
        bool explicitEq = expr.StartsWith('=');
        if (explicitEq) expr = expr[1..].Trim();
        if (string.IsNullOrEmpty(expr)) return false;

        // Allow thousands-separator commas inside arithmetic expressions (e.g. "1,200 * 1.15")
        string cleanedExpr = expr.Replace(",", string.Empty);

        bool hasOperator = cleanedExpr.IndexOfAny(['+', '-', '*', '/', '^', '%']) >= 0;
        if (!explicitEq && !hasOperator) return false;

        // Reject expressions with letters (so normal words like "wi-fi" don't evaluate)
        foreach (char c in cleanedExpr)
        {
            if (!(char.IsDigit(c) || c is '.' or '+' or '-' or '*' or '/' or '^' or '%' or '(' or ')' or ' '))
            {
                return false;
            }
        }

        expr = cleanedExpr;

        var parser = new ExprParser(expr);
        if (parser.TryParse(out double result) && !double.IsNaN(result) && !double.IsInfinity(result))
        {
            formattedResult = FormatNumber(result);
            detail = expr;
            return true;
        }

        return false;
    }

    private static string NormalizeUnit(string raw)
    {
        return raw.Trim().TrimStart('°').ToLowerInvariant() switch
        {
            "mile" or "miles" => "mi",
            "feet" => "ft",
            "inches" => "in",
            "lb" or "lbs" or "pound" or "pounds" => "lb",
            var u => u
        };
    }

    private static bool TryConvertUnit(double val, string from, string to, out double converted, out string outLabel)
    {
        converted = 0;
        outLabel = to;
        if (from == to) return false;

        switch ((from, to))
        {
            case ("f", "c"): converted = (val - 32.0) * 5.0 / 9.0; outLabel = "°C"; return true;
            case ("c", "f"): converted = (val * 9.0 / 5.0) + 32.0; outLabel = "°F"; return true;
            case ("km", "mi"): converted = val * 0.621371; outLabel = "mi"; return true;
            case ("mi", "km"): converted = val * 1.609344; outLabel = "km"; return true;
            case ("m", "ft"): converted = val * 3.28084; outLabel = "ft"; return true;
            case ("ft", "m"): converted = val * 0.3048; outLabel = "m"; return true;
            case ("cm", "in"): converted = val / 2.54; outLabel = "in"; return true;
            case ("in", "cm"): converted = val * 2.54; outLabel = "cm"; return true;
            case ("kg", "lb"): converted = val * 2.20462262; outLabel = "lb"; return true;
            case ("lb", "kg"): converted = val * 0.45359237; outLabel = "kg"; return true;
            case ("gb", "mb"): converted = val * 1024.0; outLabel = "MB"; return true;
            case ("mb", "gb"): converted = val / 1024.0; outLabel = "GB"; return true;
            default: return false;
        }
    }

    private static string FormatNumber(double value)
    {
        if (Math.Abs(value - Math.Round(value)) < 1e-9 && Math.Abs(value) < 1e15)
        {
            return Math.Round(value).ToString("N0", CultureInfo.InvariantCulture);
        }
        return Math.Round(value, 4).ToString("0.####", CultureInfo.InvariantCulture);
    }

    private ref struct ExprParser(string text)
    {
        private readonly string _text = text;
        private int _pos = 0;

        public bool TryParse(out double value)
        {
            value = 0;
            if (!TryParseAddSub(out value)) return false;
            SkipWhitespace();
            return _pos == _text.Length;
        }

        private bool TryParseAddSub(out double value)
        {
            if (!TryParseMulDiv(out value)) return false;
            while (true)
            {
                SkipWhitespace();
                if (_pos < _text.Length && (_text[_pos] == '+' || _text[_pos] == '-'))
                {
                    char op = _text[_pos++];
                    if (!TryParseMulDiv(out double rhs)) return false;
                    value = op == '+' ? value + rhs : value - rhs;
                }
                else break;
            }
            return true;
        }

        private bool TryParseMulDiv(out double value)
        {
            if (!TryParsePower(out value)) return false;
            while (true)
            {
                SkipWhitespace();
                if (_pos < _text.Length && (_text[_pos] == '*' || _text[_pos] == '/' || _text[_pos] == '%'))
                {
                    char op = _text[_pos++];
                    if (!TryParsePower(out double rhs)) return false;
                    if ((op == '/' || op == '%') && Math.Abs(rhs) < 1e-12) return false;
                    value = op switch
                    {
                        '*' => value * rhs,
                        '/' => value / rhs,
                        _ => value % rhs
                    };
                }
                else break;
            }
            return true;
        }

        private bool TryParsePower(out double value)
        {
            if (!TryParseUnary(out value)) return false;
            SkipWhitespace();
            if (_pos < _text.Length && _text[_pos] == '^')
            {
                _pos++;
                if (!TryParsePower(out double exp)) return false;
                value = Math.Pow(value, exp);
            }
            return true;
        }

        private bool TryParseUnary(out double value)
        {
            SkipWhitespace();
            if (_pos < _text.Length && _text[_pos] == '-')
            {
                _pos++;
                if (!TryParseUnary(out double inner)) { value = 0; return false; }
                value = -inner;
                return true;
            }
            if (_pos < _text.Length && _text[_pos] == '+')
            {
                _pos++;
                return TryParseUnary(out value);
            }
            return TryParsePrimary(out value);
        }

        private bool TryParsePrimary(out double value)
        {
            SkipWhitespace();
            value = 0;
            if (_pos >= _text.Length) return false;

            if (_text[_pos] == '(')
            {
                _pos++;
                if (!TryParseAddSub(out value)) return false;
                SkipWhitespace();
                if (_pos >= _text.Length || _text[_pos] != ')') return false;
                _pos++;
                return true;
            }

            int start = _pos;
            bool seenDot = false;
            while (_pos < _text.Length)
            {
                char c = _text[_pos];
                if (char.IsDigit(c))
                {
                    _pos++;
                }
                else if (c == '.' && !seenDot)
                {
                    seenDot = true;
                    _pos++;
                }
                else break;
            }

            if (_pos == start) return false;
            return double.TryParse(_text.AsSpan(start, _pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private void SkipWhitespace()
        {
            while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos])) _pos++;
        }
    }
}
