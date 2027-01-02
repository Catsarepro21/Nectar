using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Xaml.Hosting;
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
    private readonly OverlayDismissWatcher _dismissWatcher;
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

    // Right-edge choreography: one HWND placement per layout, compositor-only slide.
    private bool _isMotionAnimating;
    private bool _targetShow;
    private double _currentWidthDip = CompactWidthDip;
    private double _widthTargetDip = CompactWidthDip;
    private int _motionGeneration;

    public BrightnessFlyoutWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        ConfigureAcrylic();
        BuildInputSourcePills();
        RefreshRatePills();
        ApplyGlassPreset(App.Settings.CurrentPreset);

        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ShellIntuitionEngine.ComputeFlyoutDwellMs(FlyoutTriggerKind.KeyOrWheel)) };
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            if (!_isPinned && !_isPointerInside && !_isScrubbing)
            {
                HideFlyout();
            }
        };

        _dismissWatcher = new OverlayDismissWatcher(
            _hwnd,
            isVisible: () => _isVisible,
            isPinned: () => _isPinned,
            onDismiss: HideFlyout,
            isSuspended: () => _isScrubbing);

        App.Settings.PresetChanged += OnPresetChanged;
        App.GamingMode.GamingModeChanged += OnGamingModeChanged;
        App.DisplayBrightness.BrightnessChanged += OnBrightnessChanged;

        Closed += (_, _) =>
        {
            StopMotionAnimation();
            _autoHideTimer.Stop();
            _dismissWatcher.Dispose();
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
            PositionWindow();
            Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOWNOACTIVATE);
            _isVisible = true;
            StartMotionAnimation(show: true, targetWidthDip: desiredWidth, durationMs: 190.0, initializeShow: true);
        }
        else if (Math.Abs(_widthTargetDip - desiredWidth) > 0.5 || !_targetShow)
        {
            StartMotionAnimation(show: true, targetWidthDip: desiredWidth, durationMs: 180.0);
        }
        _dismissWatcher.Arm();
        if (!_isPinned)
        {
            _autoHideTimer.Stop();
            _autoHideTimer.Interval = TimeSpan.FromMilliseconds(ShellIntuitionEngine.ComputeFlyoutDwellMs(FlyoutTriggerKind.EdgeReveal));
            _autoHideTimer.Start();
        }
    }

#if CI_SMOKE || DEBUG
    internal void DismissSmokePreview() => HideFlyout();
#endif

    private void HideFlyout()
    {
        if (!_isVisible || (_isMotionAnimating && !_targetShow)) return;
        _isPinned = false;
        _autoHideTimer.Stop();
        _dismissWatcher.Disarm();
        StartMotionAnimation(show: false, targetWidthDip: _currentWidthDip, durationMs: 165.0);
    }

    private void StartMotionAnimation(bool show, double targetWidthDip, double durationMs, bool initializeShow = false)
    {
        int gen = ++_motionGeneration;
        _targetShow = show;
        _widthTargetDip = targetWidthDip;
        _currentWidthDip = targetWidthDip;
        PositionWindow();
        ElementCompositionPreview.SetIsTranslationEnabled(FlyoutCard, true);
        var visual = ElementCompositionPreview.GetElementVisual(FlyoutCard);
        visual.CenterPoint = new Vector3((float)targetWidthDip, (float)(FlyoutHeightDip / 2), 0);
        var hidden = new Vector3((float)(targetWidthDip + RightMarginDip), 0, 0);
        var target = show ? Vector3.Zero : hidden;
        var endScale = show ? Vector3.One : new Vector3(.94f, .94f, 1);
        TimeSpan duration = App.GamingMode.IsActive ? TimeSpan.Zero :
            DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(durationMs));
        void Complete()
        {
            if (gen != _motionGeneration) return;
            _isMotionAnimating = false;
            if (!show)
            {
                _isVisible = false;
                _isExpanded = false;
                DisplayPanel.Visibility = Visibility.Collapsed;
                _currentWidthDip = CompactWidthDip;
                Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
            }
            else if (!_isExpanded) DisplayPanel.Visibility = Visibility.Collapsed;
        }
        try
        {
            if (duration <= TimeSpan.Zero)
            {
                foreach (string property in new[] { "Translation", "Opacity", "Scale" }) visual.StopAnimation(property);
                visual.Properties.InsertVector3("Translation", target);
                visual.Opacity = show ? 1 : 0;
                visual.Scale = endScale;
                Complete();
                return;
            }
            _isMotionAnimating = true;
            var comp = visual.Compositor;
            var ease = comp.CreateCubicBezierEasingFunction(new Vector2(.22f, 1), new Vector2(.36f, 1));
            var batch = comp.CreateScopedBatch(CompositionBatchTypes.Animation);
            var slide = comp.CreateVector3KeyFrameAnimation();
            var fade = comp.CreateScalarKeyFrameAnimation();
            var scale = comp.CreateVector3KeyFrameAnimation();
            slide.Duration = fade.Duration = scale.Duration = duration;
            if (initializeShow)
            {
                slide.InsertKeyFrame(0, hidden);
                fade.InsertKeyFrame(0, 0);
                scale.InsertKeyFrame(0, new Vector3(.94f, .94f, 1));
            }
            slide.InsertKeyFrame(1, target, ease);
            fade.InsertKeyFrame(1, show ? 1 : 0, ease);
            scale.InsertKeyFrame(1, endScale, ease);
            visual.StartAnimation("Translation", slide);
            visual.StartAnimation("Opacity", fade);
            visual.StartAnimation("Scale", scale);
            batch.Completed += (_, _) => Complete();
            batch.End();
        }
        catch
        {
            visual.Properties.InsertVector3("Translation", target);
            visual.Opacity = show ? 1 : 0;
            visual.Scale = endScale;
            Complete();
        }
    }

    private void StopMotionAnimation()
    {
        ++_motionGeneration;
        _isMotionAnimating = false;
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
        if (_isInitialized && (!_isVisible || !_targetShow) && App.Settings.BrightnessEdgeSliderEnabled && !App.GamingMode.IsActive)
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
            int x = shownX;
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
            _autoHideTimer.Interval = TimeSpan.FromMilliseconds(ShellIntuitionEngine.ComputeFlyoutDwellMs(FlyoutTriggerKind.PointerExit));
            _autoHideTimer.Start();
        }
    }

    private void RootGrid_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (App.GamingMode.IsActualGamingActive) return;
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
