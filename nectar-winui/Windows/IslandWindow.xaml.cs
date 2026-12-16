using System.Diagnostics;
using System.Numerics;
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
using Microsoft.UI.Xaml.Shapes;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using WinRT;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

public sealed partial class IslandWindow : Window
{
    private const double CollapsedIdleWidth = 224.0;
    private const double CollapsedMediaWidth = 280.0;
    private const double CollapsedHeight = 38.0;
    private const double ExpandedWidth = 580.0;
    private const double TopMarginDip = 10.0;

    private readonly IntPtr _hwnd;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _mediaTickTimer;
    private readonly DispatcherTimer _focusTimer;
    private readonly DispatcherTimer _hoverExpandTimer;
    private readonly DispatcherTimer _collapseDelayTimer;
    private readonly DispatcherTimer _focusGoalSaveTimer;
    private readonly List<string> _queuedDropFiles = [];
    private List<AudioOutputDevice> _audioDevices = [];

    private bool _isInitialized;
    private bool _suppressSliderEvents = true;
    private bool _suppressDeviceEvents = true;
    private bool _isExpanded;
    private int _activeTab;
    private bool _isPointerInside;
    private string _lastClockMinute = string.Empty;
    private string _lastMediaSignature = string.Empty;
    private IRandomAccessStreamReference? _lastThumbRef;
    private TimeSpan _lastDuration = TimeSpan.Zero;
    private int _eqTick;
    private bool _dndEnabled;

    // Geometry cache to avoid redundant SetWindowPos / SetWindowRgn calls
    private int _lastAppliedWidthPx;
    private int _lastAppliedHeightPx;
    private int _lastAppliedRadPx;

    // RAM-cached live telemetry & controls (zero synchronous WMI/COM on UI thread)
    private int _cachedVolume = 50;
    private bool _cachedMuted;
    private int _cachedBrightness = 80;
    private bool _cachedBrightnessSupported = true;
    private int _cachedCpu;
    private int _cachedRam;
    private int _pendingBrightness = -1;
    private int _brightnessWorkerActive;
    private int _metricsRefreshInFlight;
    private int _controlsRefreshInFlight;
    private int _audioDevicesRefreshInFlight;

    // Focus timer & debounced disk write state
    private int _focusPresetMinutes = 25;
    private TimeSpan _focusRemaining = TimeSpan.FromMinutes(25);
    private bool _focusRunning;
    private string _lastSavedFocusGoal = string.Empty;

    public IslandWindow()
    {
        _suppressSliderEvents = true;
        _suppressDeviceEvents = true;
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        try
        {
            ConfigureWindowChrome();
            ConfigureObsidianAcrylic();

            // Enable Translation on each tab panel for lightweight GPU transitions
            foreach (var p in new FrameworkElement[] { PanelStatus, PanelMedia, PanelControls, PanelClips, PanelFocus, PanelDrop })
            {
                ElementCompositionPreview.SetIsTranslationEnabled(p, true);
            }

            ApplyAccent(App.Accent.CurrentAccent);
            ApplyWeather(App.Weather.Current);
            ApplyMedia(App.Media.Current);
            UpdateClock();
            ApplyCachedSystemMetrics();
            ApplyCachedControlCenterState();
            RefreshClipsList();
            LoadFocusGoal();
            UpdateFocusPresetVisuals();
            UpdateFocusText();
            RenderFocusRing();
            RenderDropShelf();
            ApplyNekoDrop(App.NekoDrop.Current);
            SetExpanded(false);
            _isInitialized = true;
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"IslandWindow ctor error: {ex}");
        }

        App.Accent.AccentChanged += OnAccentChanged;
        App.Weather.WeatherChanged += OnWeatherChanged;
        App.Media.MediaChanged += OnMediaChanged;
        App.NekoDrop.SnapshotChanged += OnNekoDropChanged;
        App.Taskbar.HideTaskbarChanged += OnHideTaskbarChanged;
        App.Dock.VisibilityModeChanged += OnDockVisibilityChanged;
        App.ClipboardHistory.HistoryChanged += OnClipboardHistoryChanged;

        // Low-overhead clock tick (only touches UI when minute changes; CPU/RAM only when expanded on Status tab)
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _clockTimer.Tick += (_, _) =>
        {
            UpdateClock();
            if (_isExpanded && _activeTab == 0)
            {
                RefreshSystemMetricsAsync();
            }
        };
        _clockTimer.Start();

        // Demand-driven media tick: only runs while media is actively playing
        _mediaTickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _mediaTickTimer.Tick += (_, _) =>
        {
            if (App.Media.Current.IsPlaying)
            {
                App.Media.RefreshTimelineOnly();
                AnimateEqualizerBars();
            }
            else
            {
                _mediaTickTimer.Stop();
            }
        };

        _focusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _focusTimer.Tick += OnFocusTick;

        // 80ms hover-intent debounce so brushing past top edge doesn't thrash expand/collapse
        _hoverExpandTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _hoverExpandTimer.Tick += (_, _) =>
        {
            _hoverExpandTimer.Stop();
            if (_isPointerInside && !_isExpanded)
            {
                _activeTab = App.Media.Current.HasSession ? 1 : 0;
                SetExpanded(true);
            }
        };

        _collapseDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _collapseDelayTimer.Tick += (_, _) =>
        {
            _collapseDelayTimer.Stop();
            if (!_isPointerInside && _isExpanded && !_focusRunning)
            {
                SetExpanded(false);
            }
        };

        // 1500ms debounce for focus_goal.txt (zero disk writes per keystroke)
        _focusGoalSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _focusGoalSaveTimer.Tick += (_, _) =>
        {
            _focusGoalSaveTimer.Stop();
            PersistFocusGoalIfChanged();
        };

        Activated += (_, _) =>
        {
            if (!_isInitialized) return;
            Win32InteropHelper.ApplyBorderlessOverlayStyles(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND, nonActivating: true);
        };

