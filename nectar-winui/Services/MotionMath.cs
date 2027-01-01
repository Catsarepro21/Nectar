using System;

namespace Nectar.WinUI.Services;

/// <summary>
/// Pure-C# math primitives for Liquid Glass geometry, Gaussian dock magnification,
/// shortest-arc orbital interpolation, elastic overscroll stretch, album-art ambient tinting,
/// and reduced-motion duration gating. Linked into both Nectar.WinUI and Nectar.WinUI.Tests.
/// </summary>
public static class MotionMath
{
    /// <summary>
    /// Computes an Apple-style concentric inner corner radius: max(minRadius, outerRadius - padding).
    /// </summary>
    public static double ConcentricRadius(double outerRadius, double padding, double minRadius = 4.0)
    {
        if (double.IsNaN(outerRadius) || double.IsInfinity(outerRadius)) return Math.Max(0.0, minRadius);
        if (double.IsNaN(padding) || double.IsInfinity(padding)) padding = 0.0;
        if (double.IsNaN(minRadius) || double.IsInfinity(minRadius)) minRadius = 4.0;
        return Math.Max(minRadius, outerRadius - Math.Max(0.0, padding));
    }

    /// <summary>
    /// Continuous Gaussian magnification curve for macOS-style dock hover wave:
    /// scale = 1 + peakBoost * exp(-(dx^2) / (2 * sigma^2)).
    /// </summary>
    public static double GaussianMagnification(double dx, double peakBoost, double sigma)
    {
        if (peakBoost <= 0.0 || sigma <= 0.0 || double.IsNaN(dx) || double.IsInfinity(dx))
        {
            return 1.0;
        }
        double exponent = -(dx * dx) / (2.0 * sigma * sigma);
        return 1.0 + peakBoost * Math.Exp(exponent);
    }

    /// <summary>
    /// Continuous Gaussian upward lift (in DIP) paired with dock magnification.
    /// </summary>
    public static double GaussianLiftDip(double dx, double maxLiftDip, double sigma)
    {
        if (maxLiftDip <= 0.0 || sigma <= 0.0 || double.IsNaN(dx) || double.IsInfinity(dx))
        {
            return 0.0;
        }
        double exponent = -(dx * dx) / (2.0 * sigma * sigma);
        return maxLiftDip * Math.Exp(exponent);
    }

    /// <summary>
    /// Computes shortest-arc angular delta in radians within (-PI, PI].
    /// </summary>
    public static double ShortestArcDeltaRadians(double fromRad, double toRad)
    {
        if (double.IsNaN(fromRad) || double.IsNaN(toRad) || double.IsInfinity(fromRad) || double.IsInfinity(toRad))
        {
            return 0.0;
        }
        const double twoPi = Math.PI * 2.0;
        double diff = (toRad - fromRad) % twoPi;
        if (diff > Math.PI) diff -= twoPi;
        else if (diff <= -Math.PI) diff += twoPi;
        return diff;
    }

    /// <summary>
    /// Interpolates along the shortest circular arc between two angles in radians.
    /// </summary>
    public static double InterpolateAngleRadians(double fromRad, double toRad, double t)
    {
        double clamped = Math.Clamp(double.IsNaN(t) ? 0.0 : t, 0.0, 1.0);
        return fromRad + ShortestArcDeltaRadians(fromRad, toRad) * clamped;
    }

    /// <summary>
    /// Computes shortest-arc angular delta in degrees within (-180, 180].
    /// </summary>
    public static double ShortestArcDeltaDegrees(double fromDeg, double toDeg)
    {
        if (double.IsNaN(fromDeg) || double.IsNaN(toDeg) || double.IsInfinity(fromDeg) || double.IsInfinity(toDeg))
        {
            return 0.0;
        }
        double diff = (toDeg - fromDeg) % 360.0;
        if (diff > 180.0) diff -= 360.0;
        else if (diff <= -180.0) diff += 360.0;
        return diff;
    }

    /// <summary>
    /// Returns TimeSpan.Zero when reduced motion is enabled or baseDuration is non-positive.
    /// </summary>
    public static TimeSpan ResolveReducedMotionDuration(TimeSpan baseDuration, bool reducedMotionEnabled)
    {
        if (reducedMotionEnabled || baseDuration <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }
        return baseDuration;
    }

    /// <summary>
    /// Asymptotic rubber-band capsule stretch (1.0 -> maxStretch) when nudging volume/brightness at 0% or 100%.
    /// </summary>
    public static float ComputeRubberBandStretch(int overPushCount, float maxStretch = 1.045f)
    {
        if (overPushCount <= 0 || maxStretch <= 1.0f) return 1.0f;
        float delta = maxStretch - 1.0f;
        return 1.0f + delta * (1.0f - MathF.Exp(-0.85f * overPushCount));
    }

    /// <summary>
    /// Extracts a muted dominant RGB accent from an RGBA8 pixel buffer (e.g., 16x16 downsampled album art),
    /// prioritizing colorful pixels while avoiding harsh neon clipping. Zero allocations.
    /// </summary>
    public static (byte R, byte G, byte B, bool HasColor) ExtractDominantRgb(ReadOnlySpan<byte> rgbaPixels)
    {
        if (rgbaPixels.Length < 4) return (0, 0, 0, false);

        double sumR = 0, sumG = 0, sumB = 0, totalWeight = 0;
        for (int i = 0; i + 3 < rgbaPixels.Length; i += 4)
        {
            byte a = rgbaPixels[i + 3];
            if (a < 64) continue;

            byte r = rgbaPixels[i];
            byte g = rgbaPixels[i + 1];
            byte b = rgbaPixels[i + 2];

            int max = Math.Max(r, Math.Max(g, b));
            int min = Math.Min(r, Math.Min(g, b));
            double lum = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
            double sat = max > 0 ? (double)(max - min) / max : 0.0;

            // Favor vivid mid-tone pixels; softly downweight near-black or blown-out white.
            double lumWeight = (lum is < 0.08 or > 0.94) ? 0.15 : 1.0;
            double weight = (0.2 + sat * 2.4) * lumWeight * (a / 255.0);
            sumR += r * weight;
            sumG += g * weight;
            sumB += b * weight;
            totalWeight += weight;
        }

        if (totalWeight <= 0.001) return (0, 0, 0, false);

        byte outR = (byte)Math.Clamp((int)Math.Round(sumR / totalWeight), 0, 255);
        byte outG = (byte)Math.Clamp((int)Math.Round(sumG / totalWeight), 0, 255);
        byte outB = (byte)Math.Clamp((int)Math.Round(sumB / totalWeight), 0, 255);
        return (outR, outG, outB, true);
    }
}
