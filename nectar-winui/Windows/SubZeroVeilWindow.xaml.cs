using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

/// <summary>
/// Full-virtual-screen click-through obsidian veil that engages smoothly below 0% hardware brightness.
/// Uses WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE + WDA_EXCLUDEFROMCAPTURE so it never
/// blocks pointer input, never darkens screenshots/recordings, and stays SW_HIDE (0% GPU) at >= 0%.
/// </summary>
public sealed partial class SubZeroVeilWindow : Window
{
    private const long WsExLayered = 0x00080000L;
    private const long WsExTransparent = 0x00000020L;
    private const uint LwaAlpha = 0x00000002;
    private const uint WdaExcludeFromCapture = 0x00000011;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private readonly IntPtr _hwnd;
    private bool _isVisible;
    private byte _storedAlpha;

    public SubZeroVeilWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }
        AppWindow.IsShownInSwitchers = false;

        Win32InteropHelper.ApplyBorderlessOverlayStyles(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND, nonActivating: true);
        long exStyle = Win32InteropHelper.GetWindowLongPtr(_hwnd, Win32InteropHelper.GWL_EXSTYLE).ToInt64();
        exStyle |= WsExLayered | WsExTransparent;
        Win32InteropHelper.SetWindowLongPtr(_hwnd, Win32InteropHelper.GWL_EXSTYLE, new IntPtr(exStyle));
        _ = SetWindowDisplayAffinity(_hwnd, WdaExcludeFromCapture);

        Closed += (_, _) =>
        {
            HideVeil();
        };

        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
    }

    public void ApplyAlpha(byte alpha)
    {
        _storedAlpha = alpha;
        if (alpha == 0 || App.GamingMode.IsActualGamingActive)
        {
            HideVeil();
            return;
        }

        int vx = GetSystemMetrics(SmXVirtualScreen);
        int vy = GetSystemMetrics(SmYVirtualScreen);
        int vw = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        int vh = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        Win32InteropHelper.SetWindowPos(
            _hwnd, Win32InteropHelper.HWND_TOPMOST, vx, vy, vw, vh,
            Win32InteropHelper.SWP_NOACTIVATE);

        _ = SetLayeredWindowAttributes(_hwnd, 0, alpha, LwaAlpha);
        if (!_isVisible)
        {
            Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOWNOACTIVATE);
            _isVisible = true;
        }
    }

    public void SyncGamingModeSuppression(bool gamingActive)
    {
        if (gamingActive)
        {
            HideVeil();
        }
        else if (_storedAlpha > 0)
        {
            ApplyAlpha(_storedAlpha);
        }
    }

    public void HideVeil()
    {
        if (!_isVisible) return;
        _isVisible = false;
        _ = SetLayeredWindowAttributes(_hwnd, 0, 0, LwaAlpha);
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}
