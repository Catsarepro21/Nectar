namespace Nectar.WinUI.Services;

public sealed record UnifiedBrightnessSplit(
    int UnifiedLevel,
    int HardwarePercent,
    double VeilOpacity,
    byte VeilAlphaByte,
    bool IsSubZero);

public sealed record DdcInputOption(byte VcpCode, string Label);

/// <summary>
/// Pure-C# math and I2C throttling helpers for Nectar's Sub-Zero Dimmer &amp; Unified DDC/CI Edge Slider.
/// Unified range: -80 (deepest safe software obsidian veil at 0% hardware) to +100 (full hardware brightness).
/// </summary>
public static class DisplayBrightnessEngine
{
    public const int MinUnifiedLevel = -80;
    public const int MaxUnifiedLevel = 100;
    public const double MaxSafeVeilOpacity = 0.80;

    // Standard MCCS VCP code 0x60 (Input Source)
    public const byte VcpInputSourceCode = 0x60;

    public static readonly IReadOnlyList<DdcInputOption> StandardInputSources =
    [
        new(0x0F, "DP 1"),
        new(0x10, "DP 2"),
        new(0x11, "HDMI 1"),
        new(0x12, "HDMI 2"),
        new(0x1B, "USB-C")
    ];

    public static int ClampUnifiedLevel(int level)
        => Math.Clamp(level, MinUnifiedLevel, MaxUnifiedLevel);

    /// <summary>
    /// Splits a unified brightness level (-80..100) into hardware DDC/CI percent (0..100)
    /// and software Sub-Zero Obsidian Veil opacity (0.0..0.80, never fully blacking out the display).
    /// </summary>
    public static UnifiedBrightnessSplit SplitUnifiedLevel(int unifiedLevel)
    {
        int clamped = ClampUnifiedLevel(unifiedLevel);
        if (clamped >= 0)
        {
            return new UnifiedBrightnessSplit(
                UnifiedLevel: clamped,
                HardwarePercent: clamped,
                VeilOpacity: 0.0,
                VeilAlphaByte: 0,
                IsSubZero: false);
        }

        double ratio = Math.Abs(clamped) / (double)Math.Abs(MinUnifiedLevel);
        double veilOpacity = Math.Round(ratio * MaxSafeVeilOpacity, 4);
        byte alpha = (byte)Math.Clamp((int)Math.Round(veilOpacity * 255.0), 0, 204);
        return new UnifiedBrightnessSplit(
            UnifiedLevel: clamped,
            HardwarePercent: 0,
            VeilOpacity: veilOpacity,
            VeilAlphaByte: alpha,
            IsSubZero: true);
    }

    /// <summary>
    /// Maps a vertical capsule pointer position (0 = top, trackHeight = bottom) to the unified -80..100 level.
    /// </summary>
    public static int LevelFromTrackY(double y, double trackHeight)
    {
        if (trackHeight <= 0) return 50;
        double normalized = 1.0 - Math.Clamp(y / trackHeight, 0.0, 1.0);
        int raw = (int)Math.Round(MinUnifiedLevel + normalized * (MaxUnifiedLevel - MinUnifiedLevel));
        return ClampUnifiedLevel(raw);
    }

    /// <summary>
    /// Maps a unified -80..100 level to a 0..1 fill ratio for the vertical edge slider capsule.
    /// </summary>
    public static double FillRatioFromLevel(int unifiedLevel)
    {
        int clamped = ClampUnifiedLevel(unifiedLevel);
        return (clamped - MinUnifiedLevel) / (double)(MaxUnifiedLevel - MinUnifiedLevel);
    }

    public static string FormatLevelReadout(int unifiedLevel)
    {
        int clamped = ClampUnifiedLevel(unifiedLevel);
        return clamped < 0 ? $"{clamped}" : $"{clamped}";
    }

    public static string GetInputSourceLabel(byte vcpValue)
    {
        foreach (var opt in StandardInputSources)
        {
            if (opt.VcpCode == vcpValue) return opt.Label;
        }
        return $"Input 0x{vcpValue:X2}";
    }
}

/// <summary>
/// Coalesces rapid slider scrubs so hardware DDC/CI I2C writes never flood or lock up a monitor.
/// </summary>
public sealed class DdcWriteThrottler
{
    private readonly long _minIntervalMs;
    private long _lastDispatchMs = long.MinValue;
    private int? _lastDispatchedValue;

    public DdcWriteThrottler(long minIntervalMs = 65)
    {
        _minIntervalMs = Math.Max(16, minIntervalMs);
    }

    public bool ShouldDispatch(int hardwarePercent, long nowMs, bool force = false)
    {
        int clamped = Math.Clamp(hardwarePercent, 0, 100);
        if (!force && _lastDispatchedValue == clamped) return false;
        if (!force && _lastDispatchMs != long.MinValue && (nowMs - _lastDispatchMs) < _minIntervalMs) return false;

        _lastDispatchedValue = clamped;
        _lastDispatchMs = nowMs;
        return true;
    }

    public void Reset()
    {
        _lastDispatchMs = long.MinValue;
        _lastDispatchedValue = null;
    }
}