        Closed += (_, _) =>
        {
            _clockTimer.Stop();
            _mediaTickTimer.Stop();
            _focusTimer.Stop();
            _hoverExpandTimer.Stop();
            _collapseDelayTimer.Stop();
            _focusGoalSaveTimer.Stop();
            PersistFocusGoalIfChanged();
            App.Accent.AccentChanged -= OnAccentChanged;
            App.Weather.WeatherChanged -= OnWeatherChanged;
            App.Media.MediaChanged -= OnMediaChanged;
            App.NekoDrop.SnapshotChanged -= OnNekoDropChanged;
            App.Taskbar.HideTaskbarChanged -= OnHideTaskbarChanged;
            App.Dock.VisibilityModeChanged -= OnDockVisibilityChanged;
            App.ClipboardHistory.HistoryChanged -= OnClipboardHistoryChanged;
            _acrylicController?.Dispose();
            _acrylicController = null;
        };
    }

    public void OpenExpandedTab(int tabIndex)
    {
        _activeTab = Math.Clamp(tabIndex, 0, 5);
        SetExpanded(true);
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

    private void ConfigureObsidianAcrylic()
    {
        if (!DesktopAcrylicController.IsSupported())
        {
            PillSurface.Background = new SolidColorBrush(Color.FromArgb(242, 9, 11, 16));
            return;
        }

        _backdropConfig = new SystemBackdropConfiguration
        {
            IsInputActive = true,
            Theme = SystemBackdropTheme.Dark
        };

        _acrylicController = new DesktopAcrylicController
        {
            Kind = DesktopAcrylicKind.Thin,
            TintColor = Color.FromArgb(255, 9, 11, 16),
            TintOpacity = 0.86f,
            LuminosityOpacity = 0.92f,
            FallbackColor = Color.FromArgb(242, 9, 11, 16)
        };

        _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
    }

    private void SetExpanded(bool expanded)
    {
        _isExpanded = expanded;
        CollapsedView.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        ExpandedView.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;

        PillSurface.CornerRadius = new CornerRadius(expanded ? 24 : 19);
        PillSurface.Padding = expanded ? new Thickness(16, 12, 16, 14) : new Thickness(12, 4, 12, 4);

        ResizeAndPositionIsland();

        if (expanded)
        {
            ApplyActiveTabVisuals(animateTabSlide: true);
            RefreshActiveTabAsync();
        }
    }

    private double GetExpandedHeightForTab(int tab) => tab switch
    {
        0 => 320.0, // Status
        1 => 328.0, // Media
        2 => 332.0, // Controls
        3 => 348.0, // Clips
        4 => 296.0, // Focus
        5 => 332.0, // Drop
        _ => 320.0
    };

    private void ResizeAndPositionIsland()
    {
        try
        {
            var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            int monitorW = monitor.rcMonitor.Width;
            int monitorH = monitor.rcMonitor.Height;
            if (monitorW <= 0 || monitorH <= 0) return;

            double widthDip = _isExpanded
                ? ExpandedWidth
                : (App.Media.Current.HasSession ? CollapsedMediaWidth : CollapsedIdleWidth);
            double heightDip = _isExpanded ? GetExpandedHeightForTab(_activeTab) : CollapsedHeight;
            double radiusDip = _isExpanded ? 24.0 : 19.0;

            int widthPx = Math.Max(180, (int)Math.Round(widthDip * scale));
            int heightPx = Math.Max(34, (int)Math.Round(heightDip * scale));
            int radPx = Math.Max(12, (int)Math.Round(radiusDip * scale));

            if (widthPx == _lastAppliedWidthPx && heightPx == _lastAppliedHeightPx && radPx == _lastAppliedRadPx)
            {
                return;
            }

            _lastAppliedWidthPx = widthPx;
            _lastAppliedHeightPx = heightPx;
            _lastAppliedRadPx = radPx;

            int x = monitor.rcMonitor.Left + (monitorW - widthPx) / 2;
            int y = monitor.rcMonitor.Top + (int)Math.Round(TopMarginDip * scale);

            Win32InteropHelper.SetWindowPos(
                _hwnd,
                Win32InteropHelper.HWND_TOPMOST,
                x,
                y,
                widthPx,
                heightPx,
                Win32InteropHelper.SWP_NOACTIVATE | Win32InteropHelper.SWP_SHOWWINDOW | Win32InteropHelper.SWP_FRAMECHANGED);

            IntPtr rgn = Win32InteropHelper.CreateRoundRectRgn(0, 0, widthPx + 1, heightPx + 1, radPx * 2, radPx * 2);
            Win32InteropHelper.ApplyWindowRegion(_hwnd, rgn, true);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"IslandWindow.ResizeAndPositionIsland error: {ex.Message}");
        }
    }

    private void ApplyActiveTabVisuals(bool animateTabSlide = true)
    {
        Button[] btns = [TabBtnStatus, TabBtnMedia, TabBtnControls, TabBtnClips, TabBtnFocus, TabBtnDrop];
        TextBlock[] labels = [TabLabelStatus, TabLabelMedia, TabLabelControls, TabLabelClips, TabLabelFocus, TabLabelDrop];
        FontIcon[] icons = [TabIconStatus, TabIconMedia, TabIconControls, TabIconClips, TabIconFocus, TabIconDrop];
        Grid[] panels = [PanelStatus, PanelMedia, PanelControls, PanelClips, PanelFocus, PanelDrop];

        var activeBg = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250));
        var activeFg = new SolidColorBrush(Color.FromArgb(255, 9, 11, 16));
        var idleBg = new SolidColorBrush(Color.FromArgb(255, 22, 25, 34));
        var idleFg = new SolidColorBrush(Color.FromArgb(255, 160, 170, 186));

        for (int i = 0; i < btns.Length; i++)
        {
            bool active = i == _activeTab;
            btns[i].Width = active ? 92 : 34;
            btns[i].Padding = active ? new Thickness(10, 0, 10, 0) : new Thickness(0);
            btns[i].Background = active ? activeBg : idleBg;
            labels[i].Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            labels[i].Foreground = active ? activeFg : idleFg;
            icons[i].Foreground = active ? activeFg : idleFg;
            panels[i].Visibility = active ? Visibility.Visible : Visibility.Collapsed;

            if (active && animateTabSlide)
            {
                AnimateTabPanelEntrance(panels[i]);
            }
        }
    }

    private static void AnimateTabPanelEntrance(FrameworkElement panel)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(panel);
            var compositor = visual.Compositor;

            visual.Properties.InsertVector3("Translation", new Vector3(0f, 6f, 0f));
            visual.Opacity = 0f;

            var transAnim = compositor.CreateSpringVector3Animation();
            transAnim.DampingRatio = 0.82f;
            transAnim.Period = TimeSpan.FromMilliseconds(34);
            transAnim.FinalValue = Vector3.Zero;
            visual.StartAnimation("Translation", transAnim);

            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.Duration = TimeSpan.FromMilliseconds(130);
            opacityAnim.InsertKeyFrame(1.0f, 1.0f);
            visual.StartAnimation(nameof(visual.Opacity), opacityAnim);
        }
        catch { }
    }

    private void RefreshActiveTabAsync()
    {
        if (_activeTab == 0)
        {
            ApplyCachedSystemMetrics();
            RefreshSystemMetricsAsync();
        }
        else if (_activeTab == 1)
        {
            ApplyCachedControlCenterState();
            RefreshAudioOutputDevicesAsync();
            RefreshControlCenterAsync();
        }
        else if (_activeTab == 2)
        {
            ApplyCachedControlCenterState();
            RefreshControlCenterAsync();
            _ = RefreshRadioTilesAsync();
        }
        else if (_activeTab == 3)
        {
            RefreshClipsList();
        }
        else if (_activeTab == 5)
        {
            RenderDropShelf();
            _ = App.NekoDrop.RefreshSnapshotAsync();
        }
    }

    private void TabButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int idx))
        {
            int next = Math.Clamp(idx, 0, 5);
            if (next == _activeTab && _isExpanded) return;
            _activeTab = next;
            ResizeAndPositionIsland();
            ApplyActiveTabVisuals(animateTabSlide: true);
            RefreshActiveTabAsync();
        }
    }

    private void StatusFocusCard_Click(object sender, RoutedEventArgs e)
    {
        _activeTab = 4;
        ResizeAndPositionIsland();
        ApplyActiveTabVisuals(animateTabSlide: true);
    }

    private void StatusMediaCard_Click(object sender, RoutedEventArgs e)
    {
        _activeTab = 1;
        ResizeAndPositionIsland();
        ApplyActiveTabVisuals(animateTabSlide: true);
        RefreshActiveTabAsync();
    }

    private void CollapsedView_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _hoverExpandTimer.Stop();
        _activeTab = App.Media.Current.HasSession ? 1 : 0;
        SetExpanded(true);
    }

    private void CollapseButton_Click(object sender, RoutedEventArgs e)
    {
        _hoverExpandTimer.Stop();
        SetExpanded(false);
    }

    private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = true;
        _collapseDelayTimer.Stop();
        if (!_isExpanded && !_hoverExpandTimer.IsEnabled)
        {
            _hoverExpandTimer.Start();
        }
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = false;
        _hoverExpandTimer.Stop();
        if (_isExpanded && !_focusRunning)
        {
            _collapseDelayTimer.Start();
        }
    }

    private void OnAccentChanged(object? sender, Color color)
    {
        DispatcherQueue.TryEnqueue(() => ApplyAccent(color));
    }

    private void ApplyAccent(Color color)
    {
        var brush = new SolidColorBrush(color);
        IdleAccentDot.Fill = brush;
        EqBar1.Background = brush;
        EqBar2.Background = brush;
        EqBar3.Background = brush;
        EqBar4.Background = brush;
        FocusStartPauseBtn.Background = brush;
        RenderFocusRing();
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        string clockStr = now.ToString("h:mm tt");
        if (clockStr == _lastClockMinute) return;
        _lastClockMinute = clockStr;
        CompactClockText.Text = clockStr;
        StatusClockText.Text = clockStr;
        StatusDateText.Text = now.ToString("dddd, MMM d");
    }

    private void ApplyCachedSystemMetrics()
    {
        StatusCpuBar.Value = _cachedCpu;
        StatusCpuText.Text = $"{_cachedCpu}%";
        StatusRamBar.Value = _cachedRam;
        StatusRamText.Text = $"{_cachedRam}%";
    }

    private void RefreshSystemMetricsAsync()
    {
        if (Interlocked.Exchange(ref _metricsRefreshInFlight, 1) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                var m = App.SystemControl.GetSystemMetrics();
                DispatcherQueue.TryEnqueue(() =>
                {
                    _cachedCpu = m.CpuPercent;
                    _cachedRam = m.RamPercent;
                    if (_isExpanded && _activeTab == 0)
                    {
                        ApplyCachedSystemMetrics();
                    }
                });
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _metricsRefreshInFlight, 0);
            }
        });
    }

    private void OnWeatherChanged(object? sender, WeatherSnapshot snapshot)
    {
        DispatcherQueue.TryEnqueue(() => ApplyWeather(snapshot));
    }

    private void ApplyWeather(WeatherSnapshot s)
    {
        CompactWeatherIcon.Glyph = s.Glyph;
        StatusWeatherIcon.Glyph = s.Glyph;
        CompactTempText.Text = s.IsLoaded ? $"{s.TempFahrenheit}°" : "--°";
        StatusTempText.Text = s.IsLoaded ? $"{s.TempFahrenheit}°F" : "--°F";
        StatusConditionText.Text = s.Condition;
        StatusWeatherHighLowText.Text = s.IsLoaded
            ? $"H:{s.HighF}°  L:{s.LowF}°  Feels {s.FeelsLikeF}°"
            : "H:--°  L:--°  Feels --°";
        StatusLocationText.Text = s.Location;
    }

    private void RefreshWeather_Click(object sender, RoutedEventArgs e)
    {
        _ = App.Weather.RefreshAsync(force: true);
    }

    private void OnMediaChanged(object? sender, MediaSnapshot snapshot)
    {
        DispatcherQueue.TryEnqueue(() => ApplyMedia(snapshot));
    }

    private async void ApplyMedia(MediaSnapshot s)
    {
        if (_mediaTickTimer is not null)
        {
            if (s.IsPlaying)
            {
                if (!_mediaTickTimer.IsEnabled) _mediaTickTimer.Start();
            }
            else if (_mediaTickTimer.IsEnabled)
            {
                _mediaTickTimer.Stop();
            }
        }

        CompactIdlePanel.Visibility = s.HasSession ? Visibility.Collapsed : Visibility.Visible;
        CompactMediaPanel.Visibility = s.HasSession ? Visibility.Visible : Visibility.Collapsed;

        string mediaSummary = s.HasSession
            ? (string.IsNullOrWhiteSpace(s.Artist) ? s.Title : $"{s.Title} — {s.Artist}")
            : "No media active";
        StatusMediaPillText.Text = mediaSummary;

        CompactMediaTitle.Text = string.IsNullOrWhiteSpace(s.Title) ? "Playing" : s.Title;
        MediaTitleText.Text = s.HasSession ? s.Title : "Nothing Playing";
        MediaArtistText.Text = s.HasSession ? s.Artist : "Start music or video in any app";
        MediaPlayPauseIcon.Glyph = s.IsPlaying ? "\uE769" : "\uE768";
        MediaPlayPauseIcon.Margin = s.IsPlaying ? new Thickness(0) : new Thickness(1, 0, 0, 0);

        _lastDuration = s.Duration;
        MediaPositionText.Text = FormatDuration(s.Position);
        MediaDurationText.Text = FormatDuration(s.Duration);

        _suppressSliderEvents = true;
        try
        {
            double pct = s.Duration.TotalSeconds > 0
                ? Math.Clamp((s.Position.TotalSeconds / s.Duration.TotalSeconds) * 100.0, 0.0, 100.0)
                : 0.0;
            MediaTimelineSlider.Value = pct;
        }
        finally
        {
            _suppressSliderEvents = false;
        }

        string sig = $"{s.HasSession}:{s.Title}:{s.Artist}";
        if (sig != _lastMediaSignature)
        {
            _lastMediaSignature = sig;
            if (!_isExpanded)
            {
                ResizeAndPositionIsland();
            }
        }

        if (!ReferenceEquals(_lastThumbRef, s.Thumbnail))
        {
            _lastThumbRef = s.Thumbnail;
            if (s.Thumbnail is not null)
            {
                try
                {
                    using var stream = await s.Thumbnail.OpenReadAsync();
                    var bmp = new BitmapImage();
                    await bmp.SetSourceAsync(stream);
                    CompactAlbumArt.Source = bmp;
                    CompactAlbumArt.Visibility = Visibility.Visible;
                    CompactAlbumFallbackIcon.Visibility = Visibility.Collapsed;
                    ExpandedAlbumArt.Source = bmp;
                    ExpandedAlbumArt.Visibility = Visibility.Visible;
                    ExpandedAlbumFallbackIcon.Visibility = Visibility.Collapsed;

                    var dominant = await MediaService.SampleDominantColorAsync(s.Thumbnail);
                    ApplyMediaAmbientBleed(dominant);
                }
                catch
                {
                    ClearAlbumArt();
                }
            }
            else
            {
                ClearAlbumArt();
            }
        }
    }

    private void ApplyMediaAmbientBleed(Color? dominant)
    {
        if (dominant is null)
        {
            MediaAmbientCard.Background = new SolidColorBrush(Color.FromArgb(255, 18, 21, 30));
            return;
        }

        var c = dominant.Value;
        var bleed = new LinearGradientBrush
        {
            StartPoint = new global::Windows.Foundation.Point(0, 0),
            EndPoint = new global::Windows.Foundation.Point(1, 1)
        };
        bleed.GradientStops.Add(new GradientStop { Color = Color.FromArgb(46, c.R, c.G, c.B), Offset = 0.0 });
        bleed.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 18, 21, 30), Offset = 0.72 });
        MediaAmbientCard.Background = bleed;
    }

    private void ClearAlbumArt()
    {
        CompactAlbumArt.Visibility = Visibility.Collapsed;
        CompactAlbumFallbackIcon.Visibility = Visibility.Visible;
        ExpandedAlbumArt.Visibility = Visibility.Collapsed;
        ExpandedAlbumFallbackIcon.Visibility = Visibility.Visible;
        ApplyMediaAmbientBleed(null);
    }

    private void AnimateEqualizerBars()
    {
        _eqTick = (_eqTick + 1) % 4;
        EqBar1.Height = _eqTick switch { 0 => 6, 1 => 13, 2 => 8, _ => 11 };
        EqBar2.Height = _eqTick switch { 0 => 13, 1 => 7, 2 => 14, _ => 9 };
        EqBar3.Height = _eqTick switch { 0 => 8, 1 => 11, 2 => 5, _ => 13 };
        EqBar4.Height = _eqTick switch { 0 => 11, 1 => 6, 2 => 12, _ => 7 };
    }

    private static string FormatDuration(TimeSpan t)
    {
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}";
        return $"{t.Minutes}:{t.Seconds:D2}";
    }

    private void MediaPrev_Click(object sender, RoutedEventArgs e) => _ = App.Media.SkipPreviousAsync();
    private void MediaPlayPause_Click(object sender, RoutedEventArgs e) => _ = App.Media.TogglePlayPauseAsync();
    private void MediaNext_Click(object sender, RoutedEventArgs e) => _ = App.Media.SkipNextAsync();

    private void MediaTimelineSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_isInitialized || _suppressSliderEvents || _lastDuration.TotalSeconds <= 0) return;
        var preview = TimeSpan.FromSeconds((e.NewValue / 100.0) * _lastDuration.TotalSeconds);
        MediaPositionText.Text = FormatDuration(preview);
    }

    private void MediaTimelineSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isInitialized || _suppressSliderEvents || _lastDuration.TotalSeconds <= 0) return;
        var target = TimeSpan.FromSeconds((MediaTimelineSlider.Value / 100.0) * _lastDuration.TotalSeconds);
        _ = App.Media.SeekAsync(target);
    }

    private void RefreshAudioOutputDevicesAsync()
    {
        if (Interlocked.Exchange(ref _audioDevicesRefreshInFlight, 1) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                var devices = App.SystemControl.GetAudioOutputDevices().ToList();
                DispatcherQueue.TryEnqueue(() =>
                {
                    _suppressDeviceEvents = true;
                    try
                    {
                        _audioDevices = devices;
                        MediaOutputDeviceCombo.Items.Clear();
                        int defaultIdx = -1;
                        for (int i = 0; i < _audioDevices.Count; i++)
                        {
                            MediaOutputDeviceCombo.Items.Add(_audioDevices[i].Name);
                            if (_audioDevices[i].IsDefault) defaultIdx = i;
                        }
                        if (defaultIdx >= 0) MediaOutputDeviceCombo.SelectedIndex = defaultIdx;
                        else if (MediaOutputDeviceCombo.Items.Count > 0) MediaOutputDeviceCombo.SelectedIndex = 0;
                    }
                    finally
                    {
                        _suppressDeviceEvents = false;
                    }
                });
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _audioDevicesRefreshInFlight, 0);
            }
        });
    }

    private void MediaOutputDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressDeviceEvents) return;
        int idx = MediaOutputDeviceCombo.SelectedIndex;
        if (idx >= 0 && idx < _audioDevices.Count)
        {
            string targetId = _audioDevices[idx].Id;
            _ = Task.Run(() => App.SystemControl.SetDefaultAudioOutputDevice(targetId));
        }
    }

    private void ApplyCachedControlCenterState()
    {
        if (CtrlVolumeSlider is null || MediaVolumeSlider is null || CtrlBrightnessSlider is null) return;

        _suppressSliderEvents = true;
        try
        {
            CtrlVolumeSlider.Value = _cachedVolume;
            MediaVolumeSlider.Value = _cachedVolume;
            CtrlVolumeText.Text = _cachedMuted ? "Muted" : $"{_cachedVolume}%";
            MediaVolumeLabel.Text = _cachedMuted ? "Mute" : $"{_cachedVolume}%";
            CtrlMuteIcon.Glyph = _cachedMuted || _cachedVolume == 0 ? "\uE74F" : "\uE767";

            CtrlBrightnessSlider.Value = _cachedBrightness;
            CtrlBrightnessSlider.IsEnabled = _cachedBrightnessSupported;
            CtrlBrightnessText.Text = _cachedBrightnessSupported ? $"{_cachedBrightness}%" : "N/A";
        }
        finally
        {
            _suppressSliderEvents = false;
        }

        UpdateDockAutoHideTile();
        CtrlTaskbarSub.Text = App.Taskbar.HideTaskbar ? "Hidden" : "Visible";
        UpdateDndVisuals();
    }

    private void RefreshControlCenterAsync()
    {
        if (Interlocked.Exchange(ref _controlsRefreshInFlight, 1) != 0) return;
        bool includeBrightness = _activeTab == 2;
        _ = Task.Run(() =>
        {
            try
            {
                int vol = App.SystemControl.GetVolumePercent();
                bool muted = App.SystemControl.GetMuted();
                int bri = includeBrightness ? App.SystemControl.GetBrightnessPercent() : _cachedBrightness;
                bool briSupported = includeBrightness ? App.SystemControl.IsBrightnessSupported : _cachedBrightnessSupported;

                DispatcherQueue.TryEnqueue(() =>
                {
                    _cachedVolume = vol;
                    _cachedMuted = muted;
                    _cachedBrightness = bri;
                    _cachedBrightnessSupported = briSupported;
                    ApplyCachedControlCenterState();
                });
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _controlsRefreshInFlight, 0);
            }
        });
    }

    private async Task RefreshRadioTilesAsync()
    {
        try
        {
            var wifi = await App.SystemControl.GetRadioStateAsync(global::Windows.Devices.Radios.RadioKind.WiFi);
            CtrlWifiSub.Text = wifi.Available ? (wifi.IsOn ? "On" : "Off") : (App.SystemControl.IsNetworkAvailable() ? "Connected" : "Offline");

            var bt = await App.SystemControl.GetRadioStateAsync(global::Windows.Devices.Radios.RadioKind.Bluetooth);
            CtrlBtSub.Text = bt.Available ? (bt.IsOn ? "On" : "Off") : "Settings";
        }
        catch { }
    }

    private void VolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_isInitialized || _suppressSliderEvents || CtrlVolumeSlider is null || MediaVolumeSlider is null) return;
        int val = (int)Math.Round(e.NewValue);
        _cachedVolume = val;
        _cachedMuted = false;

        _suppressSliderEvents = true;
        try
        {
            CtrlVolumeSlider.Value = val;
            MediaVolumeSlider.Value = val;
        }
        finally
        {
            _suppressSliderEvents = false;
        }

        CtrlVolumeText.Text = $"{val}%";
        MediaVolumeLabel.Text = $"{val}%";
        CtrlMuteIcon.Glyph = val == 0 ? "\uE74F" : "\uE767";
        _ = Task.Run(() => App.SystemControl.SetVolumePercent(val));
    }

    private void BrightnessSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_isInitialized || _suppressSliderEvents || CtrlBrightnessSlider is null) return;
        int val = (int)Math.Round(e.NewValue);
        _cachedBrightness = val;
        CtrlBrightnessText.Text = $"{val}%";

        // Coalesce rapid drags onto a single background WMI worker so UI thread never blocks
        Interlocked.Exchange(ref _pendingBrightness, val);
        if (Interlocked.Exchange(ref _brightnessWorkerActive, 1) == 0)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    while (true)
                    {
                        int target = Interlocked.Exchange(ref _pendingBrightness, -1);
                        if (target < 0) break;
                        App.SystemControl.SetBrightnessPercent(target);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _brightnessWorkerActive, 0);
                }
            });
        }
    }

    private void CtrlWifi_Click(object sender, RoutedEventArgs e) => _ = App.SystemControl.ToggleRadioOrOpenSettingsAsync(global::Windows.Devices.Radios.RadioKind.WiFi);
    private void CtrlBt_Click(object sender, RoutedEventArgs e) => _ = App.SystemControl.ToggleRadioOrOpenSettingsAsync(global::Windows.Devices.Radios.RadioKind.Bluetooth);

    private void CtrlMute_Click(object sender, RoutedEventArgs e)
    {
        bool next = !_cachedMuted;
        _cachedMuted = next;
        ApplyCachedControlCenterState();
        _ = Task.Run(() => App.SystemControl.SetMuted(next));
    }

    private void CtrlDnd_Click(object sender, RoutedEventArgs e)
    {
        _dndEnabled = !_dndEnabled;
        UpdateDndVisuals();
    }

    private void UpdateDndVisuals()
    {
        CtrlDndSub.Text = _dndEnabled ? "On" : "Off";
        FocusDndBadge.Text = _dndEnabled ? "DND ON" : "DND OFF";
        FocusDndToggleBtn.Background = _dndEnabled
            ? new SolidColorBrush(Color.FromArgb(255, 59, 130, 246))
            : new SolidColorBrush(Color.FromArgb(255, 26, 30, 42));
    }

    private void CtrlDockAutoHide_Click(object sender, RoutedEventArgs e)
    {
        App.Dock.VisibilityMode = App.Dock.VisibilityMode switch
        {
            DockVisibilityMode.SmartAutoHide => DockVisibilityMode.AlwaysAutoHide,
            DockVisibilityMode.AlwaysAutoHide => DockVisibilityMode.AlwaysVisible,
            _ => DockVisibilityMode.SmartAutoHide
        };
        UpdateDockAutoHideTile();
    }

    private void OnDockVisibilityChanged(object? sender, DockVisibilityMode mode)
    {
        DispatcherQueue.TryEnqueue(UpdateDockAutoHideTile);
    }

    private void UpdateDockAutoHideTile()
    {
        CtrlDockAutoHideSub.Text = App.Dock.VisibilityMode switch
        {
            DockVisibilityMode.SmartAutoHide => "Smart",
            DockVisibilityMode.AlwaysAutoHide => "Auto",
            _ => "Always"
        };
    }

    private void CtrlTaskbar_Click(object sender, RoutedEventArgs e)
    {
        App.Taskbar.HideTaskbar = !App.Taskbar.HideTaskbar;
    }

    private void OnHideTaskbarChanged(object? sender, bool hidden)
    {
        DispatcherQueue.TryEnqueue(() => CtrlTaskbarSub.Text = hidden ? "Hidden" : "Visible");
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app) app.OpenSettings();
    }

    // === CLIPS TAB (RAM-only 15-item history) ===
    private void OnClipboardHistoryChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isExpanded && _activeTab == 3)
            {
                RefreshClipsList();
            }
        });
    }

    private void RefreshClipsList()
    {
        if (ClipsListPanel is null || ClipsHeaderText is null) return;
        ClipsListPanel.Children.Clear();
        var entries = App.ClipboardHistory.Entries;
        ClipsHeaderText.Text = $"Clipboard History ({entries.Count} / 15)";

        if (entries.Count == 0)
        {
            ClipsListPanel.Children.Add(new TextBlock
            {
                Text = "Copy text, links, or files anywhere on Windows to capture them here.",
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 122, 132, 150)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 12, 4, 0)
            });
            return;
        }

        foreach (var entry in entries)
        {
            var row = new Grid
            {
                ColumnSpacing = 8,
                Padding = new Thickness(10, 7, 8, 7)
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var badge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 26, 30, 42)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 2, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = entry.Kind,
                    FontFamily = new FontFamily("Segoe UI Variable"),
                    FontSize = 10,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 147, 197, 253))
                }
            };
            Grid.SetColumn(badge, 0);

            var textStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock
            {
                Text = entry.PreviewText,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });
            textStack.Children.Add(new TextBlock
            {
                Text = entry.CapturedAt.LocalDateTime.ToString("h:mm tt"),
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 9.5,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 122, 132, 150))
            });
            Grid.SetColumn(textStack, 1);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            var captured = entry;

            var copyBtn = new Button
            {
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromArgb(255, 26, 30, 42)),
                BorderThickness = new Thickness(0),
                Content = new FontIcon { Glyph = "\uE8C8", FontSize = 11, Foreground = new SolidColorBrush(Colors.White) }
            };
            ToolTipService.SetToolTip(copyBtn, "Copy");
            copyBtn.Click += (_, _) => App.ClipboardHistory.CopyBack(captured);

            var pinBtn = new Button
            {
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(captured.IsPinned ? Color.FromArgb(255, 59, 130, 246) : Color.FromArgb(255, 26, 30, 42)),
                BorderThickness = new Thickness(0),
                Content = new FontIcon { Glyph = "\uE718", FontSize = 11, Foreground = new SolidColorBrush(Colors.White) }
            };
            ToolTipService.SetToolTip(pinBtn, captured.IsPinned ? "Unpin" : "Pin");
            pinBtn.Click += (_, _) => App.ClipboardHistory.TogglePin(captured.Id);

            actions.Children.Add(copyBtn);
            actions.Children.Add(pinBtn);
            Grid.SetColumn(actions, 2);

            row.Children.Add(badge);
            row.Children.Add(textStack);
            row.Children.Add(actions);

            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 18, 21, 30)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Child = row
            };
            ClipsListPanel.Children.Add(card);
        }
    }

    private void ClipsClear_Click(object sender, RoutedEventArgs e)
    {
        App.ClipboardHistory.ClearUnpinned();
    }

    // === FOCUS TAB ===
    private void FocusPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int mins))
        {
            _focusPresetMinutes = mins;
            _focusRunning = false;
            _focusTimer.Stop();
            _focusRemaining = TimeSpan.FromMinutes(mins);
            FocusStartPauseBtn.Content = "Start";
            UpdateFocusPresetVisuals();
            UpdateFocusText();
            RenderFocusRing();
        }
    }

    private void UpdateFocusPresetVisuals()
    {
        Button[] presets = [PresetBtn15, PresetBtn25, PresetBtn45, PresetBtn60];
        var activeBg = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250));
        var activeFg = new SolidColorBrush(Color.FromArgb(255, 9, 11, 16));
        var idleBg = new SolidColorBrush(Color.FromArgb(255, 22, 25, 34));
        var idleFg = new SolidColorBrush(Color.FromArgb(255, 208, 215, 226));

        foreach (var p in presets)
        {
            bool active = p.Tag?.ToString() == _focusPresetMinutes.ToString();
            p.Background = active ? activeBg : idleBg;
            p.Foreground = active ? activeFg : idleFg;
            p.BorderBrush = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255));
        }
    }

    private void LoadFocusGoal()
    {
        try
        {
            string goalPath = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Nectar", "focus_goal.txt");
            if (File.Exists(goalPath))
            {
                string text = File.ReadAllText(goalPath).Trim();
                _lastSavedFocusGoal = text;
                FocusGoalBox.Text = text;
            }
        }
        catch { }
    }

    private void FocusGoalBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized) return;
        // Debounce 1500ms instead of writing on every keystroke
        _focusGoalSaveTimer.Stop();
        _focusGoalSaveTimer.Start();
    }

    private void FocusGoalBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _focusGoalSaveTimer.Stop();
        PersistFocusGoalIfChanged();
    }

    private void FocusGoalBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            _focusGoalSaveTimer.Stop();
            PersistFocusGoalIfChanged();
        }
    }

    private void PersistFocusGoalIfChanged()
    {
        string current = (FocusGoalBox?.Text ?? string.Empty).Trim();
        if (string.Equals(current, _lastSavedFocusGoal, StringComparison.Ordinal))
        {
            return;
        }
        _lastSavedFocusGoal = current;
        _ = Task.Run(() =>
        {
            try
            {
                string dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Nectar");
                Directory.CreateDirectory(dir);
                File.WriteAllText(System.IO.Path.Combine(dir, "focus_goal.txt"), current);
            }
            catch { }
        });
    }

    private void FocusStartPause_Click(object sender, RoutedEventArgs e)
    {
        _focusRunning = !_focusRunning;
        if (_focusRunning)
        {
            _focusTimer.Start();
            FocusStartPauseBtn.Content = "Pause";
        }
        else
        {
            _focusTimer.Stop();
            FocusStartPauseBtn.Content = "Resume";
        }
        UpdateFocusText();
    }

    private void FocusReset_Click(object sender, RoutedEventArgs e)
    {
        _focusRunning = false;
        _focusTimer.Stop();
        _focusRemaining = TimeSpan.FromMinutes(_focusPresetMinutes);
        FocusStartPauseBtn.Content = "Start";
        UpdateFocusText();
        RenderFocusRing();
    }

    private void OnFocusTick(object? sender, object e)
    {
        if (_focusRemaining.TotalSeconds <= 1)
        {
            _focusRunning = false;
            _focusTimer.Stop();
            _focusRemaining = TimeSpan.Zero;
            FocusStartPauseBtn.Content = "Start";
        }
        else
        {
            _focusRemaining = _focusRemaining.Subtract(TimeSpan.FromSeconds(1));
        }

        UpdateFocusText();
        RenderFocusRing();
    }

    private void UpdateFocusText()
    {
        string mmss = $"{(int)_focusRemaining.TotalMinutes:D2}:{_focusRemaining.Seconds:D2}";
        FocusCountdownText.Text = mmss;
        StatusFocusPillText.Text = _focusRunning ? $"Focus: {mmss} active" : $"Focus: Ready ({_focusPresetMinutes}m)";
    }

    private void RenderFocusRing()
    {
        if (FocusRingCanvas is null) return;
        FocusRingCanvas.Children.Clear();

        double size = 130;
        double cx = size / 2.0;
        double cy = size / 2.0;
        double r = 56;

        var track = new Ellipse
        {
            Width = r * 2,
            Height = r * 2,
            Stroke = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
            StrokeThickness = 6
        };
        Canvas.SetLeft(track, cx - r);
        Canvas.SetTop(track, cy - r);
        FocusRingCanvas.Children.Add(track);

        double total = Math.Max(1.0, _focusPresetMinutes * 60.0);
        double progress = Math.Clamp(_focusRemaining.TotalSeconds / total, 0.0, 1.0);
        if (progress > 0.01)
        {
            double angle = progress * 359.5;
            double rad = (angle - 90.0) * Math.PI / 180.0;
            double endX = cx + r * Math.Cos(rad);
            double endY = cy + r * Math.Sin(rad);

            var fig = new PathFigure
            {
                StartPoint = new global::Windows.Foundation.Point(cx, cy - r),
                IsClosed = false
            };
            fig.Segments.Add(new ArcSegment
            {
                Point = new global::Windows.Foundation.Point(endX, endY),
                Size = new global::Windows.Foundation.Size(r, r),
                IsLargeArc = angle > 180.0,
                SweepDirection = SweepDirection.Clockwise
            });

            var geo = new PathGeometry();
            geo.Figures.Add(fig);
            var arc = new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = geo,
                Stroke = App.Accent.CreateSolidBrush(255),
                StrokeThickness = 6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            FocusRingCanvas.Children.Add(arc);
        }
    }

    // === DROP TAB (File Holding Shelf + NekoDrop Radar) ===
    private void OnNekoDropChanged(object? sender, NekoSnapshot snapshot)
    {
        DispatcherQueue.TryEnqueue(() => ApplyNekoDrop(snapshot));
    }

    private void ApplyNekoDrop(NekoSnapshot s)
    {
        DropRadarTitle.Text = s.Connected ? $"NekoDrop · {s.Devices.Count} nearby" : "NekoDrop Radar";
        DropStatusSubtitle.Text = s.StatusText;
        DropSelectedFilesText.Text = _queuedDropFiles.Count == 1
            ? "1 staged file"
            : $"{_queuedDropFiles.Count} staged files";
        RenderDropRadar(s);
    }

    private void RenderDropShelf()
    {
        if (DropShelfPanel is null) return;
        DropShelfPanel.Children.Clear();

        if (_queuedDropFiles.Count == 0)
        {
            DropShelfPanel.Children.Add(new TextBlock
            {
                Text = "Drag files onto the Island or click Add Files to stage them here.",
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 122, 132, 150))
            });
            DropSelectedFilesText.Text = "0 staged files";
            return;
        }

        DropSelectedFilesText.Text = _queuedDropFiles.Count == 1
            ? "1 staged file"
            : $"{_queuedDropFiles.Count} staged files";

        foreach (var path in _queuedDropFiles.ToList())
        {
            string name = System.IO.Path.GetFileName(path);
            var row = new Grid { ColumnSpacing = 6, Padding = new Thickness(8, 5, 6, 5) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var openBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Content = new TextBlock
                {
                    Text = name,
                    FontFamily = new FontFamily("Segoe UI Variable"),
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250)),
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };
            ToolTipService.SetToolTip(openBtn, $"Reveal {path}");
            string capturedPath = path;
            openBtn.Click += (_, _) =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{capturedPath}\"") { UseShellExecute = true });
                }
                catch { }
            };
            Grid.SetColumn(openBtn, 0);

            var removeBtn = new Button
            {
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromArgb(255, 26, 30, 42)),
                BorderThickness = new Thickness(0),
                Content = new FontIcon { Glyph = "\uE711", FontSize = 9, Foreground = new SolidColorBrush(Color.FromArgb(255, 160, 170, 186)) }
            };
            removeBtn.Click += (_, _) =>
            {
                _queuedDropFiles.Remove(capturedPath);
                RenderDropShelf();
            };
            Grid.SetColumn(removeBtn, 1);

            row.Children.Add(openBtn);
            row.Children.Add(removeBtn);

            DropShelfPanel.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 22, 26, 36)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Child = row
            });
        }
    }

    private void RenderDropRadar(NekoSnapshot s)
    {
        if (RadarCanvas is null) return;
        RadarCanvas.Children.Clear();

        double cx = 105.0;
        double cy = 104.0;
        double[] radii = [34.0, 62.0, 90.0];

        foreach (double rad in radii)
        {
            var fig = new PathFigure { StartPoint = new global::Windows.Foundation.Point(cx - rad, cy), IsClosed = false };
            fig.Segments.Add(new ArcSegment
            {
                Point = new global::Windows.Foundation.Point(cx + rad, cy),
                Size = new global::Windows.Foundation.Size(rad, rad),
                IsLargeArc = false,
                SweepDirection = SweepDirection.Clockwise
            });
            var geo = new PathGeometry();
            geo.Figures.Add(fig);
            RadarCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = geo,
                Stroke = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
                StrokeThickness = 1
            });
        }

        var originDot = new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = App.Accent.CreateSolidBrush(255)
        };
        Canvas.SetLeft(originDot, cx - 5);
        Canvas.SetTop(originDot, cy - 5);
        RadarCanvas.Children.Add(originDot);

        int count = Math.Min(s.Devices.Count, 5);
        for (int i = 0; i < count; i++)
        {
            var peer = s.Devices[i];
            double angle = Math.PI * (0.2 + 0.6 * ((i + 0.5) / Math.Max(1, count)));
            double dist = 56.0 + (i % 2) * 24.0;
            double px = cx - dist * Math.Cos(angle);
            double py = cy - dist * Math.Sin(angle);

            var pBtn = new Button
            {
                Content = peer.Name,
                FontSize = 10,
                Padding = new Thickness(8, 3, 8, 3),
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.FromArgb(255, 30, 36, 52)),
                Foreground = new SolidColorBrush(Colors.White),
                BorderBrush = App.Accent.CreateSolidBrush(200),
                BorderThickness = new Thickness(1)
            };
            var captured = peer;
            pBtn.Click += async (_, _) => await SendQueuedFilesToPeerAsync(captured.Id);
            Canvas.SetLeft(pBtn, Math.Clamp(px - 32, 4, 140));
            Canvas.SetTop(pBtn, Math.Clamp(py - 12, 4, 82));
            RadarCanvas.Children.Add(pBtn);
        }
    }

    private async Task SendQueuedFilesToPeerAsync(string peerId)
    {
        if (_queuedDropFiles.Count == 0)
        {
            await PickFilesAsync();
        }
        if (_queuedDropFiles.Count > 0)
        {
            await App.NekoDrop.SendFilesAsync(peerId, _queuedDropFiles);
        }
    }

    private void DropZone_DragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
        if (!_isExpanded || _activeTab != 5)
        {
            OpenExpandedTab(5);
        }
    }

    private async void DropZone_Drop(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var item in items)
            {
                if (item is StorageFile file && !_queuedDropFiles.Contains(file.Path))
                {
                    _queuedDropFiles.Add(file.Path);
                }
            }
            RenderDropShelf();
        }
    }

    private void DropClearShelf_Click(object sender, RoutedEventArgs e)
    {
        _queuedDropFiles.Clear();
        RenderDropShelf();
    }

    private void DropPickFiles_Click(object sender, RoutedEventArgs e) => _ = PickFilesAsync();

    private async Task PickFilesAsync()
    {
        try
        {
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, _hwnd);
            picker.FileTypeFilter.Add("*");
            var files = await picker.PickMultipleFilesAsync();
            if (files is not null)
            {
                foreach (var f in files)
                {
                    if (!_queuedDropFiles.Contains(f.Path))
                    {
                        _queuedDropFiles.Add(f.Path);
                    }
                }
                RenderDropShelf();
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"PickFilesAsync error: {ex.Message}");
        }
    }

    private void DropReceive_Click(object sender, RoutedEventArgs e) => _ = App.NekoDrop.OpenReceiveAsync();
    private void DropRefresh_Click(object sender, RoutedEventArgs e) => _ = App.NekoDrop.RefreshSnapshotAsync();
}
