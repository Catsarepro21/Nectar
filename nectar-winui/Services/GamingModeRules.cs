namespace Nectar.WinUI.Services;

/// <summary>
/// Pure borderless-fullscreen evaluation rules for GamingModeService (unit-testable without Win32).
/// </summary>
public static class GamingModeRules
{
    public const int MonitorEdgeTolerancePx = 2;
    public const int MaxTitlebarClientInsetPx = 20;

    public static readonly HashSet<string> NonGameProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe",
        "brave.exe",
        "chrome.exe",
        "msedge.exe",
        "firefox.exe",
        "opera.exe",
        "vivaldi.exe",
        "arc.exe",
        "searchhost.exe",
        "startmenuexperiencehost.exe",
        "shellexperiencehost.exe",
        "applicationframehost.exe",
        "lockapp.exe",
        "nectar.exe",
        "code.exe",
        "windowsterminal.exe",
        "powershell.exe",
        "pwsh.exe",
        "discord.exe",
        "obsidian.exe",
        "notion.exe",
        "spotify.exe",
        "vlc.exe",
        "obs64.exe",
        "steamwebhelper.exe"
    };

    /// <summary>
    /// Evaluates whether a foreground window is a genuine borderless fullscreen game.
    /// Uses a ±2 px tolerance against the window's own monitor and checks client-area coverage
    /// rather than rejecting WS_CAPTION/WS_THICKFRAME outright (many Unity/Unreal/DX12 borderless
    /// games retain those style bits while extending their client area across the full monitor).
    /// Standard maximized apps with visible titlebars fail because clientHeight &lt; monHeight - 20 px.
    /// </summary>
    public static bool IsGenuineBorderlessFullscreen(
        string? procName,
        string? className,
        bool isVisible,
        bool isIconic,
        int winLeft,
        int winTop,
        int winRight,
        int winBottom,
        int clientWidth,
        int clientHeight,
        int monLeft,
        int monTop,
        int monRight,
        int monBottom)
    {
        if (string.IsNullOrWhiteSpace(procName) || !isVisible || isIconic) return false;
        if (NonGameProcesses.Contains(procName)) return false;

        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            return false;

        int monWidth = monRight - monLeft;
        int monHeight = monBottom - monTop;
        if (monWidth <= 0 || monHeight <= 0) return false;

        bool coversMonitor =
            winLeft <= monLeft + MonitorEdgeTolerancePx &&
            winTop <= monTop + MonitorEdgeTolerancePx &&
            winRight >= monRight - MonitorEdgeTolerancePx &&
            winBottom >= monBottom - MonitorEdgeTolerancePx;

        if (!coversMonitor) return false;

        bool clientCoversMonitor =
            clientWidth >= monWidth - MonitorEdgeTolerancePx &&
            clientHeight >= monHeight - MaxTitlebarClientInsetPx;

        return clientCoversMonitor;
    }
}
