using System.Runtime.InteropServices;

namespace Nectar.WinUI.Services;

/// <summary>
/// Pure policy helpers for Nectar's Obsidian Spotlight (Active-Window Focus Dimmer).
/// </summary>
public static class FocusDimmerEngine
{
    public const double MinIntensity = 0.05;
    public const double MaxIntensity = 0.82;
    public const double DefaultIntensity = 0.42;

    private static readonly HashSet<string> BypassClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Progman",
        "WorkerW",
        "Windows.UI.Core.CoreWindow",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "NectarFocusDimmerClass"
    };

    public static double ClampIntensity(double intensity)
        => Math.Clamp(double.IsNaN(intensity) ? DefaultIntensity : intensity, MinIntensity, MaxIntensity);

    public static byte ToAlphaByte(double intensity)
        => (byte)Math.Clamp((int)Math.Round(ClampIntensity(intensity) * 255.0), 12, 210);

    public static bool ShouldBypassWindowClass(string? className)
        => string.IsNullOrWhiteSpace(className) || BypassClasses.Contains(className.Trim());
}

/// <summary>
/// HazeOver-inspired Active-Window Focus Dimmer ("Obsidian Spotlight").
/// Creates an ultra-lightweight click-through Win32 layered window (#050507) tucked directly
/// behind the active foreground window so background clutter calms while the focused app stays sharp.
/// Automatically suspends during fullscreen games.
/// </summary>
public sealed class FocusDimmerService : IDisposable
{
    private const uint WS_POPUP = 0x80000000;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint LWA_ALPHA = 0x00000002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const int SW_HIDE = 0;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    private readonly object _sync = new();
    private IntPtr _dimmerHwnd;
    private IntPtr _bgBrush;
    private IntPtr _fgHook;
    private IntPtr _minEndHook;
    private WinEventDelegate? _winEventProc;
    private GCHandle _winEventPin;
    private WndProcDelegate? _wndProc;
    private GCHandle _wndProcPin;
    private bool _classRegistered;
    private volatile bool _isEnabled;
    private volatile bool _suppressed;
    private volatile bool _disposed;
    private double _intensity = FocusDimmerEngine.DefaultIntensity;

    public bool IsEnabled => _isEnabled;
    public double Intensity => _intensity;

    public event EventHandler<bool>? StateChanged;

    public bool Toggle()
    {
        SetEnabled(!_isEnabled);
        return _isEnabled;
    }

    public void SetIntensity(double intensity)
    {
        lock (_sync)
        {
            _intensity = FocusDimmerEngine.ClampIntensity(intensity);
            if (_isEnabled && !_suppressed && _dimmerHwnd != IntPtr.Zero)
            {
                SetLayeredWindowAttributes(_dimmerHwnd, 0, FocusDimmerEngine.ToAlphaByte(_intensity), LWA_ALPHA);
            }
        }
    }

    public void SetSuppressed(bool suppressed)
    {
        lock (_sync)
        {
            _suppressed = suppressed;
            if (_dimmerHwnd == IntPtr.Zero) return;
            if (suppressed)
            {
                ShowWindow(_dimmerHwnd, SW_HIDE);
            }
            else if (_isEnabled)
            {
                SyncBehindForeground(GetForegroundWindow());
            }
        }
    }

    public void SetEnabled(bool enabled)
    {
        lock (_sync)
        {
            if (_disposed || _isEnabled == enabled) return;
            _isEnabled = enabled;
            if (enabled)
            {
                EnsureWindowCreatedLocked();
                InstallHooksLocked();
                if (!_suppressed) SyncBehindForeground(GetForegroundWindow());
            }
            else
            {
                UninstallHooksLocked();
                if (_dimmerHwnd != IntPtr.Zero) ShowWindow(_dimmerHwnd, SW_HIDE);
            }
        }
        StateChanged?.Invoke(this, _isEnabled);
    }

