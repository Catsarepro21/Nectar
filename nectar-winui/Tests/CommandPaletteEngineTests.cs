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
}
