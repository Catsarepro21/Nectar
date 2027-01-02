using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using WinRT;
using WinRT.Interop;
using Windows.UI;

namespace Nectar.WinUI.Windows;

public sealed partial class VolumeFlyoutWindow : Window
{
    private const double CompactWidthDip = 54.0;
    private const double ExpandedWidthDip = 290.0;
    private const double FlyoutHeightDip = 266.0;
    private const double LeftMarginDip = 12.0;
    private const double BarTrackHeightDip = 148.0;

    private readonly IntPtr _hwnd;
    private readonly DispatcherTimer _autoHideTimer;
    private readonly OverlayDismissWatcher _dismissWatcher;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;
    private IReadOnlyList<AudioOutputDevice> _outputDevices = [];

    private bool _isInitialized;
    private bool _suppressEvents = true;
    private bool _isVisible;
    private bool _isPinned;
    private bool _isExpanded;
    private bool _isPointerInside;
    private bool _isScrubbingMaster;
    private readonly object _audioWriteLock = new();
    private int _masterWheelAccum;
    private int _currentVolume = 50;
    private int _lastRgnW;
    private int _lastRgnH;
    private int _lastRgnRad;
    private bool _currentMuted;
    private int _refreshGen;

    // GPU Compositor horizontal slide (zero per-frame SetWindowPos thrash)
    private bool _isAnimating;
    private int _slideGen;

