using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Nectar.WinUI.Services;
using Windows.UI;

namespace Nectar.WinUI.Interop;

public enum NectarGlassAppearance
{
    Adaptive = 0,
    LightGlass = 1,
    DarkGlass = 2
}

public enum GlassSurfaceKind
{
    Notch = 0,
    Dock = 1,
    AltTab = 2,
    Flyout = 3
}

public sealed record DisplayTimingSnapshot(
    double RefreshRateHz,
    double FrameBudgetMs,
    bool ReducedMotionEnabled,
    bool IsHighRefresh,
    bool IsMeasured = false);

/// <summary>
/// Queries actual DWM display composition timing (60/90/120/144/165/180/240 Hz) via
/// DwmGetCompositionTimingInfo(NULL, ...) and Windows reduced-motion preferences,
/// provides calibrated Liquid Glass Light/Dark/Adaptive DesktopAcrylic presets,
/// and drives compositor-native WinUI Composition animations that automatically
/// synchronize to the active monitor's VSync without fixed UI-thread timers.
/// </summary>
public static class DisplayMotionHelper
{
    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;
    private static int _compositorBoostRefCount;

    [DllImport("dcomp.dll", PreserveSig = true)]
    private static extern int DCompositionBoostCompositorClock([MarshalAs(UnmanagedType.Bool)] bool enable);

    /// <summary>
    /// Ref-counted Dynamic Refresh Rate (DRR) / high-refresh compositor clock boost
    /// so 120–240Hz monitors stay locked at full refresh during active GPU springs.
    /// </summary>
    public static void BeginCompositorClockBoost()
    {
        if (Interlocked.Increment(ref _compositorBoostRefCount) == 1)
        {
            try { _ = DCompositionBoostCompositorClock(true); } catch { }
        }
    }

    public static void EndCompositorClockBoost()
    {
        int next = Interlocked.Decrement(ref _compositorBoostRefCount);
        if (next <= 0)
        {
            Interlocked.Exchange(ref _compositorBoostRefCount, 0);
            try { _ = DCompositionBoostCompositorClock(false); } catch { }
        }
    }

    public static DisplayTimingSnapshot QueryPrimaryDisplayTiming()
    {
        double hz = 60.0;
        bool isMeasured = false;
        try
        {
            var info = new DWM_TIMING_INFO { cbSize = (uint)Marshal.SizeOf<DWM_TIMING_INFO>() };
            if (DwmGetCompositionTimingInfo(IntPtr.Zero, ref info) == 0
                && info.rateRefresh.uiDenominator > 0
                && info.rateRefresh.uiNumerator > 0)
            {
                double measured = (double)info.rateRefresh.uiNumerator / info.rateRefresh.uiDenominator;
                if (measured is >= 24.0 and <= 540.0)
                {
                    hz = Math.Round(measured, 2);
                    isMeasured = true;
                }
            }
        }
        catch { }

        bool animationsEnabled = true;
        try
        {
            if (SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, out bool enabled, 0))
            {
                animationsEnabled = enabled;
            }
        }
        catch { }

