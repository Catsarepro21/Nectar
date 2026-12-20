using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class WindowSnapServiceTests
{
    [Fact]
    public void ComputeTargetRect_LeftAndRightHalvesPartitionWorkAreaWithGaps()
    {
        var left = WindowSnapService.ComputeTargetRect(SnapLayout.LeftHalf, 0, 0, 1920, 1040, gapPx: 8);
        var right = WindowSnapService.ComputeTargetRect(SnapLayout.RightHalf, 0, 0, 1920, 1040, gapPx: 8);

        Assert.Equal(8, left.X);
        Assert.Equal(8, left.Y);
        Assert.Equal(1024, left.Height);
        Assert.Equal(left.X + left.Width + 8, right.X);
        Assert.Equal(1920 - 8, right.X + right.Width);
    }

    [Fact]
    public void ComputeTargetRect_QuartersDoNotOverlap()
    {
        var tl = WindowSnapService.ComputeTargetRect(SnapLayout.TopLeft, 0, 0, 2560, 1400, gapPx: 10);
        var br = WindowSnapService.ComputeTargetRect(SnapLayout.BottomRight, 0, 0, 2560, 1400, gapPx: 10);

        Assert.True(tl.X + tl.Width + 10 == br.X);
        Assert.True(tl.Y + tl.Height + 10 == br.Y);
        Assert.Equal(2550, br.X + br.Width);
        Assert.Equal(1390, br.Y + br.Height);
    }

    [Fact]
    public void ComputeTargetRect_CenterLargeIsCenteredInsideOffsetMonitor()
    {
        var c = WindowSnapService.ComputeTargetRect(SnapLayout.CenterLarge, 1920, 0, 3840, 1080);

        int centerX = c.X + (c.Width / 2);
        int centerY = c.Y + (c.Height / 2);
        Assert.InRange(centerX, 1920 + 958, 1920 + 962);
        Assert.InRange(centerY, 538, 542);
    }

    [Fact]
    public void ComputeTargetRect_MaximizeFillsExactWorkArea()
    {
        var max = WindowSnapService.ComputeTargetRect(SnapLayout.Maximize, 0, 40, 1920, 1080);
        Assert.Equal(new SnapRect(0, 40, 1920, 1040), max);
    }
}
