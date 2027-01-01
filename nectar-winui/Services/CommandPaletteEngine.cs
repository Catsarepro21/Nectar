using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    [GeneratedRegex(@"^\s*(?:=\s*)?(?<val>-?\d+(?:\.\d+)?)\s*(?<from>°?f|°?c|km/h|mph|m/s|kn|knots?|km|mi|miles?|m|ft|feet|cm|in|inches|kg|lbs?|pounds?|gbps|mbps|kbps|bps|gb/s|mb/s|kb/s|b/s|tib|gib|mib|kib|gb|mb|px|rem|em|pt|secs?|seconds?|mins?|minutes?|hrs?|hours?|days?)\s+(?:to|in)\s+(?<to>°?f|°?c|km/h|mph|m/s|kn|knots?|km|mi|miles?|m|ft|feet|cm|in|inches|kg|lbs?|pounds?|gbps|mbps|kbps|bps|gb/s|mb/s|kb/s|b/s|tib|gib|mib|kib|gb|mb|px|rem|em|pt|timespan|hms)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnitConversionRegex();

    [GeneratedRegex(@"^\s*(?:=\s*)?(?<num>0x[0-9a-fA-F_]+|0b[01_]+|0o[0-7_]+|-?\d+)\s+(?:to|in)\s+(?<base>bin|binary|oct|octal|dec|decimal|hex|hexadecimal)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BaseConvertRegex();

    [GeneratedRegex(@"^\s*0b(?<bin>[01_]{1,64})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BinaryLiteralRegex();

    [GeneratedRegex(@"^\s*0o(?<oct>[0-7_]{1,22})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OctalLiteralRegex();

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

    [GeneratedRegex(@"^\s*time\s+(?:in\s+)?(?<tz>[a-zA-Z0-9_/+ -]+)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WorldClockNowRegex();

    [GeneratedRegex(@"^\s*(?<hour>\d{1,2})(?::(?<min>\d{2}))?\s*(?<ampm>am|pm)?\s+(?<from>[a-zA-Z0-9_/+]+)\s+(?:to|in)\s+(?<to>[a-zA-Z0-9_/+]+)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WorldClockConvertRegex();

    [GeneratedRegex(@"^\s*days\s+(?<dir>until|since)\s+(?<date>\d{4}-\d{2}-\d{2})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DaysUntilSinceRegex();

    [GeneratedRegex(@"^\s*(?<base>today|\d{4}-\d{2}-\d{2})\s*(?<op>[+-])\s*(?<n>\d+)\s*(?<unit>d|day|days|w|week|weeks|m|mo|month|months|y|yr|year|years)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DateOffsetRegex();

    [GeneratedRegex(@"^\s*(?:=\s*)?(?<pct>\d+(?:\.\d+)?)\s*%\s+off\s+(?<base>\d+(?:\.\d+)?)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DiscountOffRegex();

    [GeneratedRegex(@"^\s*(?:=\s*)?(?<pct>\d+(?:\.\d+)?)\s*%\s+tip\s+(?:on\s+)?(?<base>\d+(?:\.\d+)?)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TipOnRegex();

    [GeneratedRegex(@"^\s*(?<w>\d{1,6})\s*[x×:]\s*(?<h>\d{1,6})\s+(?:ratio|aspect)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AspectRatioRegex();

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

        // 00. Explicit Web Quick-Search Bangs (g, gh, yt, mdn, wiki, npm, nuget)
        if (TryEvaluateWebBang(query, out string bangTitle, out string bangDetail, out string bangPayload, out string bangBadge))
        {
            results.Add(new PaletteItem(
                Id: "web:bang",
                Title: bangTitle,
                Subtitle: $"{bangDetail} · Press Enter to open",
                Glyph: "\uE774",
                Kind: PaletteItemKind.Action,
                Badge: bangBadge,
                Payload: bangPayload));
            return results;
        }

        // 00b. Special prefix "clip " narrows directly to clipboard history (never hijacked by evaluators)
        bool clipOnly = query.StartsWith("clip ", StringComparison.OrdinalIgnoreCase);
        string effectiveQuery = clipOnly ? query[5..].Trim() : query;

        if (!clipOnly)
        {
            // 0. Live Color Converter & WCAG Contrast Ratio evaluator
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

            // 0c. Hash evaluator (SHA-256 / MD5)
            if (TryEvaluateHash(query, out string hashTitle, out string hashDetail, out string hashPayload, out string hashBadge))
            {
                results.Add(new PaletteItem(
                    Id: "hash:result",
                    Title: hashTitle,
                    Subtitle: $"{hashDetail} · Press Enter to copy",
                    Glyph: "\uE8D7",
                    Kind: PaletteItemKind.Calculator,
                    Badge: hashBadge,
                    Payload: hashPayload));
            }

            // 0d. URL Encode / Decode
            if (TryEvaluateUrlCodec(query, out string urlTitle, out string urlDetail, out string urlPayload, out string urlBadge))
            {
                results.Add(new PaletteItem(
                    Id: "urlcodec:result",
                    Title: urlTitle,
                    Subtitle: $"{urlDetail} · Press Enter to copy",
                    Glyph: "\uE71B",
                    Kind: PaletteItemKind.Calculator,
                    Badge: urlBadge,
                    Payload: urlPayload));
            }

            // 0e. World Clock / Timezone Conversion
            if (TryEvaluateWorldClock(query, out string tzTitle, out string tzDetail, out string tzPayload, out string tzBadge))
            {
                results.Add(new PaletteItem(
                    Id: "time:result",
                    Title: tzTitle,
                    Subtitle: $"{tzDetail} · Press Enter to copy",
                    Glyph: "\uE916",
                    Kind: PaletteItemKind.Calculator,
                    Badge: tzBadge,
                    Payload: tzPayload));
            }

            // 0f. Date Math (days until/since, today +/- N days/weeks/months/years)
            if (TryEvaluateDateMath(query, out string dateTitle, out string dateDetail, out string datePayload, out string dateBadge))
            {
                results.Add(new PaletteItem(
                    Id: "date:result",
                    Title: dateTitle,
                    Subtitle: $"{dateDetail} · Press Enter to copy",
                    Glyph: "\uE787",
                    Kind: PaletteItemKind.Calculator,
                    Badge: dateBadge,
                    Payload: datePayload));
            }

            // 0f2. Offline JSON Formatter / Validator & JWT Payload Decoder
            if (TryEvaluateJsonOrJwt(query, out string jTitle, out string jDetail, out string jPayload, out string jBadge))
            {
                results.Add(new PaletteItem(
                    Id: "jsonjwt:result",
                    Title: jTitle,
                    Subtitle: $"{jDetail} · Press Enter to copy",
                    Glyph: "\uE943",
                    Kind: PaletteItemKind.Calculator,
                    Badge: jBadge,
                    Payload: jPayload));
            }

            // 0f2b. Windows HRESULT / NTSTATUS Hex Error Decoder (e.g. 0x80070005, 0xC0000005)
            if (TryEvaluateWindowsErrorCode(query, out string errTitle, out string errDetail, out string errPayload, out string errBadge))
            {
                results.Add(new PaletteItem(
                    Id: "winerr:result",
                    Title: errTitle,
                    Subtitle: $"{errDetail} · Press Enter to copy",
                    Glyph: "",
                    Kind: PaletteItemKind.Calculator,
                    Badge: errBadge,
                    Payload: errPayload));
            }

            // 0f3. Number Base Converter (0xFF to bin, 0b1010 to dec, 255 to hex, 0o755 to dec)
            if (TryEvaluateBaseConvert(query, out string bTitle, out string bDetail, out string bPayload, out string bBadge))
            {
                results.Add(new PaletteItem(
                    Id: "base:result",
                    Title: bTitle,
                    Subtitle: $"{bDetail} · Press Enter to copy",
                    Glyph: "\uE8EF",
                    Kind: PaletteItemKind.Calculator,
                    Badge: bBadge,
                    Payload: bPayload));
            }

            // 0f4. Text Case Converter & String Inspector
            if (TryEvaluateTextTransform(query, out string tTitle, out string tDetail, out string tPayload, out string tBadge))
            {
                results.Add(new PaletteItem(
                    Id: "text:result",
                    Title: tTitle,
                    Subtitle: $"{tDetail} · Press Enter to copy",
                    Glyph: "\uE8D2",
                    Kind: PaletteItemKind.Calculator,
                    Badge: tBadge,
                    Payload: tPayload));
            }

            // 0f5. CSPRNG Password / PIN / Token Generator
            if (TryEvaluateSecretGen(query, out string sTitle, out string sDetail, out string sPayload, out string sBadge))
            {
                results.Add(new PaletteItem(
                    Id: "secret:result",
                    Title: sTitle,
                    Subtitle: $"{sDetail} · Press Enter to copy",
                    Glyph: "\uE72E",
                    Kind: PaletteItemKind.Calculator,
                    Badge: sBadge,
                    Payload: sPayload));
            }

            // 0g. Discount / Tip Math & Aspect Ratio
            if (TryEvaluateFinanceOrRatio(query, out string finTitle, out string finDetail, out string finPayload, out string finBadge))
            {
                results.Add(new PaletteItem(
                    Id: "fin:result",
                    Title: finTitle,
                    Subtitle: $"{finDetail} · Press Enter to copy",
                    Glyph: "\uE8EF",
                    Kind: PaletteItemKind.Calculator,
                    Badge: finBadge,
                    Payload: finPayload));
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
        }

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
                score = ScoreItem(effectiveQuery, item);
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

    public static int ScoreItem(string query, PaletteItem item)
        => Math.Max(ScoreMatch(query, item.Title, item.Subtitle), ActionGuide.AliasScore(query, item));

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

    private static readonly Dictionary<string, (string Label, string WindowsId, string IanaId)> TimeZoneAliases =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["utc"] = ("UTC", "UTC", "Etc/UTC"),
            ["gmt"] = ("GMT", "UTC", "Etc/UTC"),
            ["est"] = ("New York", "Eastern Standard Time", "America/New_York"),
            ["edt"] = ("New York", "Eastern Standard Time", "America/New_York"),
            ["ny"] = ("New York", "Eastern Standard Time", "America/New_York"),
            ["nyc"] = ("New York", "Eastern Standard Time", "America/New_York"),
            ["new york"] = ("New York", "Eastern Standard Time", "America/New_York"),
            ["cst"] = ("Chicago", "Central Standard Time", "America/Chicago"),
            ["cdt"] = ("Chicago", "Central Standard Time", "America/Chicago"),
            ["chicago"] = ("Chicago", "Central Standard Time", "America/Chicago"),
            ["mst"] = ("Denver", "Mountain Standard Time", "America/Denver"),
            ["mdt"] = ("Denver", "Mountain Standard Time", "America/Denver"),
            ["denver"] = ("Denver", "Mountain Standard Time", "America/Denver"),
            ["pst"] = ("Los Angeles", "Pacific Standard Time", "America/Los_Angeles"),
            ["pdt"] = ("Los Angeles", "Pacific Standard Time", "America/Los_Angeles"),
            ["la"] = ("Los Angeles", "Pacific Standard Time", "America/Los_Angeles"),
            ["sf"] = ("San Francisco", "Pacific Standard Time", "America/Los_Angeles"),
            ["los angeles"] = ("Los Angeles", "Pacific Standard Time", "America/Los_Angeles"),
            ["seattle"] = ("Seattle", "Pacific Standard Time", "America/Los_Angeles"),
            ["london"] = ("London", "GMT Standard Time", "Europe/London"),
            ["uk"] = ("London", "GMT Standard Time", "Europe/London"),
            ["bst"] = ("London", "GMT Standard Time", "Europe/London"),
            ["paris"] = ("Paris", "Central European Standard Time", "Europe/Paris"),
            ["berlin"] = ("Berlin", "Central European Standard Time", "Europe/Berlin"),
            ["cet"] = ("Central Europe", "Central European Standard Time", "Europe/Paris"),
            ["cest"] = ("Central Europe", "Central European Standard Time", "Europe/Paris"),
            ["amman"] = ("Amman", "Jordan Standard Time", "Asia/Amman"),
            ["jordan"] = ("Amman", "Jordan Standard Time", "Asia/Amman"),
            ["dubai"] = ("Dubai", "Arabian Standard Time", "Asia/Dubai"),
            ["gst"] = ("Dubai", "Arabian Standard Time", "Asia/Dubai"),
            ["ist"] = ("India", "India Standard Time", "Asia/Kolkata"),
            ["india"] = ("India", "India Standard Time", "Asia/Kolkata"),
            ["tokyo"] = ("Tokyo", "Tokyo Standard Time", "Asia/Tokyo"),
            ["jst"] = ("Tokyo", "Tokyo Standard Time", "Asia/Tokyo"),
            ["japan"] = ("Tokyo", "Tokyo Standard Time", "Asia/Tokyo"),
            ["seoul"] = ("Seoul", "Korea Standard Time", "Asia/Seoul"),
            ["kst"] = ("Seoul", "Korea Standard Time", "Asia/Seoul"),
            ["sydney"] = ("Sydney", "AUS Eastern Standard Time", "Australia/Sydney"),
            ["aest"] = ("Sydney", "AUS Eastern Standard Time", "Australia/Sydney"),
            ["singapore"] = ("Singapore", "Singapore Standard Time", "Asia/Singapore"),
            ["sgt"] = ("Singapore", "Singapore Standard Time", "Asia/Singapore")
        };

    public static bool TryEvaluateWebBang(
        string input,
        out string title,
        out string detail,
        out string urlPayload,
        out string badge)
    {
        title = detail = urlPayload = badge = string.Empty;
        if (string.IsNullOrWhiteSpace(input)) return false;

        string trimmed = input.Trim();
        int sp = trimmed.IndexOf(' ');
        if (sp <= 0 || sp >= trimmed.Length - 1) return false;

        string prefix = trimmed[..sp].ToLowerInvariant();
        string term = trimmed[(sp + 1)..].Trim();
        if (string.IsNullOrEmpty(term)) return false;

        string esc = Uri.EscapeDataString(term);
        (string engine, string url)? match = prefix switch
        {
            "g" => ("Google", $"https://www.google.com/search?q={esc}"),
            "yt" => ("YouTube", $"https://www.youtube.com/results?search_query={esc}"),
            "mdn" => ("MDN", $"https://developer.mozilla.org/en-US/search?q={esc}"),
            "wiki" => ("Wikipedia", $"https://en.wikipedia.org/wiki/Special:Search?search={esc}"),
            "npm" => ("npm", $"https://www.npmjs.com/search?q={esc}"),
            "nuget" => ("NuGet", $"https://www.nuget.org/packages?q={esc}"),
            "winget" => ("WinGet", $"https://winget.run/search?query={esc}"),
            _ => null
        };

        if (match is null) return false;
        title = $"Search {match.Value.engine} for \"{term}\"";
        detail = match.Value.url;
        urlPayload = $"url:{match.Value.url}";
        badge = match.Value.engine;
        return true;
    }

    public static bool TryEvaluateUrlCodec(
        string input,
        out string title,
        out string detail,
        out string payload,
        out string badge)
    {
        title = detail = payload = string.Empty;
        badge = "URL";
        if (string.IsNullOrWhiteSpace(input)) return false;

        string trimmed = input.Trim();
        string lower = trimmed.ToLowerInvariant();

        if (lower.StartsWith("url ", StringComparison.Ordinal))
        {
            string raw = trimmed[4..];
            if (raw.Length == 0) return false;
            string encoded = Uri.EscapeDataString(raw);
            title = encoded;
            detail = $"URL encoded ({raw.Length} chars)";
            payload = encoded;
            return true;
        }

        if (lower.StartsWith("unurl ", StringComparison.Ordinal) || lower.StartsWith("urld ", StringComparison.Ordinal))
        {
            int sp = trimmed.IndexOf(' ');
            string raw = sp >= 0 ? trimmed[(sp + 1)..] : string.Empty;
            if (raw.Length == 0) return false;
            string decoded = Uri.UnescapeDataString(raw);
            title = decoded;
            detail = "URL decoded";
            payload = decoded;
            return true;
        }

        return false;
    }

    public static bool TryEvaluateHash(
        string input,
        out string title,
        out string detail,
        out string payload,
        out string badge)
    {
        title = detail = payload = badge = string.Empty;
        if (string.IsNullOrWhiteSpace(input)) return false;

        string trimmed = input.Trim();
        string lower = trimmed.ToLowerInvariant();

        if (lower.StartsWith("sha256 ", StringComparison.Ordinal))
        {
            string raw = trimmed[7..];
            if (raw.Length == 0) return false;
            string hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
            title = hex;
            detail = "SHA-256 hex (64 chars)";
            payload = hex;
            badge = "SHA256";
            return true;
        }

        if (lower.StartsWith("sha1 ", StringComparison.Ordinal))
        {
            string raw = trimmed[5..];
            if (raw.Length == 0) return false;
            string hex = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
            title = hex;
            detail = "SHA-1 hex (40 chars)";
            payload = hex;
            badge = "SHA1";
            return true;
        }

        if (lower.StartsWith("sha512 ", StringComparison.Ordinal))
        {
            string raw = trimmed[7..];
            if (raw.Length == 0) return false;
            string hex = Convert.ToHexString(SHA512.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
            title = hex;
            detail = "SHA-512 hex (128 chars)";
            payload = hex;
            badge = "SHA512";
            return true;
        }

        if (lower.StartsWith("md5 ", StringComparison.Ordinal))
        {
            string raw = trimmed[4..];
            if (raw.Length == 0) return false;
            string hex = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
            title = hex;
            detail = "MD5 hex (32 chars)";
            payload = hex;
            badge = "MD5";
            return true;
        }

        return false;
    }

    private static bool TryResolveTimeZone(string alias, out TimeZoneInfo tz, out string label)
    {
        tz = TimeZoneInfo.Utc;
        label = alias.Trim();
        if (string.IsNullOrWhiteSpace(alias)) return false;

        string key = alias.Trim();
        if (TimeZoneAliases.TryGetValue(key, out var entry))
        {
            label = entry.Label;
            if (TimeZoneInfo.TryFindSystemTimeZoneById(entry.WindowsId, out var winTz)) { tz = winTz; return true; }
            if (TimeZoneInfo.TryFindSystemTimeZoneById(entry.IanaId, out var ianaTz)) { tz = ianaTz; return true; }
            return false;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(key, out var direct))
        {
            tz = direct;
            label = direct.Id;
            return true;
        }

        return false;
    }

    public static bool TryEvaluateWorldClock(
        string input,
        out string title,
        out string detail,
        out string payload,
        out string badge,
        DateTimeOffset? nowOverride = null)
    {
        title = detail = payload = string.Empty;
        badge = "Time";
        if (string.IsNullOrWhiteSpace(input)) return false;

        var utcNow = (nowOverride ?? DateTimeOffset.UtcNow).ToUniversalTime();

        var nowMatch = WorldClockNowRegex().Match(input);
        if (nowMatch.Success && TryResolveTimeZone(nowMatch.Groups["tz"].Value, out var targetTz, out string label))
        {
            var converted = TimeZoneInfo.ConvertTime(utcNow, targetTz);
            string offsetStr = FormatUtcOffset(converted.Offset);
            title = converted.ToString("HH:mm · ddd, MMM d", CultureInfo.InvariantCulture);
            detail = $"{label} ({offsetStr})";
            payload = converted.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            return true;
        }

        var convMatch = WorldClockConvertRegex().Match(input);
        if (convMatch.Success &&
            int.TryParse(convMatch.Groups["hour"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hour) &&
            TryResolveTimeZone(convMatch.Groups["from"].Value, out var fromTz, out string fromLabel) &&
            TryResolveTimeZone(convMatch.Groups["to"].Value, out var toTz, out string toLabel))
        {
            int minute = convMatch.Groups["min"].Success &&
                         int.TryParse(convMatch.Groups["min"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int m)
                ? m
                : 0;
            string ampm = convMatch.Groups["ampm"].Value.ToLowerInvariant();
            if (minute is < 0 or > 59) return false;

            if (!string.IsNullOrEmpty(ampm))
            {
                if (hour is < 1 or > 12) return false;
                if (ampm == "pm" && hour < 12) hour += 12;
                if (ampm == "am" && hour == 12) hour = 0;
            }
            else if (hour is < 0 or > 23)
            {
                return false;
            }

            var fromToday = TimeZoneInfo.ConvertTime(utcNow, fromTz);
            var localDt = new DateTime(fromToday.Year, fromToday.Month, fromToday.Day, hour, minute, 0, DateTimeKind.Unspecified);
            var srcDto = new DateTimeOffset(localDt, fromTz.GetUtcOffset(localDt));
            var dstDto = TimeZoneInfo.ConvertTime(srcDto, toTz);

            int dayDelta = (dstDto.Date - srcDto.Date).Days;
            string daySuffix = dayDelta > 0 ? $" (+{dayDelta}d)" : dayDelta < 0 ? $" ({dayDelta}d)" : string.Empty;
            title = $"{dstDto.ToString("HH:mm", CultureInfo.InvariantCulture)} {toLabel}{daySuffix}";
            detail = $"{srcDto.ToString("HH:mm", CultureInfo.InvariantCulture)} {fromLabel} → {toLabel} ({FormatUtcOffset(dstDto.Offset)})";
            payload = dstDto.ToString("HH:mm", CultureInfo.InvariantCulture);
            return true;
        }

        return false;
    }

    private static string FormatUtcOffset(TimeSpan offset)
    {
        string sign = offset < TimeSpan.Zero ? "-" : "+";
        var abs = offset.Duration();
        return $"UTC{sign}{abs.Hours:00}:{abs.Minutes:00}";
    }

    public static bool TryEvaluateDateMath(
        string input,
        out string title,
        out string detail,
        out string payload,
        out string badge,
        DateTimeOffset? nowOverride = null)
    {
        title = detail = payload = string.Empty;
        badge = "Date";
        if (string.IsNullOrWhiteSpace(input)) return false;

        var today = DateOnly.FromDateTime((nowOverride ?? DateTimeOffset.Now).Date);

        var duMatch = DaysUntilSinceRegex().Match(input);
        if (duMatch.Success && DateOnly.TryParseExact(duMatch.Groups["date"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var targetDate))
        {
            bool isUntil = duMatch.Groups["dir"].Value.Equals("until", StringComparison.OrdinalIgnoreCase);
            int days = isUntil ? (targetDate.DayNumber - today.DayNumber) : (today.DayNumber - targetDate.DayNumber);
            string unit = Math.Abs(days) == 1 ? "day" : "days";
            title = $"{days} {unit}";
            detail = isUntil
                ? $"{today:yyyy-MM-dd} → {targetDate:yyyy-MM-dd} ({targetDate.DayOfWeek})"
                : $"{targetDate:yyyy-MM-dd} ({targetDate.DayOfWeek}) → {today:yyyy-MM-dd}";
            payload = days.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        var offMatch = DateOffsetRegex().Match(input);
        if (offMatch.Success && int.TryParse(offMatch.Groups["n"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
        {
            if (n < 0 || n > 36500) return false;
            string baseStr = offMatch.Groups["base"].Value;
            DateOnly startDate;
            if (baseStr.Equals("today", StringComparison.OrdinalIgnoreCase))
            {
                startDate = today;
            }
            else if (!DateOnly.TryParseExact(baseStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out startDate))
            {
                return false;
            }

            int sign = offMatch.Groups["op"].Value == "-" ? -1 : 1;
            string unit = offMatch.Groups["unit"].Value.ToLowerInvariant();
            try
            {
                DateOnly result = unit switch
                {
                    "d" or "day" or "days" => startDate.AddDays(sign * n),
                    "w" or "week" or "weeks" => startDate.AddDays(sign * n * 7),
                    "m" or "mo" or "month" or "months" => startDate.AddMonths(sign * n),
                    "y" or "yr" or "year" or "years" => startDate.AddYears(sign * n),
                    _ => startDate
                };
                title = $"{result:yyyy-MM-dd} ({result.DayOfWeek})";
                detail = $"{startDate:yyyy-MM-dd} {(sign > 0 ? "+" : "-")} {n} {unit}";
                payload = result.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    public static bool TryEvaluateBaseConvert(
        string input,
        out string title,
        out string detail,
        out string payload,
        out string badge)
    {
        title = detail = payload = string.Empty;
        badge = "Base";
        if (string.IsNullOrWhiteSpace(input)) return false;

        var m = BaseConvertRegex().Match(input);
        if (m.Success)
        {
            string rawNum = m.Groups["num"].Value.Replace("_", string.Empty);
            string target = m.Groups["base"].Value.ToLowerInvariant();
            long value;
            string srcLabel;
            if (rawNum.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (!long.TryParse(rawNum[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)) return false;
                srcLabel = "HEX";
            }
            else if (rawNum.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
            {
                try { value = Convert.ToInt64(rawNum[2..], 2); } catch { return false; }
                srcLabel = "BIN";
            }
            else if (rawNum.StartsWith("0o", StringComparison.OrdinalIgnoreCase))
            {
                try { value = Convert.ToInt64(rawNum[2..], 8); } catch { return false; }
                srcLabel = "OCT";
            }
            else
            {
                if (!long.TryParse(rawNum, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return false;
                srcLabel = "DEC";
            }

            (string outStr, string dstLabel) = target switch
            {
                "bin" or "binary" => ("0b" + Convert.ToString(value, 2), "BIN"),
                "oct" or "octal" => ("0o" + Convert.ToString(value, 8), "OCT"),
                "hex" or "hexadecimal" => ("0x" + value.ToString("X", CultureInfo.InvariantCulture), "HEX"),
                _ => (value.ToString("N0", CultureInfo.InvariantCulture), "DEC")
            };
            title = outStr;
            detail = $"{rawNum} ({srcLabel}) → {dstLabel}";
            payload = target is "dec" or "decimal" ? value.ToString(CultureInfo.InvariantCulture) : outStr;
            return true;
        }

        var bm = BinaryLiteralRegex().Match(input);
        if (bm.Success)
        {
            string bits = bm.Groups["bin"].Value.Replace("_", string.Empty);
            try
            {
                long val = Convert.ToInt64(bits, 2);
                title = val.ToString("N0", CultureInfo.InvariantCulture);
                detail = $"0b{bits} in decimal (0x{val:X})";
                payload = val.ToString(CultureInfo.InvariantCulture);
                return true;
            }
            catch { return false; }
        }

        var om = OctalLiteralRegex().Match(input);
        if (om.Success)
        {
            string oct = om.Groups["oct"].Value.Replace("_", string.Empty);
            try
            {
                long val = Convert.ToInt64(oct, 8);
                title = val.ToString("N0", CultureInfo.InvariantCulture);
                detail = $"0o{oct} in decimal (0x{val:X})";
                payload = val.ToString(CultureInfo.InvariantCulture);
                return true;
            }
            catch { return false; }
        }

        return false;
    }

    public static bool TryEvaluateJsonOrJwt(
        string input,
        out string title,
        out string detail,
        out string payload,
        out string badge,
        DateTimeOffset? nowOverride = null)
    {
        title = detail = payload = badge = string.Empty;
        if (string.IsNullOrWhiteSpace(input)) return false;
        string trimmed = input.Trim();
        string lower = trimmed.ToLowerInvariant();

        // JSON format / minify / validate
        if (lower.StartsWith("json ", StringComparison.Ordinal) || lower.StartsWith("jsonmin ", StringComparison.Ordinal))
        {
            bool minify = lower.StartsWith("jsonmin ", StringComparison.Ordinal);
            string rawJson = trimmed[(minify ? 8 : 5)..].Trim();
            if (rawJson.Length == 0) return false;
            badge = "JSON";
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                string formatted = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = !minify });
                string compactPreview = JsonSerializer.Serialize(doc.RootElement);
                title = compactPreview.Length > 72 ? compactPreview[..71] + "…" : compactPreview;
                detail = minify ? $"Valid JSON minified ({formatted.Length} chars)" : $"Valid JSON pretty-printed ({formatted.Length} chars)";
                payload = formatted;
                return true;
            }
            catch (JsonException ex)
            {
                long line = (ex.LineNumber ?? 0) + 1;
                long col = (ex.BytePositionInLine ?? 0) + 1;
                title = $"Invalid JSON (line {line}, col {col})";
                detail = ex.Message.Split('.')[0];
                payload = title;
                return true;
            }
        }

        // JWT decode ("jwt eyJ..." or auto-detect 3-part base64url token starting with eyJ)
        string? jwtCandidate = null;
        if (lower.StartsWith("jwt ", StringComparison.Ordinal))
        {
            jwtCandidate = trimmed[4..].Trim();
        }
        else if (trimmed.StartsWith("eyJ", StringComparison.Ordinal) && trimmed.Count(c => c == '.') == 2)
        {
            jwtCandidate = trimmed;
        }

        if (!string.IsNullOrEmpty(jwtCandidate))
        {
            string[] parts = jwtCandidate.Split('.');
            if (parts.Length < 2) return false;
            try
            {
                string headerJson = DecodeBase64UrlToUtf8(parts[0]);
                string payloadJson = DecodeBase64UrlToUtf8(parts[1]);
                using var hDoc = JsonDocument.Parse(headerJson);
                using var pDoc = JsonDocument.Parse(payloadJson);

                string alg = hDoc.RootElement.TryGetProperty("alg", out var algEl) ? algEl.ToString() : "?";
                string expNote = "no exp";
                if (pDoc.RootElement.TryGetProperty("exp", out var expEl) && expEl.TryGetInt64(out long expSec))
                {
                    var now = nowOverride ?? DateTimeOffset.UtcNow;
                    var expDt = DateTimeOffset.FromUnixTimeSeconds(expSec);
                    expNote = expDt < now ? $"EXPIRED {expDt:yyyy-MM-dd HH:mm}Z" : $"exp {expDt:yyyy-MM-dd HH:mm}Z";
                }

                string prettyPayload = JsonSerializer.Serialize(pDoc.RootElement, new JsonSerializerOptions { WriteIndented = true });
                title = $"JWT · alg={alg} · {expNote}";
                detail = "Unverified signature · payload decoded";
                payload = prettyPayload;
                badge = "JWT";
                return true;
            }
            catch { return false; }
        }

        return false;
    }

    private static string DecodeBase64UrlToUtf8(string segment)
    {
        string s = segment.Replace('-', '+').Replace('_', '/');
        int mod = s.Length % 4;
        if (mod == 2) s += "==";
        else if (mod == 3) s += "=";
        else if (mod == 1) throw new FormatException("Invalid base64url length");
        return Encoding.UTF8.GetString(Convert.FromBase64String(s));
    }

    public static bool TryEvaluateTextTransform(
        string input,
        out string title,
        out string detail,
        out string payload,
        out string badge)
    {
        title = detail = payload = string.Empty;
        badge = "Text";
        if (string.IsNullOrWhiteSpace(input)) return false;

        string trimmed = input.Trim();
        int sp = trimmed.IndexOf(' ');
        if (sp <= 0 || sp >= trimmed.Length - 1) return false;

        string cmd = trimmed[..sp].ToLowerInvariant();
        string text = trimmed[(sp + 1)..];
        if (string.IsNullOrEmpty(text)) return false;

        switch (cmd)
        {
            case "upper":
                payload = title = text.ToUpperInvariant();
                detail = $"Uppercase ({text.Length} chars)";
                return true;
            case "lower":
                payload = title = text.ToLowerInvariant();
                detail = $"Lowercase ({text.Length} chars)";
                return true;
            case "title":
                payload = title = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(text.ToLowerInvariant());
                detail = "Title Case";
                return true;
            case "snake":
                payload = title = string.Join("_", SplitWords(text)).ToLowerInvariant();
                detail = "snake_case";
                return true;
            case "kebab":
                payload = title = string.Join("-", SplitWords(text)).ToLowerInvariant();
                detail = "kebab-case";
                return true;
            case "slug":
                payload = title = Regex.Replace(string.Join("-", SplitWords(text)).ToLowerInvariant(), @"[^a-z0-9-]+", string.Empty).Trim('-');
                detail = "URL slug";
                return true;
            case "camel":
            {
                var words = SplitWords(text);
                if (words.Count == 0) return false;
                var sb = new StringBuilder(words[0].ToLowerInvariant());
                for (int i = 1; i < words.Count; i++)
                {
                    sb.Append(char.ToUpperInvariant(words[i][0]));
                    if (words[i].Length > 1) sb.Append(words[i][1..].ToLowerInvariant());
                }
                payload = title = sb.ToString();
                detail = "camelCase";
                return true;
            }
            case "pascal":
            {
                var words = SplitWords(text);
                if (words.Count == 0) return false;
                var sb = new StringBuilder();
                foreach (var w in words)
                {
                    sb.Append(char.ToUpperInvariant(w[0]));
                    if (w.Length > 1) sb.Append(w[1..].ToLowerInvariant());
                }
                payload = title = sb.ToString();
                detail = "PascalCase";
                return true;
            }
            case "wc" or "len" or "stats":
            {
                int chars = text.Length;
                int noSpaces = text.Count(c => !char.IsWhiteSpace(c));
                int words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
                int bytes = Encoding.UTF8.GetByteCount(text);
                title = $"{words} words · {chars} chars";
                detail = $"{noSpaces} no-space · {bytes} UTF-8 bytes";
                payload = $"{words} words, {chars} chars, {bytes} bytes";
                badge = "Stats";
                return true;
            }
            default:
                return false;
        }
    }

    private static List<string> SplitWords(string text)
    {
        var expanded = Regex.Replace(text, @"([a-z0-9])([A-Z])", "$1 $2");
        return Regex.Matches(expanded, @"[A-Za-z0-9]+")
            .Select(m => m.Value)
            .ToList();
    }

    public static bool TryEvaluateSecretGen(
        string input,
        out string title,
        out string detail,
        out string payload,
        out string badge)
    {
        title = detail = payload = string.Empty;
        badge = "CSPRNG";
        if (string.IsNullOrWhiteSpace(input)) return false;

        string[] parts = input.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;

        if (parts[0] is "pw" or "pass" or "password")
        {
            int len = 20;
            bool allowSymbols = true;
            for (int i = 1; i < parts.Length; i++)
            {
                if (int.TryParse(parts[i], out int parsedLen)) len = Math.Clamp(parsedLen, 6, 128);
                else if (parts[i] is "nosym" or "alpha" or "alnum") allowSymbols = false;
            }
            const string alpha = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
            const string symbols = "!@#$%^&*-_=+?";
            string pool = allowSymbols ? alpha + symbols : alpha;
            var chars = new char[len];
            for (int i = 0; i < len; i++) chars[i] = pool[RandomNumberGenerator.GetInt32(pool.Length)];
            payload = title = new string(chars);
            detail = $"Password ({len} chars, {(allowSymbols ? "symbols" : "alphanumeric")})";
            badge = "PW";
            return true;
        }

        if (parts[0] is "pin")
        {
            int len = 6;
            if (parts.Length >= 2 && int.TryParse(parts[1], out int parsedLen)) len = Math.Clamp(parsedLen, 4, 16);
            var chars = new char[len];
            for (int i = 0; i < len; i++) chars[i] = (char)('0' + RandomNumberGenerator.GetInt32(10));
            payload = title = new string(chars);
            detail = $"Numeric PIN ({len} digits)";
            badge = "PIN";
            return true;
        }

        if (parts[0] is "token" or "hexkey")
        {
            int byteCount = 32;
            if (parts.Length >= 2 && int.TryParse(parts[1], out int parsedBytes)) byteCount = Math.Clamp(parsedBytes, 8, 64);
            byte[] buf = new byte[byteCount];
            RandomNumberGenerator.Fill(buf);
            payload = title = Convert.ToHexString(buf).ToLowerInvariant();
            detail = $"Random hex token ({byteCount} bytes / {byteCount * 2} chars)";
            badge = "Token";
            return true;
        }

        return false;
    }

    public static bool TryEvaluateFinanceOrRatio(
        string input,
        out string title,
        out string detail,
        out string payload,
        out string badge)
    {
        title = detail = payload = string.Empty;
        badge = "Calc";
        if (string.IsNullOrWhiteSpace(input)) return false;

        var disc = DiscountOffRegex().Match(input);
        if (disc.Success &&
            double.TryParse(disc.Groups["pct"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double dPct) &&
            double.TryParse(disc.Groups["base"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double dBase))
        {
            double saved = (dPct / 100.0) * dBase;
            double finalVal = dBase - saved;
            string fStr = FormatNumber(finalVal);
            title = fStr;
            detail = $"{FormatNumber(dPct)}% off {FormatNumber(dBase)} (save {FormatNumber(saved)})";
            payload = fStr;
            return true;
        }

        var tip = TipOnRegex().Match(input);
        if (tip.Success &&
            double.TryParse(tip.Groups["pct"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double tPct) &&
            double.TryParse(tip.Groups["base"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double tBase))
        {
            double tipVal = (tPct / 100.0) * tBase;
            double total = tBase + tipVal;
            string tStr = FormatNumber(tipVal);
            title = tStr;
            detail = $"{FormatNumber(tPct)}% tip on {FormatNumber(tBase)} (total {FormatNumber(total)})";
            payload = tStr;
            return true;
        }

        var ar = AspectRatioRegex().Match(input);
        if (ar.Success &&
            int.TryParse(ar.Groups["w"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) &&
            int.TryParse(ar.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
            w > 0 && h > 0)
        {
            int g = Gcd(w, h);
            string ratioStr = $"{w / g}:{h / g}";
            title = ratioStr;
            detail = $"{w} × {h} ({(double)w / h:0.####}:1)";
            payload = ratioStr;
            badge = "Ratio";
            return true;
        }

        return false;
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0)
        {
            int t = a % b;
            a = b;
            b = t;
        }
        return a == 0 ? 1 : a;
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
            if (to == "timespan" && from is "s" or "min" or "h" or "d")
            {
                double totalSec = from switch { "s" => uVal, "min" => uVal * 60, "h" => uVal * 3600, _ => uVal * 86400 };
                var ts = TimeSpan.FromSeconds(Math.Abs(totalSec));
                var parts = new List<string>();
                if (ts.Days > 0) parts.Add($"{ts.Days}d");
                if (ts.Hours > 0) parts.Add($"{ts.Hours}h");
                if (ts.Minutes > 0) parts.Add($"{ts.Minutes}m");
                if (ts.Seconds > 0 || parts.Count == 0) parts.Add($"{ts.Seconds}s");
                formattedResult = (totalSec < 0 ? "-" : string.Empty) + string.Join(" ", parts);
                detail = $"{FormatNumber(uVal)} {from} → timespan";
                return true;
            }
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
        string cleanedExpr = expr.Contains('(') ? expr : expr.Replace(",", string.Empty);

        bool hasOperator = cleanedExpr.IndexOfAny(['+', '-', '*', '/', '^', '%', '(']) >= 0;
        string lowerExpr = cleanedExpr.ToLowerInvariant();
        bool hasKnownIdent = lowerExpr is "pi" or "tau" || Regex.IsMatch(lowerExpr, @"(?:^|[\d+\-*/^()\s])(?:pi|tau)(?:$|[+\-*/^()\s])") ||
            lowerExpr.Contains("sqrt(", StringComparison.Ordinal) ||
            lowerExpr.Contains("abs(", StringComparison.Ordinal) ||
            lowerExpr.Contains("round(", StringComparison.Ordinal) ||
            lowerExpr.Contains("floor(", StringComparison.Ordinal) ||
            lowerExpr.Contains("ceil(", StringComparison.Ordinal) ||
            lowerExpr.Contains("ceiling(", StringComparison.Ordinal) ||
            lowerExpr.Contains("ln(", StringComparison.Ordinal) ||
            lowerExpr.Contains("log(", StringComparison.Ordinal) ||
            lowerExpr.Contains("log10(", StringComparison.Ordinal) ||
            lowerExpr.Contains("log2(", StringComparison.Ordinal) ||
            lowerExpr.Contains("logn(", StringComparison.Ordinal) ||
            lowerExpr.Contains("sin(", StringComparison.Ordinal) ||
            lowerExpr.Contains("cos(", StringComparison.Ordinal) ||
            lowerExpr.Contains("tan(", StringComparison.Ordinal) ||
            lowerExpr.Contains("exp(", StringComparison.Ordinal) ||
            lowerExpr.Contains("pow(", StringComparison.Ordinal) ||
            lowerExpr.Contains("root(", StringComparison.Ordinal) ||
            lowerExpr.Contains("min(", StringComparison.Ordinal) ||
            lowerExpr.Contains("max(", StringComparison.Ordinal);

        if (!explicitEq && !hasOperator && !hasKnownIdent) return false;

        // Reject expressions with unexpected characters (so normal words like "wi-fi" don't evaluate)
        foreach (char c in cleanedExpr)
        {
            if (!(char.IsLetterOrDigit(c) || c is '.' or '+' or '-' or '*' or '/' or '^' or '%' or '(' or ')' or ',' or ' '))
            {
                return false;
            }
        }
        // Only strip arg-separator commas if inside parens; keep plain expressions clean
        if (!expr.Contains('(')) cleanedExpr = expr.Replace(",", string.Empty);
        else cleanedExpr = expr;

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
            "knot" or "knots" => "kn",
            "sec" or "secs" or "second" or "seconds" => "s",
            "min" or "mins" or "minute" or "minutes" => "min",
            "hr" or "hrs" or "hour" or "hours" => "h",
            "day" or "days" => "d",
            "hms" => "timespan",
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
            // CSS units (16px root)
            case ("px", "rem") or ("px", "em"): converted = val / 16.0; outLabel = to; return true;
            case ("rem", "px") or ("em", "px"): converted = val * 16.0; outLabel = "px"; return true;
            case ("px", "pt"): converted = val * 0.75; outLabel = "pt"; return true;
            case ("pt", "px"): converted = val / 0.75; outLabel = "px"; return true;
            // Speed
            case ("km/h", "mph"): converted = val * 0.621371; outLabel = "mph"; return true;
            case ("mph", "km/h"): converted = val * 1.609344; outLabel = "km/h"; return true;
            case ("km/h", "m/s"): converted = val / 3.6; outLabel = "m/s"; return true;
            case ("m/s", "km/h"): converted = val * 3.6; outLabel = "km/h"; return true;
            case ("kn", "km/h"): converted = val * 1.852; outLabel = "km/h"; return true;
            case ("km/h", "kn"): converted = val / 1.852; outLabel = "kn"; return true;
            case ("kn", "mph"): converted = val * 1.15078; outLabel = "mph"; return true;
            case ("mph", "kn"): converted = val / 1.15078; outLabel = "kn"; return true;
            // Data rates (SI bits/s vs bytes/s)
            case ("mbps", "mb/s"): converted = val / 8.0; outLabel = "MB/s"; return true;
            case ("mb/s", "mbps"): converted = val * 8.0; outLabel = "Mbps"; return true;
            case ("gbps", "mbps"): converted = val * 1000.0; outLabel = "Mbps"; return true;
            case ("mbps", "gbps"): converted = val / 1000.0; outLabel = "Gbps"; return true;
            case ("gbps", "mb/s"): converted = val * 125.0; outLabel = "MB/s"; return true;
            case ("kbps", "kb/s"): converted = val / 8.0; outLabel = "KB/s"; return true;
            case ("kb/s", "kbps"): converted = val * 8.0; outLabel = "Kbps"; return true;
            case ("bps", "b/s"): converted = val / 8.0; outLabel = "B/s"; return true;
            case ("b/s", "bps"): converted = val * 8.0; outLabel = "bps"; return true;
            // IEC binary sizes
            case ("tib", "gib"): converted = val * 1024.0; outLabel = "GiB"; return true;
            case ("gib", "tib"): converted = val / 1024.0; outLabel = "TiB"; return true;
            case ("gib", "mib"): converted = val * 1024.0; outLabel = "MiB"; return true;
            case ("mib", "gib"): converted = val / 1024.0; outLabel = "GiB"; return true;
            case ("mib", "kib"): converted = val * 1024.0; outLabel = "KiB"; return true;
            case ("kib", "mib"): converted = val / 1024.0; outLabel = "MiB"; return true;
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
                else if (_pos < _text.Length && (_text[_pos] == '(' || char.IsLetter(_text[_pos])))
                {
                    if (!TryParsePower(out double rhs)) return false;
                    value *= rhs;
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

            if (char.IsLetter(_text[_pos]))
            {
                int idStart = _pos;
                while (_pos < _text.Length && char.IsLetterOrDigit(_text[_pos])) _pos++;
                string ident = _text[idStart.._pos].ToLowerInvariant();
                SkipWhitespace();

                if (ident == "pi") { value = Math.PI; return true; }
                if (ident == "e") { value = Math.E; return true; }
                if (ident == "tau") { value = Math.Tau; return true; }

                if (_pos >= _text.Length || _text[_pos] != '(') return false;
                _pos++; // consume '('
                if (!TryParseAddSub(out double arg1)) return false;
                SkipWhitespace();
                bool hasArg2 = false;
                double arg2 = 0;
                if (_pos < _text.Length && _text[_pos] == ',')
                {
                    _pos++;
                    if (!TryParseAddSub(out arg2)) return false;
                    hasArg2 = true;
                    SkipWhitespace();
                }
                if (_pos >= _text.Length || _text[_pos] != ')') return false;
                _pos++; // consume ')'

                if (hasArg2)
                {
                    switch (ident)
                    {
                        case "pow": value = Math.Pow(arg1, arg2); return true;
                        case "logn": if (arg1 <= 0 || arg2 <= 0 || Math.Abs(arg2 - 1) < 1e-12) return false; value = Math.Log(arg1, arg2); return true;
                        case "root": if (Math.Abs(arg2) < 1e-12) return false; value = Math.Pow(arg1, 1.0 / arg2); return true;
                        case "min": value = Math.Min(arg1, arg2); return true;
                        case "max": value = Math.Max(arg1, arg2); return true;
                        case "round": value = Math.Round(arg1, Math.Clamp((int)arg2, 0, 12)); return true;
                        default: return false;
                    }
                }
                switch (ident)
                {
                    case "sqrt": if (arg1 < 0) return false; value = Math.Sqrt(arg1); return true;
                    case "abs": value = Math.Abs(arg1); return true;
                    case "round": value = Math.Round(arg1); return true;
                    case "floor": value = Math.Floor(arg1); return true;
                    case "ceil" or "ceiling": value = Math.Ceiling(arg1); return true;
                    case "ln": if (arg1 <= 0) return false; value = Math.Log(arg1); return true;
                    case "log" or "log10": if (arg1 <= 0) return false; value = Math.Log10(arg1); return true;
                    case "log2": if (arg1 <= 0) return false; value = Math.Log2(arg1); return true;
                    case "sin": value = Math.Sin(arg1); return true;
                    case "cos": value = Math.Cos(arg1); return true;
                    case "tan": value = Math.Tan(arg1); return true;
                    case "exp": value = Math.Exp(arg1); return true;
                    default: return false;
                }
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

    private static readonly Dictionary<uint, (string Symbol, string Description)> KnownWinErrors = new()
    {
        [0x80004001] = ("E_NOTIMPL", "Not implemented"),
        [0x80004002] = ("E_NOINTERFACE", "No such interface supported"),
        [0x80004003] = ("E_POINTER", "Invalid pointer"),
        [0x80004004] = ("E_ABORT", "Operation aborted"),
        [0x80004005] = ("E_FAIL", "Unspecified COM/Win32 failure"),
        [0x8000FFFF] = ("E_UNEXPECTED", "Catastrophic failure"),
        [0x80040154] = ("REGDB_E_CLASSNOTREG", "COM class not registered"),
        [0x80070002] = ("ERROR_FILE_NOT_FOUND", "The system cannot find the file specified"),
        [0x80070003] = ("ERROR_PATH_NOT_FOUND", "The system cannot find the path specified"),
        [0x80070005] = ("E_ACCESSDENIED", "General access denied error"),
        [0x80070006] = ("E_HANDLE", "Invalid handle"),
        [0x8007000E] = ("E_OUTOFMEMORY", "Ran out of memory"),
        [0x80070020] = ("ERROR_SHARING_VIOLATION", "File is in use by another process"),
        [0x80070057] = ("E_INVALIDARG", "One or more arguments are invalid"),
        [0x80070490] = ("ERROR_NOT_FOUND", "Element not found"),
        [0x800705B4] = ("ERROR_TIMEOUT", "Operation returned because the timeout period expired"),
        [0xC0000005] = ("STATUS_ACCESS_VIOLATION", "Memory access violation (segfault)"),
        [0xC000001D] = ("STATUS_ILLEGAL_INSTRUCTION", "Illegal CPU instruction"),
        [0xC00000FD] = ("STATUS_STACK_OVERFLOW", "Thread stack overflow"),
        [0xC0000135] = ("STATUS_DLL_NOT_FOUND", "Required DLL could not be found"),
        [0xC0000409] = ("STATUS_STACK_BUFFER_OVERRUN", "Fast-fail / security check failure"),
    };

    public static bool TryEvaluateWindowsErrorCode(
        string query,
        out string title,
        out string detail,
        out string payload,
        out string badge)
    {
        title = detail = payload = badge = string.Empty;
        string q = query.Trim();
        if (!q.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || q.Length != 10) return false;
        if (!uint.TryParse(q[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint code))
            return false;

        if (!KnownWinErrors.TryGetValue(code, out var info)) return false;

        bool isNt = (code & 0xF0000000u) == 0xC0000000u;
        badge = isNt ? "NTSTATUS" : "HRESULT";
        title = $"{info.Symbol} (0x{code:X8})";
        detail = info.Description;
        payload = $"{info.Symbol} (0x{code:X8}): {info.Description}";
        return true;
    }
}

public static class ActionGuide
{
    // Aliases describe existing actions. They are searchable without creating duplicate commands.
    private static readonly Dictionary<string, string[]> Aliases = new(StringComparer.Ordinal)
    {
        ["share_files"] = ["send file", "send attachment", "windows share sheet"],
        ["tab:5"] = ["nearby share", "airdrop", "send to phone", "transfer file"],
        ["gesture:peek"] = ["quicklook", "spacebar preview", "file preview"],
        ["gesture:locate"] = ["lost cursor", "find mouse", "shake cursor"],
        ["gesture:movebehind"] = ["move unfocused window", "drag background window"],
        ["gesture:spring"] = ["drag to app", "drop onto app", "spring loaded dock"],
        ["gesture:magnet"] = ["magnetic snap", "align windows", "window snapping"],
        ["gesture:save"] = ["save dialog folder", "jump to folder", "save as drag"],
        ["gesture:explorer"] = ["context menu", "show more options", "right click"],
        ["gesture:draw"] = ["screen annotation", "draw arrow", "zoom screen"],
        ["gesture:repeat"] = ["repeat snip", "last screenshot"],
        ["gesture:levels"] = ["per app loudness", "volume memory"],
        ["tools:Files"] = ["smart folders", "paste screenshot as file", "move here", "cut after copy"],
        ["tools:Basket"] = ["collect files", "select multiple folders", "pick files"],
        ["tools:Sort"] = ["organize downloads", "clean downloads"],
        ["tools:Park"] = ["park until done", "minimize until finished"],
        ["tools:Keys"] = ["hotkey conflicts", "keyboard shortcuts", "shortcut checker"],
        ["tools:Tour"] = ["practice gestures"],
        ["tools:Welcome"] = ["onboarding", "tutorial", "learn gestures", "help", "welcome", "first run"],
        ["integration_checklist"] = ["connect services", "enable integrations", "integration checklist"],
        ["session_dashboard"] = ["performance monitor", "resource usage", "memory usage", "cpu usage", "diagnostics"],
        ["tab:6"] = ["notification center", "notification history", "message inbox"],
        ["tab:7"] = ["schedule", "appointments", "upcoming events"],
        ["tab:4"] = ["pomodoro", "work timer", "study timer"],
        ["capture_snip"] = ["screen capture", "snipping tool"],
        ["wake_anchor_restore"] = ["monitor reconnect", "restore window layout", "restore after sleep"],
        ["brightness_flyout"] = ["dim screen", "screen brightness", "refresh rate"],
        ["reset_veil"] = ["screen too dark", "remove dimming"],
        ["radial_ring"] = ["file actions", "file wheel", "file ring"],
        ["taskbar"] = ["restore windows taskbar", "show taskbar", "hide taskbar"],
        ["findmy"] = ["locate device", "find phone", "find airtag"],
        ["show_desktop"] = ["minimize all windows", "show desktop"]
    };

    private static bool IsPublicAction(PaletteItem item) =>
        item.Kind == PaletteItemKind.Action && item.Id.StartsWith("act:", StringComparison.Ordinal);

    public static int AliasScore(string query, PaletteItem item)
    {
        if (!IsPublicAction(item) || !Aliases.TryGetValue(item.Payload, out var phrases)) return 0;
        string clean = string.Join(" ", query.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length < 3) return 0;
        if (phrases.Any(p => p.Equals(clean, StringComparison.OrdinalIgnoreCase))) return 420;
        if (phrases.Any(p => p.StartsWith(clean, StringComparison.OrdinalIgnoreCase))) return 250;
        return 0;
    }

    // Keep guide searches local. Never enumerate private histories or invoke integrations to browse.
    public static PaletteItem[] Find(IEnumerable<PaletteItem> catalog, string query)
    {
        string clean = query.TrimStart('?').Trim();
        var words = clean.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return catalog.Where(x => IsPublicAction(x) &&
            (words.All(w => $"{x.Title} {x.Badge} {x.Subtitle}".Contains(w, StringComparison.OrdinalIgnoreCase)) ||
             AliasScore(clean, x) > 0))
            .OrderByDescending(x => string.IsNullOrEmpty(clean) ? 0 : CommandPaletteEngine.ScoreItem(clean, x))
            .ToArray();
    }

    public static string CopyText(PaletteItem item)
    {
        if (item.Kind == PaletteItemKind.Window) return item.Title;
        if (item.Kind != PaletteItemKind.Action) return item.Payload;
        foreach (var prefix in new[] { "openpath:", "copy:", "url:" })
            if (item.Payload.StartsWith(prefix, StringComparison.Ordinal)) return item.Payload[prefix.Length..];
        return item.Title;
    }
}
