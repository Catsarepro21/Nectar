using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed class GamingModeService
{
    private bool _autoActive;
    private bool _manualOverride;
    private bool _startOrSearchOpen;

    public event EventHandler<bool>? GamingModeChanged;
    public event EventHandler<bool>? StartOrSearchForegroundChanged;

    public bool IsAutoActive => _autoActive;
    public bool IsStartOrSearchOpen => _startOrSearchOpen;
    public bool IsActive => _manualOverride || _autoActive;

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
    /// Evaluates SHQueryUserNotificationState for fullscreen D3D / busy games AND detects
    /// Windows Start Menu / Search foreground transitions for Dock auto-reveal.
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

            // 2. Check fullscreen D3D / Busy game state via SHQueryUserNotificationState
            bool nextAuto = false;
            if (Win32InteropHelper.SHQueryUserNotificationState(out int quns) == 0)
            {
                nextAuto = quns == Win32InteropHelper.QUNS_RUNNING_D3D_FULL_SCREEN
                           || quns == Win32InteropHelper.QUNS_BUSY;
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
        }
        catch { }
    }
}