        double budgetMs = Math.Round(1000.0 / Math.Max(24.0, hz), 2);
        return new DisplayTimingSnapshot(hz, budgetMs, !animationsEnabled, hz >= 119.0, isMeasured);
    }

    /// <summary>
    /// Computes an accessible, refresh-aware transition duration.
    /// Returns TimeSpan.Zero when Windows Reduced Motion is active; otherwise tightens
    /// durations slightly on high-refresh displays (120–240 Hz) for crisp feel without
    /// ever creating a fixed polling loop.
    /// </summary>
    public static bool IsReducedMotionEnabled() => QueryPrimaryDisplayTiming().ReducedMotionEnabled;

    public static TimeSpan ComputeTransitionDuration(TimeSpan baseDuration, DisplayTimingSnapshot? timing = null)
    {
        var snap = timing ?? QueryPrimaryDisplayTiming();
        if (snap.ReducedMotionEnabled || baseDuration <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        double scale = snap.RefreshRateHz switch
        {
            >= 175.0 => 0.85,
            >= 119.0 => 0.92,
            _ => 1.0
        };
        return TimeSpan.FromMilliseconds(Math.Max(16.0, baseDuration.TotalMilliseconds * scale));
    }

    /// <summary>
    /// Determines whether a GlassPresetSpec represents a light surface based on luminance.
    /// </summary>
    public static ElementTheme ResolveEffectiveTheme(GlassPresetSpec spec)
    {
        double luminance = (0.2126 * spec.TintColor.R + 0.7152 * spec.TintColor.G + 0.0722 * spec.TintColor.B) / 255.0;
        return luminance >= 0.55 ? ElementTheme.Light : ElementTheme.Dark;
    }

    /// <summary>
    /// Applies calibrated Light Glass or Dark Glass material parameters to a DesktopAcrylicController.
    /// Explicitly re-applies all properties on every theme switch so WinUI 3's custom-tint
    /// lock behavior never leaves stale Light/Dark colors behind.
    /// </summary>
    public static void ApplyLiquidGlassMaterial(
        DesktopAcrylicController controller,
        ElementTheme effectiveTheme,
        bool lightweightMode = false)
    {
        bool isLight = effectiveTheme == ElementTheme.Light;
        controller.Kind = lightweightMode ? DesktopAcrylicKind.Base : DesktopAcrylicKind.Thin;

        if (isLight)
        {
            controller.TintColor = Color.FromArgb(255, 246, 248, 252);
            controller.FallbackColor = Color.FromArgb(255, 240, 243, 249);
            controller.TintOpacity = lightweightMode ? 0.82f : 0.42f;
            controller.LuminosityOpacity = lightweightMode ? 0.90f : 0.72f;
        }
        else
        {
            controller.TintColor = Color.FromArgb(255, 14, 17, 24);
            controller.FallbackColor = Color.FromArgb(255, 11, 13, 18);
            controller.TintOpacity = lightweightMode ? 0.86f : 0.56f;
            controller.LuminosityOpacity = lightweightMode ? 0.92f : 0.78f;
        }
    }

    /// <summary>
    /// Applies a Nectar GlassPresetSpec to a DesktopAcrylicController and its SystemBackdropConfiguration,
    /// keeping Light/Dark theme flags synchronized and downgrading to DesktopAcrylicKind.Base when
    /// lightweightMode (Gaming/Streaming) is active.
    /// </summary>
    public static void ApplyLiquidGlassMaterial(
        DesktopAcrylicController controller,
        SystemBackdropConfiguration? backdropConfig,
        GlassPresetSpec spec,
        bool useDockSurface = false,
        bool lightweightMode = false)
    {
        ElementTheme effectiveTheme = ResolveEffectiveTheme(spec);
        if (backdropConfig is not null)
        {
            backdropConfig.Theme = effectiveTheme == ElementTheme.Light
                ? SystemBackdropTheme.Light
                : SystemBackdropTheme.Dark;
        }

        controller.Kind = lightweightMode ? DesktopAcrylicKind.Base : DesktopAcrylicKind.Thin;
        controller.TintColor = spec.TintColor;
        controller.FallbackColor = spec.FallbackColor;
        controller.TintOpacity = lightweightMode
            ? Math.Max(0.82f, useDockSurface ? spec.DockTintOpacity : spec.NotchTintOpacity)
            : (useDockSurface ? spec.DockTintOpacity : spec.NotchTintOpacity);
        controller.LuminosityOpacity = lightweightMode
            ? Math.Max(0.90f, useDockSurface ? spec.DockLuminosityOpacity : spec.NotchLuminosityOpacity)
            : (useDockSurface ? spec.DockLuminosityOpacity : spec.NotchLuminosityOpacity);
    }

    /// <summary>
    /// Unified surface-aware Liquid Glass material applicator for all translucent shell windows
    /// (Notch, Dock, AltTab, Flyouts/RadialRing).
    /// </summary>
    public static void ApplyLiquidGlassMaterial(
        DesktopAcrylicController controller,
        SystemBackdropConfiguration? backdropConfig,
        GlassPresetSpec spec,
        GlassSurfaceKind surface,
        bool lightweightMode = false)
    {
        ElementTheme effectiveTheme = ResolveEffectiveTheme(spec);
        if (backdropConfig is not null)
        {
            backdropConfig.Theme = effectiveTheme == ElementTheme.Light
                ? SystemBackdropTheme.Light
                : SystemBackdropTheme.Dark;
        }

        float baseTint = surface switch
        {
            GlassSurfaceKind.Dock => spec.DockTintOpacity,
            GlassSurfaceKind.AltTab => spec.AltTabTintOpacity,
            GlassSurfaceKind.Flyout => Math.Clamp(spec.DockTintOpacity * 0.84f, 0.44f, 0.72f),
            _ => spec.NotchTintOpacity
        };
        float baseLum = surface switch
        {
            GlassSurfaceKind.Dock => spec.DockLuminosityOpacity,
            GlassSurfaceKind.AltTab => spec.AltTabLuminosityOpacity,
            GlassSurfaceKind.Flyout => Math.Clamp(spec.DockLuminosityOpacity * 0.94f, 0.68f, 0.86f),
            _ => spec.NotchLuminosityOpacity
        };

        controller.Kind = lightweightMode ? DesktopAcrylicKind.Base : DesktopAcrylicKind.Thin;
        controller.TintColor = spec.TintColor;
        controller.FallbackColor = spec.FallbackColor;
        controller.TintOpacity = lightweightMode ? Math.Max(0.82f, baseTint) : baseTint;
        controller.LuminosityOpacity = lightweightMode ? Math.Max(0.90f, baseLum) : baseLum;
    }

    /// <summary>
    /// Runs an interruptible GPU compositor-driven opacity transition on any UIElement at native
    /// display refresh rate (60–240 Hz), snapping immediately when Reduced Motion is enabled.
    /// </summary>
    public static void AnimateElementOpacity(UIElement element, float targetOpacity, TimeSpan baseDuration)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var duration = ComputeTransitionDuration(baseDuration);
            if (duration <= TimeSpan.Zero)
            {
                visual.StopAnimation("Opacity");
                visual.Opacity = targetOpacity;
                element.Opacity = targetOpacity;
                return;
            }

            element.Opacity = 1.0;
            var compositor = visual.Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(
                new System.Numerics.Vector2(0.22f, 1.0f),
                new System.Numerics.Vector2(0.36f, 1.0f));
            var anim = compositor.CreateScalarKeyFrameAnimation();
            anim.Duration = duration;
            // Omit 0f keyframe so WinUI Composition interpolates seamlessly from current visual opacity
            anim.InsertKeyFrame(1.0f, targetOpacity, easing);
            visual.StartAnimation("Opacity", anim);
        }
        catch
        {
            element.Opacity = targetOpacity;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UNSIGNED_RATIO
    {
        public uint uiNumerator;
        public uint uiDenominator;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct DWM_TIMING_INFO
    {
        public uint cbSize;
        public UNSIGNED_RATIO rateRefresh;
        public ulong qpcRefreshPeriod;
        public UNSIGNED_RATIO rateCompose;
        public ulong qpcVBlank;
        public ulong cRefresh;
        public uint cDXRefresh;
        public ulong qpcCompose;
        public ulong cFrame;
        public uint cDXPresent;
        public ulong cRefreshFrame;
        public ulong cFrameSubmitted;
        public uint cDXPresentSubmitted;
        public ulong cFrameConfirmed;
        public uint cDXPresentConfirmed;
        public ulong cRefreshConfirmed;
        public uint cDXRefreshConfirmed;
        public ulong cFramesLate;
        public uint cFramesOutstanding;
        public ulong cFrameDisplayed;
        public ulong qpcFrameDisplayed;
        public ulong cRefreshFrameDisplayed;
        public ulong cFrameComplete;
        public ulong qpcFrameComplete;
        public ulong cFramePending;
        public ulong qpcFramePending;
        public ulong cFramesDisplayed;
        public ulong cFramesComplete;
        public ulong cFramesPending;
        public ulong cFramesAvailable;
        public ulong cFramesDropped;
        public ulong cFramesMissed;
        public ulong cRefreshNextDisplayed;
        public ulong cRefreshNextPresented;
        public ulong cRefreshesDisplayed;
        public ulong cRefreshesPresented;
        public ulong cRefreshStarted;
        public ulong cPixelsReceived;
        public ulong cPixelsDrawn;
        public ulong cBuffersEmpty;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, ref DWM_TIMING_INFO pTimingInfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, out bool pvParam, uint fWinIni);
}
