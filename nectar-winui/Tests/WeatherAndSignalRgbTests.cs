using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class WeatherAndSignalRgbTests
{
    [Theory]
    [InlineData(32, 0)]
    [InlineData(212, 100)]
    [InlineData(-40, -40)]
    [InlineData(72, 22)]
    [InlineData(0, -18)]
    public void ConvertFahrenheitToCelsius_RoundsAccurately(int tempF, int expectedC)
    {
        Assert.Equal(expectedC, WeatherService.ConvertFahrenheitToCelsius(tempF));
    }

    [Theory]
    [InlineData(72, false, true, "72°F")]
    [InlineData(72, false, false, "72°")]
    [InlineData(32, true, true, "0°C")]
    [InlineData(32, true, false, "0°")]
    [InlineData(-40, true, true, "-40°C")]
    public void FormatTemp_FormatsUnitsAndPrecision(int tempF, bool useCelsius, bool includeUnit, string expected)
    {
        Assert.Equal(expected, WeatherService.FormatTemp(tempF, useCelsius, includeUnit));
    }

    [Theory]
    [InlineData("signalrgb://effect/apply/Solid%20Color", "signalrgb://effect/apply/Solid%20Color?-silentlaunch-")]
    [InlineData("signalrgb://effect/apply/Solid%20Color?speed=2", "signalrgb://effect/apply/Solid%20Color?speed=2&-silentlaunch-")]
    [InlineData("signalrgb://effect/apply/Solid%20Color#top", "signalrgb://effect/apply/Solid%20Color?-silentlaunch-#top")]
    [InlineData("signalrgb://effect/apply/Solid%20Color?-silentlaunch-", "signalrgb://effect/apply/Solid%20Color?-silentlaunch-")]
    [InlineData("", "")]
    public void EnsureSilentLaunchUrl_AppendsFlagSafely(string input, string expected)
    {
        Assert.Equal(expected, SignalRgbService.EnsureSilentLaunchUrl(input));
    }

    [Fact]
    public void SetPresets_FiltersInvalidSchemesTrimsAndCapsAtSix()
    {
        var svc = new SignalRgbService();
        int changedCount = 0;
        svc.PresetsChanged += (_, _) => changedCount++;

        var input = new List<SignalRgbPreset>
        {
            new("  One  ", "  signalrgb://effect/apply/One  "),
            new("BadHttp", "https://example.com"),
            new("", "signalrgb://effect/apply/EmptyName"),
            new("Two", "signalrgb://effect/apply/Two"),
            new("Three", "signalrgb://effect/apply/Three"),
            new("Four", "signalrgb://effect/apply/Four"),
            new("Five", "signalrgb://effect/apply/Five"),
            new("Six", "signalrgb://effect/apply/Six"),
            new("Seven", "signalrgb://effect/apply/Seven"),
        };

        svc.SetPresets(input);

        Assert.Equal(1, changedCount);
        Assert.Equal(6, svc.Presets.Count);
        Assert.Equal("One", svc.Presets[0].Name);
        Assert.Equal("signalrgb://effect/apply/One", svc.Presets[0].Url);
        Assert.Equal("Six", svc.Presets[5].Name);
    }
}
