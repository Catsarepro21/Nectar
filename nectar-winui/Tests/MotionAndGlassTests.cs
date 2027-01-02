using System;
using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class MotionAndGlassTests
{
    [Theory]
    [InlineData(22.0, 8.0, 4.0, 14.0)]
    [InlineData(14.0, 8.0, 4.0, 6.0)]
    [InlineData(10.0, 12.0, 4.0, 4.0)]
    [InlineData(20.0, 0.0, 4.0, 20.0)]
    public void ConcentricRadius_ComputesOuterMinusPaddingWithFloor(
        double outer, double padding, double minRadius, double expected)
    {
        double actual = MotionMath.ConcentricRadius(outer, padding, minRadius);
        Assert.Equal(expected, actual, precision: 6);
    }

    [Fact]
    public void ConcentricRadius_HandlesNaNAndInfinitySafely()
    {
        Assert.Equal(4.0, MotionMath.ConcentricRadius(double.NaN, 6.0), precision: 6);
        Assert.Equal(4.0, MotionMath.ConcentricRadius(double.PositiveInfinity, 6.0), precision: 6);
        Assert.Equal(16.0, MotionMath.ConcentricRadius(16.0, double.NaN), precision: 6);
    }

    [Fact]
    public void GaussianMagnification_PeaksAtZeroAndDecaysSymmetrically()
    {
        double peak = MotionMath.GaussianMagnification(0.0, peakBoost: 0.22, sigma: 68.0);
        double left = MotionMath.GaussianMagnification(-48.0, peakBoost: 0.22, sigma: 68.0);
        double right = MotionMath.GaussianMagnification(48.0, peakBoost: 0.22, sigma: 68.0);
        double far = MotionMath.GaussianMagnification(240.0, peakBoost: 0.22, sigma: 68.0);

        Assert.Equal(1.22, peak, precision: 6);
        Assert.Equal(left, right, precision: 6);
        Assert.True(left > 1.0 && left < peak);
        Assert.True(far > 1.0 && far < left);
        Assert.Equal(1.0, MotionMath.GaussianMagnification(0.0, peakBoost: 0.22, sigma: 0.0), precision: 6);
    }

    [Fact]
    public void GaussianLiftDip_PeaksAtCenterAndDecaysSmoothly()
    {
        double center = MotionMath.GaussianLiftDip(0.0, maxLiftDip: 5.0, sigma: 68.0);
        double neighbor = MotionMath.GaussianLiftDip(48.0, maxLiftDip: 5.0, sigma: 68.0);
        Assert.Equal(5.0, center, precision: 6);
        Assert.True(neighbor > 0.0 && neighbor < center);
        Assert.Equal(0.0, MotionMath.GaussianLiftDip(10.0, maxLiftDip: 5.0, sigma: -1.0), precision: 6);
    }

    [Fact]
    public void ShortestArcRadians_WrapsAcrossPiBoundaryWithoutLongChord()
    {
        double from = 170.0 * Math.PI / 180.0;
        double to = -170.0 * Math.PI / 180.0;
        double delta = MotionMath.ShortestArcDeltaRadians(from, to);

        Assert.Equal(20.0 * Math.PI / 180.0, delta, precision: 6);

        double mid = MotionMath.InterpolateAngleRadians(from, to, 0.5);
        Assert.Equal(Math.PI, mid, precision: 6);
    }

    [Theory]
    [InlineData(350.0, 10.0, 20.0)]
    [InlineData(10.0, 350.0, -20.0)]
    [InlineData(0.0, 180.0, 180.0)]
    public void ShortestArcDegrees_ReturnsMinimalSignedDelta(double fromDeg, double toDeg, double expectedDeg)
    {
        Assert.Equal(expectedDeg, MotionMath.ShortestArcDeltaDegrees(fromDeg, toDeg), precision: 6);
    }

    [Fact]
    public void ReducedMotion_AlwaysReturnsZeroDuration()
    {
        Assert.Equal(TimeSpan.Zero, MotionMath.ResolveReducedMotionDuration(TimeSpan.FromMilliseconds(180), reducedMotionEnabled: true));
        Assert.Equal(TimeSpan.Zero, MotionMath.ResolveReducedMotionDuration(TimeSpan.Zero, reducedMotionEnabled: false));
        Assert.Equal(TimeSpan.FromMilliseconds(180), MotionMath.ResolveReducedMotionDuration(TimeSpan.FromMilliseconds(180), reducedMotionEnabled: false));
    }

    [Fact]
    public void RubberBandStretch_MonotonicAndAsymptoticallyBounded()
    {
        float s0 = MotionMath.ComputeRubberBandStretch(0, 1.045f);
        float s1 = MotionMath.ComputeRubberBandStretch(1, 1.045f);
        float s5 = MotionMath.ComputeRubberBandStretch(5, 1.045f);

        Assert.Equal(1.0f, s0, precision: 5);
        Assert.True(s1 > 1.0f && s1 < s5);
        Assert.True(s5 < 1.045f);
    }

    [Fact]
    public void ExtractDominantRgb_IgnoresTransparentPixelsAndFindsAccent()
    {
        byte[] pixels =
        [
            0, 0, 0, 0,
            20, 120, 220, 255,
            20, 120, 220, 255,
            10, 10, 10, 0
        ];
        var (r, g, b, hasColor) = MotionMath.ExtractDominantRgb(pixels);
        Assert.True(hasColor);
        Assert.Equal(20, r);
        Assert.Equal(120, g);
        Assert.Equal(220, b);
    }
}
