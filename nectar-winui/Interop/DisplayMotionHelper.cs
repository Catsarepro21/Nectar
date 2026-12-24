using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace Nectar.WinUI.Interop;

public enum NectarGlassAppearance
{
    Adaptive = 0,
    LightGlass = 1,
    DarkGlass = 2
}

public sealed record DisplayTimingSnapshot(
    double RefreshRateHz,
    double FrameBudgetMs,
    bool ReducedMotionEnabled,
    bool IsHighRefresh);

/// <summary>
/// Queries actual DWM display composition timing (60/120/144/180 Hz) via
/// DwmGetCompositionTimingInfo(NULL, ...) and Windows reduced-motion preferences,
/// plus provides calibrated Liquid Glass Light/Dark/Adaptive DesktopAcrylic presets.
/// </summary>
public static class DisplayMotionHelper
{
    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;

    public static DisplayTimingSnapshot QueryPrimaryDisplayTiming()
    {
        double hz = 60.0;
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
        return new DisplayTimingSnapshot(hz, budgetMs, !animationsEnabled, hz >= 119.0);
    }

    /// <summary>
    /// Applies calibrated Light Glass or Dark Glass material parameters to a DesktopAcrylicController.
    /// Explicitly re-applies all four properties on every theme switch so WinUI 3's custom-tint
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
