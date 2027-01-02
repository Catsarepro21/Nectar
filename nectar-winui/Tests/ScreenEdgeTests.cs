using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class ScreenEdgeTests
{
    private readonly ScreenEdgeIntent _intent = new();
    private ScreenEdgeIntent.Side Sample(int x, int y, long now, bool light = true) =>
        _intent.Sample(x, y, 0, 0, 1920, 1040, light, now).Open;

    [Theory]
    [InlineData(0, 90, "Volume")]
    [InlineData(1919, 120, "Brightness")]
    public void DwellOpensOnceUntilThePointerLeaves(int x, int ms, string panel)
    {
        Assert.Equal(ScreenEdgeIntent.Side.None, Sample(x, 520, 0));
        Assert.Equal(ScreenEdgeIntent.Side.None, Sample(x, 520, ms - 1));
        Assert.Equal(panel, Sample(x, 520, ms).ToString());
        Assert.Equal(ScreenEdgeIntent.Side.None, Sample(x, 520, 500));
        Sample(600, 520, 510);
        Sample(x, 520, 520);
        Assert.Equal(panel, Sample(x, 520, 520 + ms).ToString());
    }

    [Theory]
    [InlineData(-1, 520)]
    [InlineData(1920, 520)]
    [InlineData(1919, 5)]
    [InlineData(0, 1039)]
    public void AdjacentDisplayAndCornersStayIdle(int x, int y)
    {
        Sample(x, y, 0);
        Assert.False(_intent.Sample(x, y, 0, 0, 1920, 1040, true, 500).Near);
        Assert.Equal(ScreenEdgeIntent.Side.None, Sample(x, y, 600));
    }

    [Fact]
    public void DisableAndGamingResetDwell()
    {
        Sample(1919, 520, 0);
        Assert.Equal(ScreenEdgeIntent.Side.None, Sample(1919, 520, 140, false));
        Assert.Equal(ScreenEdgeIntent.Side.None, Sample(1919, 520, 260));
        _intent.Reset();
        Assert.Equal(ScreenEdgeIntent.Side.None, Sample(1919, 520, 650));
    }
}
