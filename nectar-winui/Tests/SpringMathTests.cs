using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class SpringMathTests
{
    [Fact]
    public void ExpandSpringHasControlledAppleOvershootAndSettles()
    {
        double v = 160.0;
        double vel = 0.0;
        double target = 580.0;
        double maxSeen = v;

        for (int i = 0; i < 60; i++)
        {
            SpringMath.Step(ref v, ref vel, target, SpringMath.ExpandOmega, SpringMath.ExpandZeta, 1.0 / 60.0);
            if (v > maxSeen) maxSeen = v;
        }

        Assert.True(maxSeen > target + 2.0, $"Expected organic overshoot past {target}, got max {maxSeen:F2}");
        Assert.True(maxSeen < target + 20.0, $"Overshoot {maxSeen - target:F2} exceeded safe headroom");
        Assert.InRange(v, target - 0.5, target + 0.5);
    }

    [Fact]
    public void CollapseSpringSettlesCleanlyWithoutBounce()
    {
        double v = 580.0;
        double vel = 0.0;
        double target = 160.0;
        double minSeen = v;

        for (int i = 0; i < 60; i++)
        {
            SpringMath.Step(ref v, ref vel, target, SpringMath.CollapseOmega, SpringMath.CollapseZeta, 1.0 / 60.0);
            if (v < minSeen) minSeen = v;
        }

        Assert.True(minSeen >= target - 1.5, $"Collapse spring bounced too far below target: {minSeen:F2}");
        Assert.InRange(v, target - 0.5, target + 0.5);
    }

    [Fact]
    public void SpringRemainsStableUnderFrameDrops()
    {
        double v = 30.0;
        double vel = 0.0;
        double target = 300.0;

        for (int i = 0; i < 40; i++)
        {
            SpringMath.Step(ref v, ref vel, target, SpringMath.ExpandOmega, SpringMath.ExpandZeta, 0.033);
            Assert.False(double.IsNaN(v) || double.IsInfinity(v));
        }

        Assert.InRange(v, target - 1.0, target + 1.0);
    }

    [Fact]
    public void CornerRadiusInterpolatesSmoothly()
    {
        Assert.Equal(13.0, SpringMath.InterpolateCornerRadius(30.0), 3);
        Assert.Equal(22.0, SpringMath.InterpolateCornerRadius(110.0), 3);
        double mid = SpringMath.InterpolateCornerRadius(70.0);
        Assert.Equal(17.5, mid, 3);
        Assert.Equal(13.0, SpringMath.InterpolateCornerRadius(10.0), 3);
        Assert.Equal(22.0, SpringMath.InterpolateCornerRadius(320.0), 3);
    }
}
