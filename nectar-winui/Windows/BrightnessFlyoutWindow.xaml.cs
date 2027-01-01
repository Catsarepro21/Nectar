using System.Numerics;
using Microsoft.UI.Xaml.Hosting;
using System.Diagnostics;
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
    private const double ExpandedWidthDip = 316.0;
    private const double FlyoutHeightDip = 310.0;
    private const double RightMarginDip = 12.0;
    private const double BarTrackHeightDip = 148.0;

    private readonly IntPtr _hwnd;
    private readonly DispatcherTimer _autoHideTimer;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;

    private bool _isInitialized;
    private bool _isVisible;
    private bool _isPinned;
    private bool _isExpanded;
    private bool _isPointerInside;
    private bool _isScrubbing;
    private int _lastRgnW;
    private int _lastRgnH;
    private int _lastRgnRad;
    private int _lastPositiveLevel = 70;

    // CompositionTarget.Rendering smooth right-edge slide + width morph (mirror of VolumeFlyoutWindow)
    private bool _isMotionAnimating;
    private bool _targetShow;
    private double _slideProgress;      // 0 = off-screen right, 1 = on-screen right - RightMarginDip
    private double _slideStart;
    private double _currentWidthDip = CompactWidthDip;
    private double _widthStartDip = CompactWidthDip;
    private double _widthTargetDip = CompactWidthDip;
    private double _motionDurationMs = 190.0;
    private long _motionStartTick;

    public BrightnessFlyoutWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        ConfigureAcrylic();
        BuildInputSourcePills();
        RefreshRatePills();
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

        App.Settings.PresetChanged += OnPresetChanged;
        App.GamingMode.GamingModeChanged += OnGamingModeChanged;
        App.DisplayBrightness.BrightnessChanged += OnBrightnessChanged;

        Closed += (_, _) =>
        {
            StopMotionAnimation();
            _autoHideTimer.Stop();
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
            if (_isVisible && (!App.Settings.BrightnessEdgeSliderEnabled || App.GamingMode.IsActive)) HideFlyout();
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

    public void ShowCompactPreview()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _isPinned = true;
            if (_isExpanded)
            {
                _isExpanded = false;
                DisplayPanel.Visibility = Visibility.Collapsed;
            }
            ShowFlyout(expandPanel: false);
        });
    }

    public void ExpandFromCompact()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _isPinned = true;
            ShowFlyout(expandPanel: true);
        });
    }

    private void ShowFlyout(bool expandPanel = false)
    {
        if (expandPanel && !_isExpanded)
        {
            _isExpanded = true;
            DisplayPanel.Visibility = Visibility.Visible;
            RefreshMonitorsList();
            RefreshRatePills();
        }
        double desiredWidth = _isExpanded ? ExpandedWidthDip : CompactWidthDip;
        if (!_isVisible)
        {
            _currentWidthDip = desiredWidth;
            _slideProgress = 0.0;
            PositionWindow();
            Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOWNOACTIVATE);
            _isVisible = true;
            if (!DisplayMotionHelper.IsReducedMotionEnabled() && FlyoutCard is not null)
            {
                MotionKit.EnsureCenterPoint(FlyoutCard);
                var v = ElementCompositionPreview.GetElementVisual(FlyoutCard);
                v.Scale = new Vector3(0.96f, 0.96f, 1f);
                v.StartAnimation(nameof(v.Scale), MotionKit.SnappySpring(v.Compositor, Vector3.One));
            }
            StartMotionAnimation(show: true, targetWidthDip: desiredWidth, durationMs: 190.0);
        }
        else if (Math.Abs(_widthTargetDip - desiredWidth) > 0.5 || !_targetShow)
        {
            StartMotionAnimation(show: true, targetWidthDip: desiredWidth, durationMs: 180.0);
        }
        if (!_isPinned)
        {
            _autoHideTimer.Stop();
            _autoHideTimer.Start();
        }
    }

#if CI_SMOKE || DEBUG
    internal void DismissSmokePreview() => HideFlyout();
