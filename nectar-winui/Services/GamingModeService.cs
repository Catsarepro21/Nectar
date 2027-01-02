using System.Text;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed class GamingModeService
{
    private const int LocationChangeDebounceMs = 250;

    private readonly object _debounceLock = new();
    private CancellationTokenSource? _locationDebounceCts;
    private IntPtr _lastForegroundHwnd = IntPtr.Zero;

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
    /// Called strictly from DockService's EVENT_SYSTEM_FOREGROUND WinEventHook (zero polling).
    /// Evaluates true D3D fullscreen OR genuine borderless fullscreen non-shell/non-browser apps,
    /// and detects Windows Start Menu / Search foreground transitions for Dock auto-reveal.
    /// </summary>
    public void OnForegroundWindowChanged(IntPtr hwnd)
    {
        _lastForegroundHwnd = hwnd;
        EvaluateForegroundInternal(hwnd, emitForegroundChanged: true);
    }

    /// <summary>
    /// Called from DockService's EVENT_OBJECT_LOCATIONCHANGE hook (filtered strictly to the
    /// foreground HWND's OBJID_WINDOW). Debounces ~250 ms so games that launch windowed and
    /// immediately resize into borderless fullscreen enter Gaming Mode without idle polling.
    /// </summary>
    public void OnForegroundLocationChanged(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        CancellationTokenSource cts;
        lock (_debounceLock)
        {
            try { _locationDebounceCts?.Cancel(); } catch { }
            try { _locationDebounceCts?.Dispose(); } catch { }
            cts = new CancellationTokenSource();
            _locationDebounceCts = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(LocationChangeDebounceMs, cts.Token).ConfigureAwait(false);
                IntPtr fg = Win32InteropHelper.GetForegroundWindow();
                if (fg != IntPtr.Zero && fg == hwnd)
                {
                    EvaluateForegroundInternal(fg, emitForegroundChanged: false);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        });
    }

    /// <summary>
    /// Lightweight on-demand re-evaluation invoked from IslandWindow's existing 300 ms retract check.
    /// </summary>
    public void ReevaluateForeground()
    {
        IntPtr fg = Win32InteropHelper.GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            EvaluateForegroundInternal(fg, emitForegroundChanged: false);
        }
    }

    private void EvaluateForegroundInternal(IntPtr hwnd, bool emitForegroundChanged)
    {
        try
        {
            string procName = Win32InteropHelper.GetWindowProcessName(hwnd);
            bool startOpen = procName is "startmenuexperiencehost.exe" or "searchhost.exe";
            if (startOpen != _startOrSearchOpen)
            {
                _startOrSearchOpen = startOpen;
                StartOrSearchForegroundChanged?.Invoke(this, _startOrSearchOpen);
            }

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

            if (emitForegroundChanged)
            {
                ForegroundWindowChanged?.Invoke(this, hwnd);
            }
        }
        catch { }
    }

    private static bool IsGenuineBorderlessFullscreen(IntPtr hwnd, string procName)
    {
        if (hwnd == IntPtr.Zero || string.IsNullOrEmpty(procName)) return false;
        if (GamingModeRules.NonGameProcesses.Contains(procName)) return false;
        bool isVisible = Win32InteropHelper.IsWindowVisible(hwnd);
        bool isIconic = Win32InteropHelper.IsIconic(hwnd);
        if (!isVisible || isIconic) return false;

        var cls = new StringBuilder(64);
        Win32InteropHelper.GetClassNameW(hwnd, cls, cls.Capacity);
        string className = cls.ToString();

        if (!Win32InteropHelper.GetWindowRect(hwnd, out var rect)) return false;
        if (!Win32InteropHelper.GetClientRect(hwnd, out var client)) return false;
        var mon = Win32InteropHelper.GetPrimaryMonitorInfo(hwnd);

        return GamingModeRules.IsGenuineBorderlessFullscreen(
            procName,
            className,
            isVisible,
            isIconic,
            rect.Left,
            rect.Top,
            rect.Right,
            rect.Bottom,
            client.Width,
            client.Height,
            mon.rcMonitor.Left,
            mon.rcMonitor.Top,
            mon.rcMonitor.Right,
            mon.rcMonitor.Bottom);
    }
}
