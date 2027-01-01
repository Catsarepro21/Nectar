using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using WinRT;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

/// <summary>
/// Zero-idle-overhead macOS-style live DWM window preview popup shown above hovered running Dock icons.
/// Uses GPU-composited DwmRegisterThumbnail (zero CPU screen capture, zero GDI leaks) and unregisters immediately on hide.
/// </summary>
public sealed partial class DockPreviewWindow : Window
{
    public const double CardWidthDip = 252.0;
    public const double CardHeightDip = 174.0;
    private const double SlotLeftDip = 11.0;
    private const double SlotTopDip = 39.0;
    private const double SlotWidthDip = CardWidthDip - 22.0;
    private const double SlotHeightDip = CardHeightDip - 50.0;

    private readonly IntPtr _hwnd;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;
    private readonly DispatcherTimer _hideDelayTimer;

    private IntPtr _activeThumb = IntPtr.Zero;
    private DockItem? _activeItem;
    private bool _isVisible;
    private bool _isPointerInside;
    private int _lastWindowXPx;
    private int _anchorCenterScreenX;
    private int _dockTopScreenY;
    private readonly OverlayDismissWatcher _dismissWatcher;
    private GlassChromeAttachment? _glassChrome;

    public bool IsPointerInsideOrVisible => _isVisible && _isPointerInside;

    public DockPreviewWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        ConfigureAcrylicBackdrop();
        _glassChrome = GlassChromeHelper.Attach(
            PreviewSurface,
            RootGrid,
            PreviewSheenOverlay,
            null,
            isLightTheme: DisplayMotionHelper.ResolveEffectiveTheme(App.Settings.CurrentPreset) == ElementTheme.Light,
            lightweightMode: App.GamingMode.IsActive);
        ApplyGlassPreset(App.Settings.CurrentPreset);
        App.Settings.PresetChanged += OnPresetChanged;

