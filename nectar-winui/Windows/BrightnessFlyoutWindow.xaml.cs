using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using WinRT;
using WinRT.Interop;
using Windows.UI;

namespace Nectar.WinUI.Windows;

/// <summary>
/// Right-center bezel twin of VolumeFlyoutWindow: unified hardware DDC/CI brightness (0..100)
/// plus seamless Sub-Zero Obsidian Veil dimming (-80..-1), multi-monitor sliders, and VCP 0x60 input switch.
/// </summary>
public sealed partial class BrightnessFlyoutWindow : Window
{
    private const double CompactWidthDip = 54.0;
    private const double ExpandedWidthDip = 294.0;
    private const double FlyoutHeightDip = 266.0;
    private const double RightMarginDip = 12.0;
    private const double BarTrackHeightDip = 148.0;

    private readonly IntPtr _hwnd;
    private readonly DispatcherTimer _autoHideTimer;
    private readonly DispatcherTimer _edgePollTimer;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;

    private bool _isInitialized;
    private bool _isVisible;
    private bool _isPinned;
    private bool _isExpanded;
    private bool _isPointerInside;
    private bool _isScrubbing;
    private long _rightEdgeEnterTick;
    private int _lastRgnW;
    private int _lastRgnH;
    private int _lastRgnRad;
    private int _lastPositiveLevel = 70;

