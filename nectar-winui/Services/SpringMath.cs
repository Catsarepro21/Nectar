namespace Nectar.WinUI.Services;

/// <summary>
/// Unconditionally stable implicit damped harmonic oscillator for Apple Dynamic Island
/// style asymmetric spring physics (underdamped expand overshoot, critically damped collapse)
/// and continuous corner-radius morphing. Pure C#, zero allocations.
/// </summary>
public static class SpringMath
{
    public const double ExpandOmega = 17.5;
    public const double ExpandZeta = 0.78;

    public const double MorphOmega = 20.5;
    public const double MorphZeta = 0.85;

    public const double CollapseOmega = 19.5;
    public const double CollapseZeta = 0.98;

    public static void Step(ref double value, ref double velocity, double target, double omega, double zeta, double dt)
    {
        double f = 1.0 + 2.0 * dt * zeta * omega;
        double oo = omega * omega;
        double hoo = dt * oo;
        double hhoo = dt * hoo;
        double detInv = 1.0 / (f + hhoo);
        double detX = f * value + dt * velocity + hhoo * target;
        double detV = velocity + hoo * (target - value);
        value = detX * detInv;
        velocity = detV * detInv;
    }

    /// <summary>
    /// Smoothly morphs the Dynamic Island bottom corner radius between collapsed (13 DIP)
    /// and expanded (22 DIP) using Hermite smoothstep interpolation.
    /// </summary>
    public static double InterpolateCornerRadius(double heightDip)
    {
        double t = Math.Clamp((heightDip - 30.0) / 80.0, 0.0, 1.0);
        double smooth = t * t * (3.0 - 2.0 * t);
        return 13.0 + (22.0 - 13.0) * smooth;
    }
}
