namespace Nectar.WinUI.Services;

public readonly record struct PhoneRect(int Left, int Top, int Width, int Height)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;
    public bool Valid => Width > 0 && Height > 0;
}

public static class PhoneHandoffMath
{
    public const double MinimumScale = 0.88;
    public const int DurationMs = 240;

    public static bool UseProxy(bool reducedMotion, bool gaming) => !reducedMotion && !gaming;

    // Normalized damped oscillator. Clamp the last sample exactly to the target so a
    // subsequent atomic swap cannot introduce a one-pixel jump.
    public static double Progress(double t, bool dismiss)
    {
        t = Math.Clamp(t, 0, 1);
        if (t is 0 or 1) return t;
        double zeta = dismiss ? SpringMath.CollapseZeta : SpringMath.ExpandZeta;
        const double omegaTime = 7.0;
        double wd = Math.Sqrt(1 - zeta * zeta);
        double Response(double x) => 1 - Math.Exp(-zeta * omegaTime * x) *
            (Math.Cos(wd * omegaTime * x) + zeta / wd * Math.Sin(wd * omegaTime * x));
        return Math.Clamp(Response(t) / Response(1), 0, 1);
    }

    public static PhoneRect Interpolate(PhoneRect from, PhoneRect to, double progress)
    {
        progress = Math.Clamp(progress, 0, 1);
        int Lerp(int a, int b) => (int)Math.Round(a + ((double)b - a) * progress);
        return new(Lerp(from.Left, to.Left), Lerp(from.Top, to.Top),
            Math.Max(1, Lerp(from.Width, to.Width)), Math.Max(1, Lerp(from.Height, to.Height)));
    }

    public static PhoneRect NearAnchor(PhoneRect trigger, PhoneRect target, PhoneRect work)
    {
        int w = Math.Min(work.Width, Math.Max(1, (int)Math.Round(target.Width * MinimumScale)));
        int h = Math.Min(work.Height, Math.Max(1, (int)Math.Round(target.Height * MinimumScale)));
        int x = trigger.Left + trigger.Width / 2 - w / 2;
        // The top notch grows down; a dock anchor grows up.
        int y = trigger.Top + trigger.Height / 2 < work.Top + work.Height / 2 ? trigger.Bottom : trigger.Top - h;
        return new(Math.Clamp(x, work.Left, work.Right - w), Math.Clamp(y, work.Top, work.Bottom - h), w, h);
    }
}

/// <summary>Owns only the cloak we requested. Even a partially failed acquisition is released.</summary>
public sealed class PhoneCloakLease : IDisposable
{
    private readonly object _gate = new();
    private Func<bool, bool>? _set;
    public PhoneCloakLease(Func<bool, bool> set) => _set = set;
    public bool TryAcquire()
    {
        lock (_gate)
        {
            if (_set is null) return false;
            try { return _set(true); }
            catch { return false; }
        }
    }
    public void Dispose()
    {
        lock (_gate)
        {
            var set = _set;
            if (set is null) return;
            _set = null;
            // Retry transient DWM failure once. Never throw out of cleanup.
            for (int attempt = 0; attempt < 2; attempt++)
                try { if (set(false)) break; } catch { }
        }
    }
}