    public BrightnessFlyoutWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        ConfigureAcrylic();
        BuildInputSourcePills();
        ApplyGlassPreset(App.Settings.CurrentPreset);

        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(950) };
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            if (!_isPinned && !_isPointerInside && !_isScrubbing)
            {
                HideFlyout();
            }
        };

        _edgePollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _edgePollTimer.Tick += (_, _) => EvaluateRightEdgeHover();
        if (App.Settings.BrightnessEdgeSliderEnabled)
        {
            _edgePollTimer.Start();
        }

        App.Settings.PresetChanged += OnPresetChanged;
        App.GamingMode.GamingModeChanged += OnGamingModeChanged;
        App.DisplayBrightness.BrightnessChanged += OnBrightnessChanged;

        Closed += (_, _) =>
        {
            _autoHideTimer.Stop();
            _edgePollTimer.Stop();
            App.Settings.PresetChanged -= OnPresetChanged;
            App.GamingMode.GamingModeChanged -= OnGamingModeChanged;
            App.DisplayBrightness.BrightnessChanged -= OnBrightnessChanged;
            _acrylicController?.Dispose();
            _acrylicController = null;
        };

        UpdateVisualState(DisplayBrightnessEngine.SplitUnifiedLevel(App.DisplayBrightness.UnifiedLevel));
        PositionWindow();
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        _isInitialized = true;
    }

    public void SyncEnabledState()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (App.Settings.BrightnessEdgeSliderEnabled)
            {
                if (!_edgePollTimer.IsEnabled) _edgePollTimer.Start();
            }
            else
            {
                _edgePollTimer.Stop();
                if (_isVisible) HideFlyout();
            }
        });
    }

    public void TogglePinned()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isVisible && _isPinned)
            {
                _isPinned = false;
                HideFlyout();
            }
            else
            {
                _isPinned = true;
                ShowFlyout(expandPanel: true);
            }
        });
    }

    private void ShowFlyout(bool expandPanel = false)
    {
        if (expandPanel && !_isExpanded)
        {
            _isExpanded = true;
            DisplayPanel.Visibility = Visibility.Visible;
            RefreshMonitorsList();
        }
        PositionWindow();
        if (!_isVisible)
        {
            Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOWNOACTIVATE);
            _isVisible = true;
        }
        if (!_isPinned)
        {
            _autoHideTimer.Stop();
            _autoHideTimer.Start();
        }
    }

    private void HideFlyout()
    {
        if (!_isVisible) return;
        _isVisible = false;
        _isPinned = false;
        if (_isExpanded)
        {
            _isExpanded = false;
            DisplayPanel.Visibility = Visibility.Collapsed;
        }
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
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

    private void ConfigureAcrylic()
    {
        if (!DesktopAcrylicController.IsSupported()) return;
        _backdropConfig = new SystemBackdropConfiguration
        {
            IsInputActive = true,
            Theme = SystemBackdropTheme.Dark
        };
        _acrylicController = new DesktopAcrylicController { Kind = DesktopAcrylicKind.Thin };
        _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
    }

    private void OnPresetChanged(object? sender, GlassPresetSpec spec)
        => DispatcherQueue.TryEnqueue(() => ApplyGlassPreset(spec));

    private void ApplyGlassPreset(GlassPresetSpec spec)
    {
        if (_acrylicController is null) return;
        // Clearer translucent Apple Liquid Glass backdrop for right-edge display flyout
        _acrylicController.TintColor = Color.FromArgb(255, 22, 26, 36);
        _acrylicController.TintOpacity = 0.22f;
        _acrylicController.LuminosityOpacity = 0.40f;
        _acrylicController.FallbackColor = Color.FromArgb(156, 22, 26, 36);
    }

    private void OnGamingModeChanged(object? sender, bool isGaming)
    {
        if (isGaming)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isVisible) HideFlyout();
            });
        }
    }

    private void OnBrightnessChanged(object? sender, UnifiedBrightnessSplit split)
    {
        DispatcherQueue.TryEnqueue(() => UpdateVisualState(split));
    }

    private void UpdateVisualState(UnifiedBrightnessSplit split)
    {
        if (split.UnifiedLevel > 0) _lastPositiveLevel = split.UnifiedLevel;

        double ratio = DisplayBrightnessEngine.FillRatioFromLevel(split.UnifiedLevel);
        BrightnessBarFill.Height = Math.Max(6.0, ratio * BarTrackHeightDip);
        BrightnessBarFill.Background = new SolidColorBrush(split.IsSubZero
            ? Color.FromArgb(220, 146, 168, 206)  // Cool moonlight silver-slate in Sub-Zero zone
            : Color.FromArgb(245, 230, 238, 248)); // Crisp monochrome white in Hardware zone

        BrightnessReadoutText.Text = DisplayBrightnessEngine.FormatLevelReadout(split.UnifiedLevel);
        BrightnessModeIcon.Glyph = split.IsSubZero ? "\uE708" : "\uE706"; // Crescent moon vs Sun
    }

    private void EvaluateRightEdgeHover()
    {
        if (!_isInitialized || !App.Settings.BrightnessEdgeSliderEnabled || App.GamingMode.IsActualGamingActive) return;
        if (_isVisible) return;
        if (!Win32InteropHelper.GetCursorPos(out var pt)) return;

        var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
        int workH = monitor.rcWork.Bottom - monitor.rcWork.Top;
        int midY = monitor.rcWork.Top + workH / 2;
        int bandHalf = Math.Max(80, workH / 5);

        bool nearRightEdge = pt.X >= monitor.rcWork.Right - 4 && Math.Abs(pt.Y - midY) <= bandHalf;
        if (nearRightEdge)
        {
            long now = Environment.TickCount64;
            if (_rightEdgeEnterTick == 0) _rightEdgeEnterTick = now;
            if ((now - _rightEdgeEnterTick) >= 120)
            {
                _rightEdgeEnterTick = 0;
                ShowFlyout(expandPanel: false);
            }
        }
        else
        {
            _rightEdgeEnterTick = 0;
        }
    }

    private void PositionWindow()
    {
        try
        {
            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            double widthDip = _isExpanded ? ExpandedWidthDip : CompactWidthDip;
            int wPx = (int)Math.Round(widthDip * scale);
            int hPx = (int)Math.Round(FlyoutHeightDip * scale);
            int marginPx = (int)Math.Round(RightMarginDip * scale);
            int radPx = (int)Math.Round(20.0 * scale);

            var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
            int x = monitor.rcWork.Right - wPx - marginPx;
            int y = monitor.rcWork.Top + ((monitor.rcWork.Bottom - monitor.rcWork.Top) - hPx) / 2;

            Win32InteropHelper.SetWindowPos(
                _hwnd, Win32InteropHelper.HWND_TOPMOST, x, y, wPx, hPx,
                Win32InteropHelper.SWP_NOACTIVATE);

            if (wPx != _lastRgnW || hPx != _lastRgnH || radPx != _lastRgnRad)
            {
                _lastRgnW = wPx;
                _lastRgnH = hPx;
                _lastRgnRad = radPx;
                IntPtr rgn = Win32InteropHelper.CreateRoundRectRgn(0, 0, wPx + 1, hPx + 1, radPx * 2, radPx * 2);
                Win32InteropHelper.ApplyWindowRegion(_hwnd, rgn, redraw: true);
            }
        }
        catch { }
    }

    private void BuildInputSourcePills()
    {
        InputPillsRow.Children.Clear();
        foreach (var opt in DisplayBrightnessEngine.StandardInputSources)
        {
            byte vcp = opt.VcpCode;
            var btn = new Button
            {
                Content = opt.Label,
                FontSize = 10,
                Padding = new Thickness(6, 3, 6, 3),
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(84, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Foreground = new SolidColorBrush(Color.FromArgb(242, 240, 244, 250))
            };
            btn.Click += async (_, _) =>
            {
                var (ok, msg) = await Task.Run(() => App.DisplayBrightness.SwitchMonitorInputSource(vcp, 0));
                (Application.Current as App)?.ShowNotchToast(ok ? "Display Input" : "DDC/CI Input", msg);
            };
            InputPillsRow.Children.Add(btn);
        }
    }

    private void RefreshMonitorsList()
    {
        _ = Task.Run(() => App.DisplayBrightness.EnumerateMonitors()).ContinueWith(t =>
        {
            if (t.IsFaulted || t.Result is null) return;
            var monitors = t.Result;
            DispatcherQueue.TryEnqueue(() =>
            {
                MonitorsList.Children.Clear();
                foreach (var mon in monitors)
                {
                    int monIdx = mon.Index;
                    var row = new StackPanel { Spacing = 2 };
                    row.Children.Add(new TextBlock
                    {
                        Text = mon.SupportsDdc ? mon.Name : $"{mon.Name} (Software)",
                        FontSize = 11,
                        Foreground = new SolidColorBrush(Color.FromArgb(215, 224, 232, 242)),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    var slider = new Slider
                    {
                        Minimum = 0,
                        Maximum = 100,
                        Value = mon.HardwarePercent,
                        Height = 28
                    };
                    slider.ValueChanged += (_, args) =>
                    {
                        int pct = (int)Math.Round(args.NewValue);
                        _ = Task.Run(() => App.DisplayBrightness.SetMonitorHardwareBrightness(monIdx, pct));
                    };
                    row.Children.Add(slider);
                    MonitorsList.Children.Add(row);
                }
            });
        });
    }

    private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = true;
        _autoHideTimer.Stop();
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = false;
        if (!_isPinned && !_isScrubbing)
        {
            _autoHideTimer.Stop();
            _autoHideTimer.Start();
        }
    }

    private void RootGrid_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(RootGrid).Properties.MouseWheelDelta;
        int step = delta > 0 ? 5 : -5;
        App.DisplayBrightness.StepUnifiedLevel(step);
        e.Handled = true;
    }

    private void BrightnessBarTrack_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isScrubbing = true;
        BrightnessBarTrack.CapturePointer(e.Pointer);
        ApplyScrubPoint(e.GetCurrentPoint(BrightnessBarTrack).Position.Y, forceHw: false);
        e.Handled = true;
    }

    private void BrightnessBarTrack_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isScrubbing) return;
        ApplyScrubPoint(e.GetCurrentPoint(BrightnessBarTrack).Position.Y, forceHw: false);
        e.Handled = true;
    }

    private void BrightnessBarTrack_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isScrubbing) return;
        ApplyScrubPoint(e.GetCurrentPoint(BrightnessBarTrack).Position.Y, forceHw: true);
        _isScrubbing = false;
        BrightnessBarTrack.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void BrightnessBarTrack_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _isScrubbing = false;
    }

    private static void ApplyScrubPoint(double y, bool forceHw)
    {
        int level = DisplayBrightnessEngine.LevelFromTrackY(y, BarTrackHeightDip);
        App.DisplayBrightness.SetUnifiedLevel(level, forceHardwareWrite: forceHw);
    }

    private void ExpandDisplays_Click(object sender, RoutedEventArgs e)
    {
        _isExpanded = !_isExpanded;
        DisplayPanel.Visibility = _isExpanded ? Visibility.Visible : Visibility.Collapsed;
        if (_isExpanded) RefreshMonitorsList();
        PositionWindow();
    }

    private void SubZeroQuick_Click(object sender, RoutedEventArgs e)
    {
        int cur = App.DisplayBrightness.UnifiedLevel;
        int next = cur < 0 ? Math.Max(20, _lastPositiveLevel) : -35;
        App.DisplayBrightness.SetUnifiedLevel(next, forceHardwareWrite: true);
    }

    private void SyncAllToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        App.DisplayBrightness.SyncAllMonitors = SyncAllToggle.IsOn;
    }

    private void ResetVeil_Click(object sender, RoutedEventArgs e)
    {
        App.DisplayBrightness.ResetSubZeroVeil();
    }

    private void CloseFlyout_Click(object sender, RoutedEventArgs e) => HideFlyout();
}
