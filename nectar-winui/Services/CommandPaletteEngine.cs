using System.Globalization;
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

        bool hasOperator = expr.IndexOfAny(['+', '-', '*', '/', '^', '%']) >= 0;
        if (!explicitEq && !hasOperator) return false;

        // Reject expressions with letters (so normal words like "wi-fi" don't evaluate)
        foreach (char c in expr)
        {
            if (!(char.IsDigit(c) || c is '.' or '+' or '-' or '*' or '/' or '^' or '%' or '(' or ')' or ' '))
            {
                return false;
            }
        }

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