#endif

    private void HideFlyout()
    {
        if (!_isVisible) return;
        _isPinned = false;
        StartMotionAnimation(show: false, targetWidthDip: _currentWidthDip, durationMs: 165.0);
    }

    private void StartMotionAnimation(bool show, double targetWidthDip, double durationMs)
    {
        _targetShow = show;
        _widthTargetDip = targetWidthDip;
        var effectiveDur = DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(durationMs));
        if (effectiveDur <= TimeSpan.Zero)
        {
            StopMotionAnimation();
            _slideProgress = show ? 1.0 : 0.0;
            _currentWidthDip = show ? targetWidthDip : CompactWidthDip;
            PositionWindow();
            if (!show)
            {
                _isVisible = false;
                if (_isExpanded)
                {
                    _isExpanded = false;
                    DisplayPanel.Visibility = Visibility.Collapsed;
                }
                Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
            }
            else if (!_isExpanded)
            {
                DisplayPanel.Visibility = Visibility.Collapsed;
            }
            return;
        }

        _slideStart = _slideProgress;
        _widthStartDip = _currentWidthDip;
        _motionDurationMs = effectiveDur.TotalMilliseconds;
        _motionStartTick = Stopwatch.GetTimestamp();
        if (!_isMotionAnimating)
        {
            _isMotionAnimating = true;
            CompositionTarget.Rendering += OnMotionRendering;
        }
    }

    private void StopMotionAnimation()
    {
        if (_isMotionAnimating)
        {
            CompositionTarget.Rendering -= OnMotionRendering;
            _isMotionAnimating = false;
        }
    }

    private void OnMotionRendering(object? sender, object e)
    {
        double elapsedMs = (Stopwatch.GetTimestamp() - _motionStartTick) * 1000.0 / Stopwatch.Frequency;
        double t = Math.Clamp(elapsedMs / _motionDurationMs, 0.0, 1.0);
        double eased = 1.0 - Math.Pow(1.0 - t, 3.0);

        double targetSlide = _targetShow ? 1.0 : 0.0;
        _slideProgress = _slideStart + (targetSlide - _slideStart) * eased;
        _currentWidthDip = _widthStartDip + (_widthTargetDip - _widthStartDip) * eased;
        PositionWindow();

        if (t >= 1.0)
        {
            StopMotionAnimation();
            if (!_targetShow)
            {
                _isVisible = false;
                if (_isExpanded)
                {
                    _isExpanded = false;
                    DisplayPanel.Visibility = Visibility.Collapsed;
                }
                _currentWidthDip = CompactWidthDip;
                Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
            }
            else if (!_isExpanded)
            {
                DisplayPanel.Visibility = Visibility.Collapsed;
            }
        }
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
        DisplayMotionHelper.ApplyLiquidGlassMaterial(
            _acrylicController,
            _backdropConfig,
            spec,
            GlassSurfaceKind.Flyout,
            lightweightMode: App.GamingMode.IsActive || App.StreamingMode.IsActive);
        bool isLight = DisplayMotionHelper.ResolveEffectiveTheme(spec) == ElementTheme.Light;
        FlyoutCard.Background = new SolidColorBrush(spec.NotchSurfaceFill);
        FlyoutCard.BorderBrush = GlassChromeHelper.CreateSpecularRimBrush(isLight);
    }

    private void OnGamingModeChanged(object? sender, bool isGaming)
    {
        SyncEnabledState();
    }

    private void OnBrightnessChanged(object? sender, UnifiedBrightnessSplit split)
    {
        DispatcherQueue.TryEnqueue(() => UpdateVisualState(split));
    }

    private int _elasticPushCount;
    private int _lastUnifiedLevel = -1;

    private void TriggerElasticStretch(bool atTop)
    {
        if (DisplayMotionHelper.IsReducedMotionEnabled() || FlyoutCard is null) return;
        _elasticPushCount = Math.Min(_elasticPushCount + 1, 6);
        float stretchY = MotionMath.ComputeRubberBandStretch(_elasticPushCount, maxStretch: 1.045f);
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(FlyoutCard);
            float w = (float)Math.Max(1.0, FlyoutCard.ActualWidth);
            float h = (float)Math.Max(1.0, FlyoutCard.ActualHeight);
            visual.CenterPoint = new Vector3(w * 0.5f, atTop ? h : 0f, 0f);
            visual.Scale = new Vector3(0.985f, stretchY, 1f);
            visual.StartAnimation(nameof(visual.Scale), MotionKit.SnappySpring(visual.Compositor, Vector3.One));
        }
        catch { }
    }

    private void UpdateVisualState(UnifiedBrightnessSplit split)
    {
        if (_lastUnifiedLevel == split.UnifiedLevel && (split.UnifiedLevel >= 100 || split.UnifiedLevel <= 0))
        {
            TriggerElasticStretch(atTop: split.UnifiedLevel >= 100);
        }
        else
        {
            _elasticPushCount = 0;
        }
        _lastUnifiedLevel = split.UnifiedLevel;
        if (split.UnifiedLevel > 0) _lastPositiveLevel = split.UnifiedLevel;

        double ratio = DisplayBrightnessEngine.FillRatioFromLevel(split.UnifiedLevel);
        BrightnessBarFill.Height = Math.Max(6.0, ratio * BarTrackHeightDip);
        BrightnessBarFill.Background = new SolidColorBrush(split.IsSubZero
            ? Color.FromArgb(215, 148, 170, 208)  // Cool moonlight silver-slate in Sub-Zero zone
            : Color.FromArgb(226, 224, 232, 244)); // Soft frosted silver-white in Hardware zone

        BrightnessReadoutText.Text = DisplayBrightnessEngine.FormatLevelReadout(split.UnifiedLevel);
        BrightnessModeIcon.Glyph = split.IsSubZero ? "\uE708" : "\uE706"; // Crescent moon vs Sun
    }

    internal void ShowFromEdge()
    {
        if (_isInitialized && !_isVisible && App.Settings.BrightnessEdgeSliderEnabled && !App.GamingMode.IsActive)
            ShowFlyout(expandPanel: false);
    }

    private void PositionWindow()
    {
        try
        {
            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            double widthDip = Math.Clamp(_currentWidthDip, CompactWidthDip, ExpandedWidthDip);
            int wPx = (int)Math.Round(widthDip * scale);
            int hPx = (int)Math.Round(FlyoutHeightDip * scale);
            int marginPx = (int)Math.Round(RightMarginDip * scale);
            int radPx = (int)Math.Round(22.0 * scale);

            var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(IntPtr.Zero);
            int shownX = monitor.rcWork.Right - wPx - marginPx;
            int hiddenX = monitor.rcWork.Right + marginPx;
            int x = (int)Math.Round(hiddenX + (shownX - hiddenX) * _slideProgress);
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

    private void RefreshRatePills()
    {
        if (RefreshPillsRow is null) return;
        _ = Task.Run(DisplayRefreshService.QueryPrimaryDisplay).ContinueWith(t =>
        {
            if (t.IsFaulted || t.Result is null) return;
            var snap = t.Result;
            DispatcherQueue.TryEnqueue(() =>
            {
                RefreshPillsRow.Children.Clear();
                foreach (int hz in snap.SupportedRatesHz)
                {
                    int targetHz = hz;
                    bool isCurrent = hz == snap.CurrentHz;
                    var btn = new Button
                    {
                        Content = $"{hz}Hz",
                        FontSize = 10,
                        Padding = new Thickness(7, 3, 7, 3),
                        CornerRadius = new CornerRadius(7),
                        Background = new SolidColorBrush(isCurrent
                            ? Color.FromArgb(228, 232, 238, 248)
                            : Color.FromArgb(30, 255, 255, 255)),
                        BorderBrush = new SolidColorBrush(isCurrent
                            ? Color.FromArgb(240, 255, 255, 255)
                            : Color.FromArgb(84, 255, 255, 255)),
                        BorderThickness = new Thickness(1),
                        Foreground = new SolidColorBrush(isCurrent
                            ? Color.FromArgb(255, 14, 18, 26)
                            : Color.FromArgb(242, 240, 244, 250))
                    };
                    btn.Click += async (_, _) =>
                    {
                        var (ok, msg) = await Task.Run(() => DisplayRefreshService.SetPrimaryRefreshRate(targetHz));
                        (Application.Current as App)?.ShowNotchToast("Refresh Rate", msg);
                        if (ok) RefreshRatePills();
                    };
                    RefreshPillsRow.Children.Add(btn);
                }
            });
        });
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
        if (_isExpanded)
        {
            DisplayPanel.Visibility = Visibility.Visible;
            RefreshMonitorsList();
            RefreshRatePills();
        }
        StartMotionAnimation(show: true, targetWidthDip: _isExpanded ? ExpandedWidthDip : CompactWidthDip, durationMs: 180.0);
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
