using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class CommandPaletteEngineTests
{
    [Theory]
    [InlineData("42 * 1.0725", "45.045")]
    [InlineData("= (12 + 8) * 3 / 4", "15")]
    [InlineData("2^10", "1,024")]
    [InlineData("15% of 240", "36")]
    [InlineData("0xFF", "255")]
    public void TryEvaluateMathOrUnit_ComputesArithmeticAndHex(string input, string expected)
    {
        Assert.True(CommandPaletteEngine.TryEvaluateMathOrUnit(input, out string result, out _));
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("72f to c", "22.2222 °C")]
    [InlineData("0c to f", "32 °F")]
    [InlineData("100km to mi", "62.1371 mi")]
    [InlineData("2 gb to mb", "2,048 MB")]
    public void TryEvaluateMathOrUnit_ConvertsUnits(string input, string expected)
    {
        Assert.True(CommandPaletteEngine.TryEvaluateMathOrUnit(input, out string result, out _));
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("wi-fi")]
    [InlineData("10 / 0")]
    [InlineData("focus timer")]
    [InlineData("42")]
    public void TryEvaluateMathOrUnit_RejectsNonMathAndDivisionByZero(string input)
    {
        Assert.False(CommandPaletteEngine.TryEvaluateMathOrUnit(input, out _, out _));
    }

    [Fact]
    public void Search_PrependsCalculatorAndRanksPrefixOverSubsequence()
    {
        var catalog = new List<PaletteItem>
        {
            new("a1", "SignalRGB: Solid Obsidian", "Apply lighting preset", "\uE790", PaletteItemKind.Action, "Action", "rgb"),
            new("a2", "Focus: Start 25m Session", "Start Pomodoro focus timer", "\uE916", PaletteItemKind.Action, "Action", "focus25"),
            new("w1", "Windows Terminal", "Running window", "\uE756", PaletteItemKind.Window, "Window", "101"),
        };

        var calcResults = CommandPaletteEngine.Search("= 20 + 22", catalog);
        Assert.Single(calcResults);
        Assert.Equal(PaletteItemKind.Calculator, calcResults[0].Kind);
        Assert.Equal("42", calcResults[0].Title);

        var fuzzyResults = CommandPaletteEngine.Search("srgb", catalog);
        Assert.NotEmpty(fuzzyResults);
        Assert.Equal("a1", fuzzyResults[0].Id);
    }

    [Fact]
    public void Search_ClipPrefixFiltersToClipboardItems()
    {
        var catalog = new List<PaletteItem>
        {
            new("a1", "Lock PC", "System action", "\uE72E", PaletteItemKind.Action, "Action", "lock"),
            new("c1", "https://github.com/Catsarepro21/Nectar", "Copied link", "\uE71B", PaletteItemKind.Clipboard, "Clip", "https://github.com/Catsarepro21/Nectar"),
        };

        var results = CommandPaletteEngine.Search("clip nectar", catalog);
        Assert.Single(results);
        Assert.Equal(PaletteItemKind.Clipboard, results[0].Kind);
    }

    [Theory]
    [InlineData("#12F999", "rgb(18, 249, 153)", "Color")]
    [InlineData("#fff", "rgb(255, 255, 255)", "Color")]
    [InlineData("rgb(18, 249, 153)", "#12F999", "Color")]
    [InlineData("hsl(0, 100%, 50%)", "#FF0000", "Color")]
    public void TryEvaluateColorOrContrast_ConvertsHexRgbAndHsl(string input, string expectedPayload, string expectedBadge)
    {
        Assert.True(CommandPaletteEngine.TryEvaluateColorOrContrast(input, out _, out _, out string payload, out string badge));
        Assert.Equal(expectedPayload, payload);
        Assert.Equal(expectedBadge, badge);
    }

    [Fact]
    public void TryEvaluateColorOrContrast_ComputesWcagContrastRatio()
    {
        Assert.True(CommandPaletteEngine.TryEvaluateColorOrContrast("contrast #ffffff on #000000", out string title, out _, out string payload, out string badge));
        Assert.Equal("WCAG", badge);
        Assert.Equal("21.00:1", payload);
        Assert.Contains("AAA", title);
    }

    [Fact]
    public void TryEvaluateUtility_GeneratesUuidVariants()
    {
        const string fixedGuid = "12345678-9abc-def0-1234-56789abcdef0";
        Assert.True(CommandPaletteEngine.TryEvaluateUtility("uuid", out _, out _, out string p1, out string b1, guidFactory: () => fixedGuid));
        Assert.Equal(fixedGuid, p1);
        Assert.Equal("UUID", b1);

        Assert.True(CommandPaletteEngine.TryEvaluateUtility("uuid upper", out _, out _, out string p2, out _, guidFactory: () => fixedGuid));
        Assert.Equal(fixedGuid.ToUpperInvariant(), p2);

        Assert.True(CommandPaletteEngine.TryEvaluateUtility("uuid short", out _, out _, out string p3, out _, guidFactory: () => fixedGuid));
        Assert.Equal("12345678", p3);
    }

    [Fact]
    public void TryEvaluateUtility_HandlesEpochNowAndDecoding()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        Assert.True(CommandPaletteEngine.TryEvaluateUtility("unix", out string nowTitle, out _, out string nowPayload, out string badge, nowOverride: fixedNow));
        Assert.Equal(fixedNow.ToUnixTimeSeconds().ToString(), nowTitle);
        Assert.Equal(nowTitle, nowPayload);
        Assert.Equal("Epoch", badge);

        Assert.True(CommandPaletteEngine.TryEvaluateUtility("1700000000", out string decTitle, out _, out _, out string decBadge));
        Assert.Equal("2023-11-14 22:13:20 UTC", decTitle);
        Assert.Equal("Epoch", decBadge);

        Assert.True(CommandPaletteEngine.TryEvaluateUtility("1700000000000", out string decMsTitle, out _, out _, out _));
        Assert.Equal("2023-11-14 22:13:20 UTC", decMsTitle);
    }

    [Fact]
    public void TryEvaluateUtility_EncodesAndDecodesBase64()
    {
        Assert.True(CommandPaletteEngine.TryEvaluateUtility("b64 hello nectar", out string encoded, out _, out string encPayload, out string badge));
        Assert.Equal("aGVsbG8gbmVjdGFy", encoded);
        Assert.Equal(encoded, encPayload);
        Assert.Equal("Base64", badge);

        Assert.True(CommandPaletteEngine.TryEvaluateUtility("unb64 aGVsbG8gbmVjdGFy", out string decoded, out _, out string decPayload, out _));
        Assert.Equal("hello nectar", decoded);
        Assert.Equal("hello nectar", decPayload);

        Assert.False(CommandPaletteEngine.TryEvaluateUtility("unb64 !!!not-valid!!!", out _, out _, out _, out _));
    }

    [Fact]
    public void TryExtractSwatchColors_ExtractsSingleAndDualWcagColors()
    {
        var colorResults = CommandPaletteEngine.Search("#12F999", Array.Empty<PaletteItem>());
        Assert.Single(colorResults);
        Assert.True(CommandPaletteEngine.TryExtractSwatchColors(colorResults[0], out var c1, out var c2));
        Assert.Equal(((byte)18, (byte)249, (byte)153), c1);
        Assert.Null(c2);

        var wcagResults = CommandPaletteEngine.Search("contrast #FFFFFF on #12F999", Array.Empty<PaletteItem>());
        Assert.Single(wcagResults);
        Assert.True(CommandPaletteEngine.TryExtractSwatchColors(wcagResults[0], out var fg, out var bg));
        Assert.Equal(((byte)255, (byte)255, (byte)255), fg);
        Assert.Equal(((byte)18, (byte)249, (byte)153), bg);
    }

    [Fact]
    public void TryEvaluateMathOrUnit_SupportsThousandsCommas()
    {
        Assert.True(CommandPaletteEngine.TryEvaluateMathOrUnit("1,200 * 1.15", out string result, out _));
        Assert.Equal("1,380", result);
    }

    [Theory]
    [InlineData("Headphones (AirPods Pro)", "AirPods Pro")]
    [InlineData("Speakers (Realtek(R) Audio)", "Speakers · Realtek Audio")]
    [InlineData("", "Output device")]
    public void ShortenAudioDeviceName_FormatsCleanly(string raw, string expected)
    {
        Assert.Equal(expected, CommandPaletteEngine.ShortenAudioDeviceName(raw));
    }

    [Fact]
    public void MatchesClipboardQuery_FiltersByTextKindAndPinned()
    {
        Assert.True(CommandPaletteEngine.MatchesClipboardQuery("https://github.com/Nectar", "https://github.com/Nectar", "Link", false, "github"));
        Assert.True(CommandPaletteEngine.MatchesClipboardQuery("snippet", "full secret body", "Text", false, "secret"));
        Assert.True(CommandPaletteEngine.MatchesClipboardQuery("pinned note", "pinned note", "Text", true, "pinned"));
        Assert.False(CommandPaletteEngine.MatchesClipboardQuery("normal note", "normal note", "Text", false, "pinned"));
    }

    [Theory]
    [InlineData("g dotnet winui", "url:https://www.google.com/search?q=dotnet%20winui", "Google")]
    [InlineData("gh Catsarepro21/Nectar", "url:https://github.com/search?q=Catsarepro21%2FNectar", "GitHub")]
    [InlineData("yt lofi beats", "url:https://www.youtube.com/results?search_query=lofi%20beats", "YouTube")]
    [InlineData("mdn grid-template", "url:https://developer.mozilla.org/en-US/search?q=grid-template", "MDN")]
    [InlineData("wiki Amman", "url:https://en.wikipedia.org/wiki/Special:Search?search=Amman", "Wikipedia")]
    [InlineData("npm vite", "url:https://www.npmjs.com/search?q=vite", "npm")]
    [InlineData("nuget xunit", "url:https://www.nuget.org/packages?q=xunit", "NuGet")]
    public void TryEvaluateWebBang_BuildsEncodedSearchUrl(string input, string expectedPayload, string expectedBadge)
    {
        Assert.True(CommandPaletteEngine.TryEvaluateWebBang(input, out _, out _, out string payload, out string badge));
        Assert.Equal(expectedPayload, payload);
        Assert.Equal(expectedBadge, badge);
    }

    [Theory]
    [InlineData("g")]
    [InlineData("gh   ")]
    public void TryEvaluateWebBang_RejectsEmptyQuery(string input)
    {
        Assert.False(CommandPaletteEngine.TryEvaluateWebBang(input, out _, out _, out _, out _));
    }

    [Fact]
    public void TryEvaluateUrlCodec_EncodesAndDecodes()
    {
        Assert.True(CommandPaletteEngine.TryEvaluateUrlCodec("url hello world?a=1&b=2", out _, out _, out string enc, out _));
        Assert.Equal("hello%20world%3Fa%3D1%26b%3D2", enc);

        Assert.True(CommandPaletteEngine.TryEvaluateUrlCodec("unurl hello%20world%3Fa%3D1%26b%3D2", out _, out _, out string dec, out _));
        Assert.Equal("hello world?a=1&b=2", dec);
    }

    [Fact]
    public void TryEvaluateHash_ComputesSha256AndMd5()
    {
        Assert.True(CommandPaletteEngine.TryEvaluateHash("sha256 nectar", out _, out _, out string sha, out string b1));
        Assert.Equal(64, sha.Length);
        Assert.Equal("SHA256", b1);

        Assert.True(CommandPaletteEngine.TryEvaluateHash("md5 nectar", out _, out _, out string md5, out string b2));
        Assert.Equal(32, md5.Length);
        Assert.Equal("MD5", b2);

        Assert.False(CommandPaletteEngine.TryEvaluateHash("sha256   ", out _, out _, out _, out _));
    }

    [Fact]
    public void TryEvaluateWorldClock_ResolvesCityAndConverts()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);
        Assert.True(CommandPaletteEngine.TryEvaluateWorldClock("time tokyo", out string title, out _, out _, out string badge, nowOverride: fixedNow));
        Assert.Contains("23:00", title);
        Assert.Equal("Time", badge);

        Assert.True(CommandPaletteEngine.TryEvaluateWorldClock("3pm EST to UTC", out string convTitle, out _, out string convPayload, out _, nowOverride: fixedNow));
        Assert.Contains("20:00", convTitle);
        Assert.Equal("20:00", convPayload);

        Assert.False(CommandPaletteEngine.TryEvaluateWorldClock("25:00 EST to UTC", out _, out _, out _, out _, nowOverride: fixedNow));
    }

    [Fact]
    public void TryEvaluateDateMath_HandlesUntilAndOffsets()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);
        Assert.True(CommandPaletteEngine.TryEvaluateDateMath("days until 2027-01-01", out string title, out _, out string payload, out _, nowOverride: fixedNow));
        Assert.Equal("11 days", title);
        Assert.Equal("11", payload);

        Assert.True(CommandPaletteEngine.TryEvaluateDateMath("today + 14 days", out _, out _, out string addPayload, out _, nowOverride: fixedNow));
        Assert.Equal("2027-01-04", addPayload);

        Assert.True(CommandPaletteEngine.TryEvaluateDateMath("2027-01-01 - 10 days", out _, out _, out string subPayload, out _, nowOverride: fixedNow));
        Assert.Equal("2026-12-22", subPayload);

        Assert.False(CommandPaletteEngine.TryEvaluateDateMath("today + 999999 days", out _, out _, out _, out _, nowOverride: fixedNow));
    }

    [Theory]
    [InlineData("20% off 85", "68")]
    [InlineData("18% tip on 64", "11.52")]
    [InlineData("1920x1080 ratio", "16:9")]
    [InlineData("2560x1440 aspect", "16:9")]
    [InlineData("3440x1440 ratio", "43:18")]
    public void TryEvaluateFinanceOrRatio_ComputesDiscountsTipsAndAspect(string input, string expectedPayload)
    {
        Assert.True(CommandPaletteEngine.TryEvaluateFinanceOrRatio(input, out _, out _, out string payload, out _));
        Assert.Equal(expectedPayload, payload);
    }

    [Fact]
    public void TryEvaluateFinanceOrRatio_RejectsZeroDimension()
    {
        Assert.False(CommandPaletteEngine.TryEvaluateFinanceOrRatio("1920x0 ratio", out _, out _, out _, out _));
    }
}
