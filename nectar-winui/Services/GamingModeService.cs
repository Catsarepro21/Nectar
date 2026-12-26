using System.Text;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed class GamingModeService
{
    private static readonly HashSet<string> NonGameProcesses = new(StringComparer.OrdinalIgnoreCase)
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

    private bool _autoActive;
    private bool _manualOverride;
    private bool _streamingActive;
    private bool _startOrSearchOpen;

    public event EventHandler<bool>? GamingModeChanged;
    public event EventHandler<bool>? StartOrSearchForegroundChanged;
    public event EventHandler<IntPtr>? ForegroundWindowChanged;

    public bool IsAutoActive => _autoActive;
    public bool IsStartOrSearchOpen => _startOrSearchOpen;
    public bool IsActualGamingActive => _manualOverride || _autoActive;
    public bool IsActive => IsActualGamingActive || _streamingActive;

    public void SetStreamingSuppression(bool streamingActive)
    {
        bool prev = IsActive;
        _streamingActive = streamingActive;
        bool next = IsActive;
        if (prev != next) GamingModeChanged?.Invoke(this, next);
    }

    public bool ManualOverride
    {
        get => _manualOverride;
        set
        {
            if (_manualOverride == value) return;
            bool wasActive = IsActive;
            _manualOverride = value;
            if (IsActive != wasActive)
            {
                GamingModeChanged?.Invoke(this, IsActive);
            }
        }
    }

    /// <summary>
    /// Called strictly from DockService's existing EVENT_SYSTEM_FOREGROUND WinEventHook (zero polling).
    /// Evaluates true D3D fullscreen OR genuine borderless fullscreen non-shell/non-browser apps,
    /// and detects Windows Start Menu / Search foreground transitions for Dock auto-reveal.
    /// </summary>
    public void OnForegroundWindowChanged(IntPtr hwnd)
    {
        try
        {
            // 1. Check Start Menu / Windows Search foreground state
            string procName = Win32InteropHelper.GetWindowProcessName(hwnd);
            bool startOpen = procName is "startmenuexperiencehost.exe" or "searchhost.exe";
            if (startOpen != _startOrSearchOpen)
            {
                _startOrSearchOpen = startOpen;
                StartOrSearchForegroundChanged?.Invoke(this, _startOrSearchOpen);
            }

            // 2. Trigger automatic Gaming Mode ONLY on true D3D fullscreen (never generic QUNS_BUSY)
            //    OR when foreground window is a genuine borderless fullscreen non-shell/non-browser app.
            bool nextAuto = false;
            if (Win32InteropHelper.SHQueryUserNotificationState(out int quns) == 0 &&
                quns == Win32InteropHelper.QUNS_RUNNING_D3D_FULL_SCREEN)
            {
                nextAuto = true;
            }
            else if (IsGenuineBorderlessFullscreen(hwnd, procName))
            {
                nextAuto = true;
            }

            if (nextAuto != _autoActive)
            {
                bool wasActive = IsActive;
                _autoActive = nextAuto;
                if (IsActive != wasActive)
                {
                    GamingModeChanged?.Invoke(this, IsActive);
                }
            }

            ForegroundWindowChanged?.Invoke(this, hwnd);
        }
        catch { }
    }

    private static bool IsGenuineBorderlessFullscreen(IntPtr hwnd, string procName)
    {
        if (hwnd == IntPtr.Zero || string.IsNullOrEmpty(procName)) return false;
        if (NonGameProcesses.Contains(procName)) return false;
        if (!Win32InteropHelper.IsWindowVisible(hwnd) || Win32InteropHelper.IsIconic(hwnd)) return false;

        var cls = new StringBuilder(64);
        Win32InteropHelper.GetClassNameW(hwnd, cls, cls.Capacity);
        string className = cls.ToString();
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
        {
            return false;
        }

        long style = Win32InteropHelper.GetWindowLongPtr(hwnd, Win32InteropHelper.GWL_STYLE).ToInt64();
        bool hasCaptionOrBorder = (style & Win32InteropHelper.WS_CAPTION) != 0
                                  || (style & Win32InteropHelper.WS_THICKFRAME) != 0;
        if (hasCaptionOrBorder) return false;

        if (!Win32InteropHelper.GetWindowRect(hwnd, out var rect)) return false;
        var mon = Win32InteropHelper.GetPrimaryMonitorInfo(hwnd);
        if (mon.rcMonitor.Width <= 0 || mon.rcMonitor.Height <= 0) return false;

        return rect.Left <= mon.rcMonitor.Left
               && rect.Top <= mon.rcMonitor.Top
               && rect.Right >= mon.rcMonitor.Right
               && rect.Bottom >= mon.rcMonitor.Bottom;
    }
}