        _hideDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ShellIntuitionEngine.DockPreviewHideGraceMs) };
        _hideDelayTimer.Tick += (_, _) =>
        {
            _hideDelayTimer.Stop();
            if (_isPointerInside) return;
            if (IsCursorInSafeCorridor())
            {
                _hideDelayTimer.Start();
                return;
            }
            MotionKit.AnimateSurfaceExit(PreviewSurface, new Vector3(0f, 8f, 0f), toScale: 0.94f, onCompleted: HideImmediate);
        };

        _dismissWatcher = new OverlayDismissWatcher(
            _hwnd,
            isVisible: () => _isVisible,
            isPinned: () => false,
            onDismiss: HideImmediate);

        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);

        Closed += (_, _) =>
        {
            _hideDelayTimer.Stop();
            _dismissWatcher.Dispose();
            UnregisterActiveThumbnail();
            App.Settings.PresetChanged -= OnPresetChanged;
            _glassChrome?.Dispose();
            _glassChrome = null;
            _acrylicController?.Dispose();
            _acrylicController = null;
        };
    }

    private void ConfigureWindowChrome()
    {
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
        Win32InteropHelper.ExtendFrameForAcrylic(_hwnd);
    }

    private void ConfigureAcrylicBackdrop()
    {
        if (!DesktopAcrylicController.IsSupported()) return;
        try
        {
            _backdropConfig = new SystemBackdropConfiguration
            {
                IsInputActive = true,
                Theme = SystemBackdropTheme.Dark
            };
            _acrylicController = new DesktopAcrylicController { Kind = DesktopAcrylicKind.Thin };
            _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
            _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
        }
        catch { }
    }

    private void OnPresetChanged(object? sender, GlassPresetSpec spec)
    {
        DispatcherQueue.TryEnqueue(() => ApplyGlassPreset(spec));
    }

    private void ApplyGlassPreset(GlassPresetSpec spec)
    {
        if (_acrylicController is not null)
        {
            DisplayMotionHelper.ApplyLiquidGlassMaterial(_acrylicController,_backdropConfig,spec,GlassSurfaceKind.Dock,App.GamingMode.IsActive);
        }

        if (PreviewSurface is not null)
        {
            bool isLight = DisplayMotionHelper.ResolveEffectiveTheme(spec) == ElementTheme.Light;
            PreviewSurface.Background = new SolidColorBrush(spec.DockSurfaceFill);
            _glassChrome?.UpdateState(isLight, App.GamingMode.IsActive);
        }
    }

    public void ShowForItem(DockItem item, int anchorCenterScreenX, int dockTopScreenY, IntPtr anchorHwnd = default)
    {
        if (!item.IsRunning || item.Hwnd == IntPtr.Zero || item.Hwnd == _hwnd)
        {
            HideImmediate();
            return;
        }

        _hideDelayTimer.Stop();
        _anchorCenterScreenX = anchorCenterScreenX;
        _dockTopScreenY = dockTopScreenY;
        _activeItem = item;
        WindowTitleText.Text = item.Title;

        IntPtr refHwnd = anchorHwnd != IntPtr.Zero ? anchorHwnd : _hwnd;
        uint dpi = Win32InteropHelper.GetDpiForWindow(refHwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        int wPx = (int)Math.Round(CardWidthDip * scale);
        int hPx = (int)Math.Round(CardHeightDip * scale);
        int gapPx = (int)Math.Round(10.0 * scale);

        var mon = Win32InteropHelper.GetPrimaryMonitorInfo(refHwnd);
        int xPx = Math.Clamp(anchorCenterScreenX - (wPx / 2), mon.rcMonitor.Left + 8, mon.rcMonitor.Right - wPx - 8);
        int yPx = Math.Max(mon.rcMonitor.Top + 8, dockTopScreenY - hPx - gapPx);

        Win32InteropHelper.SetWindowPos(
            _hwnd,
            Win32InteropHelper.HWND_TOPMOST,
            xPx, yPx, wPx, hPx,
            Win32InteropHelper.SWP_NOACTIVATE);

        uint postDpi = Win32InteropHelper.GetDpiForWindow(_hwnd);
        if (postDpi > 0) scale = postDpi / 96.0;

        bool wasVisible = _isVisible;
        int prevX = _lastWindowXPx;
        _lastWindowXPx = xPx;
        _isVisible = true;
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOWNOACTIVATE);
        _dismissWatcher.Arm();
        RegisterThumbnail(item.Hwnd, scale);

        if (!wasVisible)
        {
            PlayFadeUp();
        }
        else if (prevX != xPx && !DisplayMotionHelper.IsReducedMotionEnabled())
        {
            float deltaDip = (float)Math.Clamp((prevX - xPx) / Math.Max(1.0, scale) * 0.35, -36.0, 36.0);
            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(PreviewSurface, true);
                var visual = ElementCompositionPreview.GetElementVisual(PreviewSurface);
                visual.Properties.InsertVector3("Translation", new Vector3(deltaDip, 0f, 0f));
                MotionKit.AnimateSpringTranslation(PreviewSurface, Vector3.Zero, useSelectionGlide: true);
            }
            catch { }
        }
    }

    public void ScheduleHide()
    {
        if (!_isVisible) return;
        _hideDelayTimer.Stop();
        _hideDelayTimer.Start();
    }

    public void CancelPendingHide()
    {
        _hideDelayTimer.Stop();
    }

    public void HideImmediate()
    {
        _hideDelayTimer.Stop();
        _dismissWatcher.Disarm();
        _isPointerInside = false;
        _activeItem = null;
        UnregisterActiveThumbnail();
        if (!_isVisible) return;
        _isVisible = false;
        var visual = ElementCompositionPreview.GetElementVisual(PreviewSurface);
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Translation");
        visual.Opacity = 1;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
    }

    private void RegisterThumbnail(IntPtr srcHwnd, double scale)
    {
        UnregisterActiveThumbnail();
        if (srcHwnd == IntPtr.Zero || srcHwnd == _hwnd) return;

        if (Win32InteropHelper.DwmRegisterThumbnail(_hwnd, srcHwnd, out IntPtr thumb) != 0 || thumb == IntPtr.Zero)
        {
            return;
        }

        _activeThumb = thumb;

        double drawX = SlotLeftDip;
        double drawY = SlotTopDip;
        double drawW = SlotWidthDip;
        double drawH = SlotHeightDip;

        if (Win32InteropHelper.DwmQueryThumbnailSourceSize(thumb, out var srcSize) == 0 && srcSize.x > 0 && srcSize.y > 0)
        {
            double aspect = (double)srcSize.x / srcSize.y;
            double slotAspect = SlotWidthDip / SlotHeightDip;
            if (aspect > slotAspect)
            {
                drawH = SlotWidthDip / aspect;
                drawY = SlotTopDip + (SlotHeightDip - drawH) / 2.0;
            }
            else
            {
                drawW = SlotHeightDip * aspect;
                drawX = SlotLeftDip + (SlotWidthDip - drawW) / 2.0;
            }
        }

        var props = new Win32InteropHelper.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = Win32InteropHelper.DWM_TNP_RECTDESTINATION
                    | Win32InteropHelper.DWM_TNP_VISIBLE
                    | Win32InteropHelper.DWM_TNP_OPACITY
                    | Win32InteropHelper.DWM_TNP_SOURCECLIENTAREAONLY,
            rcDestination = new Win32InteropHelper.RECT
            {
                Left = (int)Math.Round(drawX * scale),
                Top = (int)Math.Round(drawY * scale),
                Right = (int)Math.Round((drawX + drawW) * scale),
                Bottom = (int)Math.Round((drawY + drawH) * scale)
            },
            opacity = 255,
            fVisible = true,
            fSourceClientAreaOnly = true
        };

        _ = Win32InteropHelper.DwmUpdateThumbnailProperties(thumb, ref props);
    }

    private void UnregisterActiveThumbnail()
    {
        if (_activeThumb != IntPtr.Zero)
        {
            _ = Win32InteropHelper.DwmUnregisterThumbnail(_activeThumb);
            _activeThumb = IntPtr.Zero;
        }
    }

    private void PlayFadeUp()
    {
        MotionKit.AnimateSurfaceEnter(PreviewSurface, new Vector3(0f, 10f, 0f), fromScale: 0.94f, originY: 1f);
    }

    private bool IsCursorInSafeCorridor()
    {
        if (!Win32InteropHelper.GetCursorPos(out var pt) || !Win32InteropHelper.GetWindowRect(_hwnd, out var rect))
            return false;
        return ShellIntuitionEngine.IsInPreviewCorridor(
            pt.X, pt.Y,
            _anchorCenterScreenX, _dockTopScreenY,
            rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = true;
        _hideDelayTimer.Stop();
        if (PreviewActionsPanel is not null) PreviewActionsPanel.Opacity = 1.0;
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = false;
        if (PreviewActionsPanel is not null) PreviewActionsPanel.Opacity = 0.62;
        ScheduleHide();
    }

    private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(RootGrid).Properties;
        if (props.IsMiddleButtonPressed)
        {
            var closeTarget = _activeItem;
            HideImmediate();
            if (closeTarget is not null)
            {
                App.Dock.CloseWindow(closeTarget);
            }
            e.Handled = true;
            return;
        }
        if (!props.IsLeftButtonPressed) return;
        var item = _activeItem;
        HideImmediate();
        if (item is not null && item.Hwnd != IntPtr.Zero)
        {
            DockService.FocusWindow(item.Hwnd);
        }
    }

    private void MinimizeWindowBtn_Click(object sender, RoutedEventArgs e)
    {
        var item = _activeItem;
        HideImmediate();
        if (item is not null && item.Hwnd != IntPtr.Zero)
        {
            _ = Win32InteropHelper.ShowWindow(item.Hwnd, Win32InteropHelper.SW_MINIMIZE);
        }
    }

    private void CloseWindowBtn_Click(object sender, RoutedEventArgs e)
    {
        var item = _activeItem;
        HideImmediate();
        if (item is not null)
        {
            App.Dock.CloseWindow(item);
        }
    }
}