    private void EnsureWindowCreatedLocked()
    {
        if (_dimmerHwnd != IntPtr.Zero) return;
        try
        {
            IntPtr hInstance = GetModuleHandleW(null);
            if (!_classRegistered)
            {
                _wndProc ??= DimmerWndProc;
                if (!_wndProcPin.IsAllocated) _wndProcPin = GCHandle.Alloc(_wndProc);
                if (_bgBrush == IntPtr.Zero) _bgBrush = CreateSolidBrush(0x00070505); // BGR for #050507 obsidian
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                    hInstance = hInstance,
                    hbrBackground = _bgBrush,
                    lpszClassName = "NectarFocusDimmerClass"
                };
                if (RegisterClassExW(ref wc) != 0)
                {
                    _classRegistered = true;
                }
                else
                {
                    if (_bgBrush != IntPtr.Zero) { DeleteObject(_bgBrush); _bgBrush = IntPtr.Zero; }
                    if (_wndProcPin.IsAllocated) _wndProcPin.Free();
                    _wndProc = null;
                    return;
                }
            }

            int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vw = Math.Max(1920, GetSystemMetrics(SM_CXVIRTUALSCREEN));
            int vh = Math.Max(1080, GetSystemMetrics(SM_CYVIRTUALSCREEN));

            _dimmerHwnd = CreateWindowExW(
                WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                "NectarFocusDimmerClass",
                "Nectar Focus Dimmer",
                WS_POPUP,
                vx, vy, vw, vh,
                IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

            if (_dimmerHwnd != IntPtr.Zero)
            {
                SetLayeredWindowAttributes(_dimmerHwnd, 0, FocusDimmerEngine.ToAlphaByte(_intensity), LWA_ALPHA);
            }
        }
        catch { }
    }

    private void InstallHooksLocked()
    {
        if (_fgHook != IntPtr.Zero) return;
        _winEventProc = OnWinEvent;
        if (!_winEventPin.IsAllocated) _winEventPin = GCHandle.Alloc(_winEventProc);
        _fgHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _winEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        _minEndHook = SetWinEventHook(EVENT_SYSTEM_MINIMIZEEND, EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, _winEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    private void UninstallHooksLocked()
    {
        bool unhookedAll = true;
        if (_fgHook != IntPtr.Zero)
        {
            if (UnhookWinEvent(_fgHook)) _fgHook = IntPtr.Zero;
            else unhookedAll = false;
        }
        if (_minEndHook != IntPtr.Zero)
        {
            if (UnhookWinEvent(_minEndHook)) _minEndHook = IntPtr.Zero;
            else unhookedAll = false;
        }
        if (unhookedAll)
        {
            if (_winEventPin.IsAllocated) _winEventPin.Free();
            _winEventProc = null;
        }
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (!_isEnabled || _suppressed || hwnd == IntPtr.Zero) return;
        SyncBehindForeground(hwnd);
    }

    private void SyncBehindForeground(IntPtr activeHwnd)
    {
        if (_dimmerHwnd == IntPtr.Zero || activeHwnd == IntPtr.Zero || activeHwnd == _dimmerHwnd) return;
        try
        {
            var sb = new System.Text.StringBuilder(128);
            _ = GetClassNameW(activeHwnd, sb, sb.Capacity);
            if (FocusDimmerEngine.ShouldBypassWindowClass(sb.ToString()))
            {
                ShowWindow(_dimmerHwnd, SW_HIDE);
                return;
            }

            int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vw = Math.Max(1920, GetSystemMetrics(SM_CXVIRTUALSCREEN));
            int vh = Math.Max(1080, GetSystemMetrics(SM_CYVIRTUALSCREEN));
            SetLayeredWindowAttributes(_dimmerHwnd, 0, FocusDimmerEngine.ToAlphaByte(_intensity), LWA_ALPHA);
            SetWindowPos(_dimmerHwnd, activeHwnd, vx, vy, vw, vh, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
        catch { }
    }

    private static IntPtr DimmerWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        => DefWindowProcW(hwnd, msg, wParam, lParam);

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _isEnabled = false;
            UninstallHooksLocked();
            if (_dimmerHwnd != IntPtr.Zero)
            {
                DestroyWindow(_dimmerHwnd);
                _dimmerHwnd = IntPtr.Zero;
            }
            bool unregistered = true;
            if (_classRegistered)
            {
                unregistered = UnregisterClassW("NectarFocusDimmerClass", GetModuleHandleW(null));
                if (unregistered) _classRegistered = false;
            }
            if (unregistered)
            {
                if (_bgBrush != IntPtr.Zero) { DeleteObject(_bgBrush); _bgBrush = IntPtr.Zero; }
                if (_wndProcPin.IsAllocated) _wndProcPin.Free();
                _wndProc = null;
            }
        }
    }

    private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);
    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint crColor);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);
}