    public VolumeFlyoutWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        ConfigureAcrylic();
        ApplyGlassPreset(App.Settings.CurrentPreset);

        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ShellIntuitionEngine.ComputeFlyoutDwellMs(FlyoutTriggerKind.KeyOrWheel)) };
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            if (!_isPinned && !_isPointerInside && !_isScrubbingMaster && !(OutputDeviceCombo?.IsDropDownOpen ?? false))
            {
                HideFlyout();
            }
        };

        _dismissWatcher = new OverlayDismissWatcher(
            _hwnd,
            isVisible: () => _isVisible,
            isPinned: () => _isPinned,
            onDismiss: HideFlyout,
            isSuspended: () => _isScrubbingMaster || (OutputDeviceCombo?.IsDropDownOpen ?? false));

        App.Settings.PresetChanged += OnPresetChanged;
        App.GamingMode.GamingModeChanged += OnGamingModeChanged;

        Activated += (_, _) =>
        {
            if (!_isInitialized) return;
            if (_backdropConfig is not null) _backdropConfig.IsInputActive = true;
        };

        var displayWatcher = new Win32InteropHelper.DisplayChangeWatcher(_hwnd, 104, () =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isInitialized) return;
                _lastRgnW = 0;
                PositionAtCurrentSlide();
            });
        });

        Closed += (_, _) =>
        {
            displayWatcher.Dispose();
            StopSlideAnimation();
            _autoHideTimer.Stop();
            _dismissWatcher.Dispose();
            App.Settings.PresetChanged -= OnPresetChanged;
            App.GamingMode.GamingModeChanged -= OnGamingModeChanged;
            _acrylicController?.Dispose();
            _acrylicController = null;
        };

        PositionAtCurrentSlide();
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        _suppressEvents = false;
        _isInitialized = true;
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
        _acrylicController = new DesktopAcrylicController
        {
            Kind = DesktopAcrylicKind.Thin
        };
        _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
    }

    private void OnPresetChanged(object? sender, GlassPresetSpec spec)
    {
        DispatcherQueue.TryEnqueue(() => ApplyGlassPreset(spec));
    }

    private int _elasticPushCount;

    private void ApplyGlassPreset(GlassPresetSpec spec)
    {
        bool isLight = DisplayMotionHelper.ResolveEffectiveTheme(spec) == ElementTheme.Light;
        bool lightweight = App.GamingMode.IsActive || App.StreamingMode.IsActive;
        FlyoutCard.Background = new SolidColorBrush(spec.NotchSurfaceFill);
        FlyoutCard.BorderBrush = GlassChromeHelper.CreateSpecularRimBrush(isLight);
        if (_acrylicController is not null)
        {
            DisplayMotionHelper.ApplyLiquidGlassMaterial(_acrylicController, _backdropConfig, spec, GlassSurfaceKind.Flyout, lightweight);
        }
    }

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

    internal void HandleVolumeKey(int vk)
    {
        _ = Task.Run(() =>
        {
            int vol = App.SystemControl.GetVolumePercent();
            bool muted = App.SystemControl.GetMuted();

            bool hitCeiling = false;
            bool hitFloor = false;
            bool toggledMute = false;
            if (vk == Win32InteropHelper.VK_VOLUME_MUTE)
            {
                muted = !muted;
                toggledMute = true;
                App.SystemControl.SetMuted(muted);
            }
            else if (vk == Win32InteropHelper.VK_VOLUME_UP)
            {
                if (muted) App.SystemControl.SetMuted(false);
                hitCeiling = vol >= 100;
                vol = Math.Clamp(vol + 2, 0, 100);
                App.SystemControl.SetVolumePercent(vol);
                muted = false;
            }
            else if (vk == Win32InteropHelper.VK_VOLUME_DOWN)
            {
                hitFloor = vol <= 0;
                vol = Math.Clamp(vol - 2, 0, 100);
                App.SystemControl.SetVolumePercent(vol);
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                ShowTransient(vol, muted);
                if (hitCeiling) TriggerElasticStretch(atTop: true);
                else if (hitFloor) TriggerElasticStretch(atTop: false);
                else _elasticPushCount = 0;

                if (toggledMute && MasterMuteButton is not null && !DisplayMotionHelper.IsReducedMotionEnabled())
                {
                    MotionKit.EnsureCenterPoint(MasterMuteButton);
                    var v = ElementCompositionPreview.GetElementVisual(MasterMuteButton);
                    v.Scale = new Vector3(0.88f, 0.88f, 1f);
                    v.StartAnimation(nameof(v.Scale), MotionKit.IslandExpandSpring(v.Compositor, Vector3.One));
                }
            });
        });
    }

    /// <summary>
    /// Steps master volume by +/-2% per scroll notch (called from Dock volume wheel or flyout wheel)
    /// and flashes/updates the left-edge capsule flyout.
    /// </summary>
    public void StepMasterVolume(int deltaPercent)
    {
        if (App.GamingMode.IsActualGamingActive) return;
        _ = Task.Run(() =>
        {
            int cur = App.SystemControl.GetVolumePercent();
            bool muted = App.SystemControl.GetMuted();
            int next = Math.Clamp(cur + deltaPercent, 0, 100);
            if (muted && deltaPercent > 0)
            {
                App.SystemControl.SetMuted(false);
                muted = false;
            }
            App.SystemControl.SetVolumePercent(next);
            DispatcherQueue.TryEnqueue(() => ShowTransient(next, muted));
        });
    }

    public void TogglePinned()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isVisible && _isPinned)
            {
                HideFlyout();
                return;
            }

            _isPinned = true;
            _isExpanded = true;
            AppMixerPanel.Visibility = Visibility.Visible;
            _autoHideTimer.Stop();
            RefreshMasterAndMixerAsync();
            ShowFlyout();
        });
    }

    private void ShowTransient(int vol, bool muted)
    {
        ApplyMasterUi(vol, muted);
        if (!_isPinned && !_isPointerInside && !_isScrubbingMaster)
        {
            _autoHideTimer.Stop();
            _autoHideTimer.Interval = TimeSpan.FromMilliseconds(ShellIntuitionEngine.ComputeFlyoutDwellMs(FlyoutTriggerKind.KeyOrWheel));
            _autoHideTimer.Start();
        }
        if (!_isVisible)
        {
            _isExpanded = false;
            AppMixerPanel.Visibility = Visibility.Collapsed;
            ShowFlyout();
        }
    }

    private void OnGamingModeChanged(object? sender, bool active)
    {
        if (active)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isVisible && (App.GamingMode.IsActualGamingActive || !_isPinned))
                {
                    HideFlyout();
                }
            });
        }
    }

    internal void ShowFromEdge()
    {
        if (_isVisible || !_isInitialized || App.GamingMode.IsActive) return;
        _isPinned = _isExpanded = false;
        AppMixerPanel.Visibility = Visibility.Collapsed;
        RefreshMasterAndMixerAsync();
        ShowFlyout();
        _autoHideTimer.Stop();
        _autoHideTimer.Interval = TimeSpan.FromMilliseconds(ShellIntuitionEngine.ComputeFlyoutDwellMs(FlyoutTriggerKind.EdgeReveal));
        _autoHideTimer.Start();
    }

    internal bool TrackPointer(Win32InteropHelper.POINT pt)
    {
        if (!_isVisible || _isPinned) return false;
        if (!_isAnimating)
        {
            bool comboOpen = OutputDeviceCombo?.IsDropDownOpen ?? false;
            bool insideRect = Win32InteropHelper.GetWindowRect(_hwnd, out var rect)
                && pt.X >= rect.Left - 8 && pt.X <= rect.Right + 8
                && pt.Y >= rect.Top - 8 && pt.Y <= rect.Bottom + 8;

            if (_isPointerInside || _isScrubbingMaster || comboOpen || insideRect)
            {
                _autoHideTimer.Stop();
            }
            else if (!_autoHideTimer.IsEnabled)
            {
                _autoHideTimer.Interval = TimeSpan.FromMilliseconds(ShellIntuitionEngine.ComputeFlyoutDwellMs(FlyoutTriggerKind.PointerExit));
                _autoHideTimer.Start();
            }
        }
        return true;
    }

    private void ShowFlyout()
    {
        bool initializeShow = !Win32InteropHelper.IsWindowVisible(_hwnd);
        _isVisible = true;
        _dismissWatcher.Arm();
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOWNOACTIVATE);
        StartSlideAnimation(show: true, initializeShow);
    }

    public void HideFlyout()
    {
        _isPinned = false;
        _isVisible = false;
        _autoHideTimer.Stop();
        _dismissWatcher.Disarm();
        StartSlideAnimation(show: false);
    }

    private void StartSlideAnimation(bool show, bool initializeShow = false)
    {
        int gen = Interlocked.Increment(ref _slideGen);
        if (show) PositionAtCurrentSlide();

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(FlyoutCard, true);
            var visual = ElementCompositionPreview.GetElementVisual(FlyoutCard);
            double widthDip = _isExpanded ? ExpandedWidthDip : CompactWidthDip;
            float offX = -(float)(widthDip + 16.0);

            visual.CenterPoint = new Vector3(0, (float)(FlyoutHeightDip / 2), 0);
            var duration = App.GamingMode.IsActive ? TimeSpan.Zero : DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(show ? 200.0 : 155.0));
            if (duration <= TimeSpan.Zero)
            {
                _isAnimating = false;
                visual.StopAnimation("Translation");
                visual.StopAnimation("Opacity");
                visual.StopAnimation("Scale");
                visual.Scale = show ? Vector3.One : new Vector3(.94f, .94f, 1);
                visual.Properties.InsertVector3("Translation", show ? Vector3.Zero : new Vector3(offX, 0f, 0f));
                visual.Opacity = show ? 1f : 0f;
                if (!show) Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
                return;
            }

            _isAnimating = true;
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));

            DisplayMotionHelper.BeginCompositorClockBoost();
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            var slideAnim = compositor.CreateVector3KeyFrameAnimation();
            slideAnim.Duration = duration;
            if (initializeShow) slideAnim.InsertKeyFrame(0f, new Vector3(offX, 0f, 0f));
            slideAnim.InsertKeyFrame(1f, show ? Vector3.Zero : new Vector3(offX, 0f, 0f), ease);

            var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
            fadeAnim.Duration = duration;
            if (show)
            {
                if (initializeShow) fadeAnim.InsertKeyFrame(0f, 0f);
                fadeAnim.InsertKeyFrame(1f, 1f, ease);
            }
            else
            {
                fadeAnim.InsertKeyFrame(1f, 0f, ease);
            }

            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.Duration = duration;
            if (initializeShow) scaleAnim.InsertKeyFrame(0, new Vector3(.94f, .94f, 1));
            scaleAnim.InsertKeyFrame(1, show ? Vector3.One : new Vector3(.94f, .94f, 1), ease);
            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Translation", slideAnim);
            visual.StartAnimation("Opacity", fadeAnim);
            batch.Completed += (_, _) =>
            {
                DisplayMotionHelper.EndCompositorClockBoost();
                if (gen != _slideGen) return;
                _isAnimating = false;
                if (!show)
                {
                    Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
                }
            };
            batch.End();
        }
        catch
        {
            _isAnimating = false;
            if (!show) Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        }
    }

    private void StopSlideAnimation()
    {
        Interlocked.Increment(ref _slideGen);
        _isAnimating = false;
    }

    private void PositionAtCurrentSlide()
    {
        try
        {
            var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(IntPtr.Zero);
            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            double widthDip = _isExpanded ? ExpandedWidthDip : CompactWidthDip;

            int wPx = Math.Max(48, (int)Math.Round(widthDip * scale));
            int hPx = Math.Max(200, (int)Math.Round(FlyoutHeightDip * scale));
            int marginPx = (int)Math.Round(LeftMarginDip * scale);
            int radPx = Math.Max(16, (int)Math.Round(22.0 * scale));

            // Park HWND once at on-screen left-center bounds (GPU handles slide translation)
            int x = monitor.rcWork.Left + marginPx;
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

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == global::Windows.System.VirtualKey.Escape)
        {
            HideFlyout();
            e.Handled = true;
        }
    }

    private void RefreshMasterAndMixerAsync()
    {
        int gen = Interlocked.Increment(ref _refreshGen);
        _ = Task.Run(() =>
        {
            int vol = App.SystemControl.GetVolumePercent();
            bool muted = App.SystemControl.GetMuted();
            IReadOnlyList<AudioOutputDevice> devices = _isExpanded ? App.SystemControl.GetAudioOutputDevices() : [];
            var sessions = _isExpanded ? App.AudioMixer.GetActiveSessions() : [];

            DispatcherQueue.TryEnqueue(() =>
            {
                if (gen != _refreshGen) return;
                ApplyMasterUi(vol, muted);
                if (_isExpanded)
                {
                    PopulateOutputDevices(devices);
                    PopulateAppSessions(sessions);
                }
            });
        });
    }

    private void ApplyMasterUi(int vol, bool muted)
    {
        _currentVolume = Math.Clamp(vol, 0, 100);
        _currentMuted = muted;
        MasterVolumeText.Text = _currentVolume.ToString();
        MasterMuteIcon.Glyph = muted || _currentVolume == 0 ? "\uE74F" : (_currentVolume < 45 ? "\uE993" : "\uE767");

        double fillH = muted ? 0.0 : Math.Round((_currentVolume / 100.0) * (BarTrackHeightDip - 2.0));
        MasterBarFill.Height = Math.Clamp(fillH, 0.0, BarTrackHeightDip - 2.0);
        MasterBarFill.Opacity = muted ? 0.35 : 1.0;
        MasterBarFill.CornerRadius = new CornerRadius(Math.Min(7.0, Math.Max(2.0, fillH * 0.5)));
        MasterBarFill.Background = muted
            ? new SolidColorBrush(Color.FromArgb(72, 255, 255, 255))
            : new SolidColorBrush(Color.FromArgb(220, 244, 247, 252));
    }

    private void UpdateMasterFromPointer(PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(MasterBarTrack).Position;
        double h = MasterBarTrack.ActualHeight > 0 ? MasterBarTrack.ActualHeight : BarTrackHeightDip;
        double ratio = Math.Clamp(1.0 - (pt.Y / h), 0.0, 1.0);
        int nextVol = (int)Math.Round(ratio * 100.0);
        if (nextVol == _currentVolume && !_currentMuted) return;

        ApplyMasterUi(nextVol, muted: false);
        _ = Task.Run(() =>
        {
            lock (_audioWriteLock)
            {
                App.SystemControl.SetMuted(false);
                App.SystemControl.SetVolumePercent(nextVol);
            }
        });
    }

    private void MasterBarTrack_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isScrubbingMaster = true;
        _autoHideTimer.Stop();
        MasterBarTrack.CapturePointer(e.Pointer);
        UpdateMasterFromPointer(e);
    }

    private void MasterBarTrack_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isScrubbingMaster) return;
        UpdateMasterFromPointer(e);
    }

    private void MasterBarTrack_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isScrubbingMaster) return;
        _isScrubbingMaster = false;
        MasterBarTrack.ReleasePointerCapture(e.Pointer);
        if (!_isPinned && !_isPointerInside) _autoHideTimer.Start();
    }

    private void MasterBarTrack_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _isScrubbingMaster = false;
        if (!_isPinned && !_isPointerInside && !(OutputDeviceCombo?.IsDropDownOpen ?? false))
        {
            _autoHideTimer.Start();
        }
    }

    private void RootGrid_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (e.Handled || App.GamingMode.IsActualGamingActive) return;
        _masterWheelAccum += e.GetCurrentPoint(RootGrid).Properties.MouseWheelDelta;
        if (Math.Abs(_masterWheelAccum) >= 120)
        {
            int step = _masterWheelAccum > 0 ? 2 : -2;
            _masterWheelAccum %= 120;
            StepMasterVolume(step);
        }
        e.Handled = true;
    }

    private void PopulateOutputDevices(IReadOnlyList<AudioOutputDevice> devices)
    {
        if (OutputDeviceCombo is null || OutputDeviceCombo.IsDropDownOpen) return;
        _suppressEvents = true;
        try
        {
            _outputDevices = devices;
            OutputDeviceCombo.Items.Clear();
            int defaultIdx = -1;
            for (int i = 0; i < devices.Count; i++)
            {
                OutputDeviceCombo.Items.Add(devices[i].Name);
                if (devices[i].IsDefault) defaultIdx = i;
            }
            if (defaultIdx >= 0) OutputDeviceCombo.SelectedIndex = defaultIdx;
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void PopulateAppSessions(List<AudioSessionItem> sessions)
    {
        AppSessionsList.Children.Clear();
        if (sessions.Count == 0)
        {
            AppSessionsList.Children.Add(new TextBlock
            {
                Text = "No active app audio streams",
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 138, 148, 166)),
                Margin = new Thickness(2, 10, 2, 0)
            });
            return;
        }

        foreach (var s in sessions)
        {
            var captured = s;
            int appVol = (int)Math.Round(captured.Volume * 100.0);
            bool appMuted = captured.IsMuted;

            var row = new StackPanel { Spacing = 5 };

            var header = new Grid { ColumnSpacing = 6 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            object iconContent;
            if (captured.IconBgra is not null && captured.IconWidth > 0 && captured.IconHeight > 0)
            {
                var bmp = new WriteableBitmap(captured.IconWidth, captured.IconHeight);
                using (var stream = bmp.PixelBuffer.AsStream())
                {
                    stream.Write(captured.IconBgra, 0, captured.IconBgra.Length);
                }
                bmp.Invalidate();
                iconContent = new Image { Source = bmp, Width = 15, Height = 15, VerticalAlignment = VerticalAlignment.Center };
            }
            else
            {
                iconContent = new FontIcon { Glyph = "\uE8D6", FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(255, 168, 178, 194)) };
            }
            var iconBtn = new Button
            {
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = iconContent
            };
            ToolTipService.SetToolTip(iconBtn, "Mute / Unmute app");
            Grid.SetColumn(iconBtn, 0);
            header.Children.Add(iconBtn);

            var nameTb = new TextBlock
            {
                Text = captured.DisplayName,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(nameTb, 1);
            header.Children.Add(nameTb);

            var pctTb = new TextBlock
            {
                Text = $"{appVol}%",
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 160, 170, 186)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(pctTb, FontNumeralAlignment.Tabular);
            Grid.SetColumn(pctTb, 2);
            header.Children.Add(pctTb);

            var muteIcon = new FontIcon
            {
                Glyph = appMuted ? "\uE74F" : "\uE767",
                FontSize = 10,
                Foreground = new SolidColorBrush(appMuted ? Color.FromArgb(255, 248, 113, 113) : Color.FromArgb(255, 190, 200, 214))
            };
            var muteBtn = new Button
            {
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)),
                BorderThickness = new Thickness(0),
                Content = muteIcon
            };
            Grid.SetColumn(muteBtn, 3);
            header.Children.Add(muteBtn);

            // Tactile horizontal capsule bar for per-app volume (no stock knob)
            const double barW = 198.0;
            var fillBar = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Height = 14,
                Width = appMuted ? 0 : Math.Round(barW * (appVol / 100.0)),
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(Color.FromArgb(220, 216, 228, 240)),
                IsHitTestVisible = false
            };
            var track = new Border
            {
                Height = 14,
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
                Child = fillBar
            };

            void SetAppVol(int next)
            {
                appVol = Math.Clamp(next, 0, 100);
                appMuted = false;
                pctTb.Text = $"{appVol}%";
                muteIcon.Glyph = "\uE767";
                muteIcon.Foreground = new SolidColorBrush(Color.FromArgb(255, 190, 200, 214));
                double actualW = track.ActualWidth > 0 ? track.ActualWidth : barW;
                fillBar.Width = Math.Round(actualW * (appVol / 100.0));
                VolumeMemory.Remember(captured,appVol);
                float v = appVol / 100f;
                _ = Task.Run(() => App.AudioMixer.SetSessionVolumeAndUnmute(captured.ProcessId, v));
            }

            bool draggingApp = false;
            track.PointerPressed += (_, args) =>
            {
                draggingApp = true;
                track.CapturePointer(args.Pointer);
                double w = track.ActualWidth > 0 ? track.ActualWidth : barW;
                SetAppVol((int)Math.Round(Math.Clamp(args.GetCurrentPoint(track).Position.X / w, 0, 1) * 100));
            };
            track.PointerMoved += (_, args) =>
            {
                if (!draggingApp) return;
                double w = track.ActualWidth > 0 ? track.ActualWidth : barW;
                SetAppVol((int)Math.Round(Math.Clamp(args.GetCurrentPoint(track).Position.X / w, 0, 1) * 100));
            };
            track.PointerReleased += (_, args) =>
            {
                draggingApp = false;
                track.ReleasePointerCapture(args.Pointer);
            };
            track.PointerCaptureLost += (_, _) => draggingApp = false;

            void ToggleAppMute()
            {
                appMuted = !appMuted;
                muteIcon.Glyph = appMuted ? "\uE74F" : "\uE767";
                muteIcon.Foreground = new SolidColorBrush(appMuted ? Color.FromArgb(255, 248, 113, 113) : Color.FromArgb(255, 190, 200, 214));
                double actualW = track.ActualWidth > 0 ? track.ActualWidth : barW;
                fillBar.Width = appMuted ? 0 : Math.Round(actualW * (appVol / 100.0));
                bool mState = appMuted;
                _ = Task.Run(() => App.AudioMixer.SetSessionMute(captured.ProcessId, mState));
            }
            muteBtn.Click += (_, _) => ToggleAppMute();
            iconBtn.Click += (_, _) => ToggleAppMute();

            row.Children.Add(header);
            row.Children.Add(track);

            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(14, 255, 255, 255)),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 6, 8, 7),
                Child = row
            };
            // Per-app mouse wheel on track steps that specific app by +/-4% (120-delta accumulated)
            int appWheelAccum = 0;
            track.PointerWheelChanged += (_, args) =>
            {
                if (App.GamingMode.IsActualGamingActive) return;
                appWheelAccum += args.GetCurrentPoint(track).Properties.MouseWheelDelta;
                if (Math.Abs(appWheelAccum) >= 120)
                {
                    int step = appWheelAccum > 0 ? 4 : -4;
                    appWheelAccum %= 120;
                    SetAppVol(appVol + step);
                }
                args.Handled = true;
            };

            AppSessionsList.Children.Add(card);
        }
    }

    private void MasterMute_Click(object sender, RoutedEventArgs e)
    {
        _ = Task.Run(() =>
        {
            bool next = !App.SystemControl.GetMuted();
            App.SystemControl.SetMuted(next);
            int vol = App.SystemControl.GetVolumePercent();
            DispatcherQueue.TryEnqueue(() => ApplyMasterUi(vol, next));
        });
    }

    private void ExpandMixer_Click(object sender, RoutedEventArgs e)
    {
        _isExpanded = !_isExpanded;
        AppMixerPanel.Visibility = _isExpanded ? Visibility.Visible : Visibility.Collapsed;
        PositionAtCurrentSlide();
        if (_isExpanded)
        {
            _autoHideTimer.Stop();
            RefreshMasterAndMixerAsync();
        }
    }

    private void OutputDeviceCombo_DropDownClosed(object sender, object e)
    {
        if (!_isPinned && _isVisible && !_isScrubbingMaster && !_isPointerInside)
        {
            _autoHideTimer.Start();
        }
    }

    private void OutputDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        int idx = OutputDeviceCombo.SelectedIndex;
        if (idx >= 0 && idx < _outputDevices.Count)
        {
            string id = _outputDevices[idx].Id;
            _ = Task.Run(() => App.SystemControl.SetDefaultAudioOutputDevice(id));
        }
    }

    private void CloseFlyout_Click(object sender, RoutedEventArgs e) => HideFlyout();

    private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = true;
        _autoHideTimer.Stop();
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = false;
        if (!_isPinned && _isVisible && !_isScrubbingMaster && !(OutputDeviceCombo?.IsDropDownOpen ?? false))
        {
            _autoHideTimer.Interval = TimeSpan.FromMilliseconds(ShellIntuitionEngine.ComputeFlyoutDwellMs(FlyoutTriggerKind.PointerExit));
            _autoHideTimer.Start();
        }
    }
}
