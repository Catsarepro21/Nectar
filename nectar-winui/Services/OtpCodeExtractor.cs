using System.Text.RegularExpressions;

namespace Nectar.WinUI.Services;

/// <summary>
/// Pure-C# extractor for 4-8 digit OTP / 2FA verification codes from notifications and
/// iMessages while rejecting calendar years, order/ticket/zip/error numbers, hex colors, and phone numbers.
/// Strictly in-RAM with zero disk writes.
/// </summary>
public static class OtpCodeExtractor
{
    private static readonly Regex GPrefixOtpRegex = new(@"\bG-(\d{4,8})\b", RegexOptions.Compiled);
    private static readonly Regex KeywordHyphenSixRegex = new(@"(?i)(?:code|otp|verification|verify|passcode|pin|2fa|security|one[- ]time)[^0-9]{0,24}(\d{3})[\- ](\d{3})\b", RegexOptions.Compiled);
    private static readonly Regex ReversedHyphenSixRegex = new(@"(?i)\b(\d{3})[\- ](\d{3})\b[^0-9]{0,24}(?:is your|verification|code|otp|passcode|pin|2fa)", RegexOptions.Compiled);
    private static readonly Regex KeywordOtpRegex = new(@"(?i)(?<!\b(?:zip|postal|promo|error|area|status|exit|http)\s)(?:code|otp|verification|verify|passcode|pin|2fa|security|one[- ]time)[^0-9]{0,24}(\d{4,8})\b", RegexOptions.Compiled);
    private static readonly Regex CodeBeforeKeywordRegex = new(@"(?i)\b(\d{4,8})\b[^0-9]{0,24}(?:is your|verification|code|otp|passcode|pin|2fa)", RegexOptions.Compiled);
    private static readonly Regex StandaloneSixDigitRegex = new(@"(?<![\w\-+#$/])(\d{6})(?![\w\-])", RegexOptions.Compiled);
    private static readonly Regex NonOtpContextBeforeStandaloneRegex = new(@"(?i)(?:order|ticket|invoice|tracking|shipment|case|issue|pr|rgb|hex|zip|postal|acct|account|routing|ref|promo|error|receipt|flight|ext)\s*#?\s*$", RegexOptions.Compiled);

    public static string? TryExtract(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var g = GPrefixOtpRegex.Match(text);
        if (g.Success) return g.Groups[1].Value;

        var hy = KeywordHyphenSixRegex.Match(text);
        if (hy.Success) return hy.Groups[1].Value + hy.Groups[2].Value;

        var revHy = ReversedHyphenSixRegex.Match(text);
        if (revHy.Success) return revHy.Groups[1].Value + revHy.Groups[2].Value;

        foreach (Match kw in KeywordOtpRegex.Matches(text))
        {
            string val = kw.Groups[1].Value;
            if (!IsLikelyYear(val)) return val;
        }

        foreach (Match rev in CodeBeforeKeywordRegex.Matches(text))
        {
            string val = rev.Groups[1].Value;
            if (!IsLikelyYear(val)) return val;
        }

        foreach (Match stand in StandaloneSixDigitRegex.Matches(text))
        {
            int start = Math.Max(0, stand.Index - 24);
            string prefix = text[start..stand.Index];
            if (!NonOtpContextBeforeStandaloneRegex.IsMatch(prefix))
            {
                return stand.Groups[1].Value;
            }
        }

        return null;
    }

    private static bool IsLikelyYear(string digits) =>
        digits.Length == 4 && int.TryParse(digits, out int y) && y is >= 1990 and <= 2035;
}
