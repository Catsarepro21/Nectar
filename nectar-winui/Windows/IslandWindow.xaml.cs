using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Devices.Radios;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

public sealed partial class IslandWindow : Window
{
    private const double TopDetachedOffsetDip = 10.0;
    private const double CollapsedIdleWidthDip = 212.0;
    private const double CollapsedMediaWidthDip = 268.0;
    private const double CollapsedHeightDip = 36.0;
    private const double ExpandedWidthDip = 540.0;

    private static readonly string FocusGoalPath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nectar",
        "focus_goal.txt");

    private readonly IntPtr _hwnd;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;

    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _eqTimer;
    private readonly DispatcherTimer _focusTimer;
    private readonly DispatcherTimer _collapseDelayTimer;
    private readonly DispatcherTimer _dropPollTimer;
    private readonly Random _rng = new();

    private bool _isExpanded;
    private int _activeTabIndex;
    private bool _isInitialized;
    private bool _suppressSliderEvents = true;
    private bool _isDndEnabled;
    private bool _focusRunning;
    private int _focusPresetMinutes = 25;
    private double _focusTotalSeconds = 25.0 * 60.0;
    private TimeSpan _focusRemaining = TimeSpan.FromMinutes(25);
    private List<string> _queuedDropFiles = [];

    public IslandWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        ConfigureObsidianAcrylic();

        App.Accent.AccentChanged += OnAccentChanged;
        App.Media.MediaChanged += OnMediaChanged;
        App.Weather.WeatherChanged += OnWeatherChanged;
        App.Taskbar.HideTaskbarChanged += OnHideTaskbarChanged;
        App.NekoDrop.SnapshotChanged += OnNekoDropChanged;

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) =>
        {
            UpdateClock();
            if (App.Media.Current.HasSession && App.Media.Current.IsPlaying)
            {
                App.Media.RefreshTimelineOnly();
            }
        };
        _clockTimer.Start();

        _eqTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _eqTimer.Tick += (_, _) => AnimateEqualizerBars();

        _focusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _focusTimer.Tick += OnFocusTick;

        _collapseDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        _collapseDelayTimer.Tick += (_, _) =>
        {
            _collapseDelayTimer.Stop();
            if (_isExpanded)
            {
                SetExpanded(false);
            }
        };

        _dropPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _dropPollTimer.Tick += async (_, _) =>
        {
            if (_isExpanded && _activeTabIndex == 4)
            {
                await App.NekoDrop.RefreshSnapshotAsync();
            }
        };
        _dropPollTimer.Start();

        LoadFocusGoal();
        ApplyAccent(App.Accent.CurrentAccent);
        UpdateClock();
        ApplyWeather(App.Weather.Current);
        ApplyMedia(App.Media.Current);
        ApplyNekoDrop(App.NekoDrop.Current);
        UpdateFocusPresetVisuals();
        RenderFocusRing();
        SyncControlCenterState();
        ApplyActiveTabVisuals();
        ResizeAndPositionIsland();

        _isInitialized = true;
        _suppressSliderEvents = false;

        Activated += (_, _) =>
        {
            if (!_isInitialized) return;
            Win32InteropHelper.ApplyBorderlessOverlayStyles(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND, nonActivating: true);
            ResizeAndPositionIsland();
        };

        Closed += (_, _) =>
        {
            _clockTimer.Stop();
            _eqTimer.Stop();
            _focusTimer.Stop();
            _collapseDelayTimer.Stop();
            _dropPollTimer.Stop();
            App.Accent.AccentChanged -= OnAccentChanged;
            App.Media.MediaChanged -= OnMediaChanged;
            App.Weather.WeatherChanged -= OnWeatherChanged;
            App.Taskbar.HideTaskbarChanged -= OnHideTaskbarChanged;
            App.NekoDrop.SnapshotChanged -= OnNekoDropChanged;
            _acrylicController?.Dispose();
            _acrylicController = null;
        };
    }

    public void OpenExpandedTab(int tabIndex)
    {
        if (!_isInitialized) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            _collapseDelayTimer.Stop();
            _activeTabIndex = Math.Clamp(tabIndex, 0, 4);
            SetExpanded(true);
            ApplyActiveTabVisuals();
            ResizeAndPositionIsland();

            if (_activeTabIndex == 2)
            {
                SyncControlCenterState();
                _ = RefreshRadioTilesAsync();
            }
            else if (_activeTabIndex == 3)
            {
                UpdateFocusPresetVisuals();
                RenderFocusRing();
            }
            else if (_activeTabIndex == 4)
            {
                _ = App.NekoDrop.RefreshSnapshotAsync();
            }
        });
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
            PillSurface.Background = new SolidColorBrush(Color.FromArgb(240, 13, 15, 20));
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
            TintColor = Color.FromArgb(255, 14, 16, 22),
            TintOpacity = 0.82f,
            LuminosityOpacity = 0.90f,
            FallbackColor = Color.FromArgb(240, 13, 15, 20)
        };

        _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
    }

    private void SetExpanded(bool expanded)
    {
        if (_isExpanded == expanded)
        {
            return;
        }

        _isExpanded = expanded;
        CollapsedView.Visibility = _isExpanded ? Visibility.Collapsed : Visibility.Visible;
        ExpandedView.Visibility = _isExpanded ? Visibility.Visible : Visibility.Collapsed;
        PillSurface.CornerRadius = new CornerRadius(_isExpanded ? 24 : 18);
        PillSurface.Padding = _isExpanded ? new Thickness(16, 12, 16, 14) : new Thickness(12, 4, 12, 4);

        if (_isExpanded)
        {
            ApplyActiveTabVisuals();
            if (_activeTabIndex == 2)
            {
                SyncControlCenterState();
                _ = RefreshRadioTilesAsync();
            }
            else if (_activeTabIndex == 3)
            {
                UpdateFocusPresetVisuals();
                RenderFocusRing();
            }
            else if (_activeTabIndex == 4)
            {
                _ = App.NekoDrop.RefreshSnapshotAsync();
            }
        }

        ResizeAndPositionIsland();
    }

    private double GetExpandedHeightForTab(int tabIndex) => tabIndex switch
    {
        0 => 226.0,
        1 => 236.0,
        2 => 258.0,
        3 => 248.0,
        4 => 248.0,
        _ => 236.0
    };

    private void ResizeAndPositionIsland()
    {
        try
        {
            var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            if (monitor.rcMonitor.Width <= 0)
            {
                return;
            }

            bool mediaCompact = !_isExpanded && App.Media.Current.HasSession && App.Media.Current.IsPlaying;
            double widthDip = _isExpanded ? ExpandedWidthDip : (mediaCompact ? CollapsedMediaWidthDip : CollapsedIdleWidthDip);
            double heightDip = _isExpanded ? GetExpandedHeightForTab(_activeTabIndex) : CollapsedHeightDip;
            double radiusDip = _isExpanded ? 24.0 : 18.0;

            int widthPx = Math.Max(160, (int)Math.Round(widthDip * scale));
            int heightPx = Math.Max(32, (int)Math.Round(heightDip * scale));
            int x = monitor.rcMonitor.Left + (monitor.rcMonitor.Width - widthPx) / 2;
            int y = monitor.rcMonitor.Top + (int)Math.Round(TopDetachedOffsetDip * scale);

            Win32InteropHelper.SetWindowPos(
                _hwnd,
                Win32InteropHelper.HWND_TOPMOST,
                x,
                y,
                widthPx,
                heightPx,
                Win32InteropHelper.SWP_NOACTIVATE | Win32InteropHelper.SWP_SHOWWINDOW | Win32InteropHelper.SWP_FRAMECHANGED);

            int rPx = (int)Math.Round(radiusDip * scale);
            IntPtr rgn = Win32InteropHelper.CreateRoundRectRgn(0, 0, widthPx + 1, heightPx + 1, rPx * 2, rPx * 2);
            if (rgn != IntPtr.Zero)
            {
                Win32InteropHelper.SetWindowRgn(_hwnd, rgn, true);
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"IslandWindow.ResizeAndPositionIsland error: {ex.Message}");
        }
    }

    private void ApplyActiveTabVisuals()
    {
        PanelStatus.Visibility = _activeTabIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelMedia.Visibility = _activeTabIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanelControls.Visibility = _activeTabIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        PanelFocus.Visibility = _activeTabIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        PanelDrop.Visibility = _activeTabIndex == 4 ? Visibility.Visible : Visibility.Collapsed;

        Button[] tabs = [TabBtnStatus, TabBtnMedia, TabBtnControls, TabBtnFocus, TabBtnDrop];
        TextBlock[] labels = [TabLabelStatus, TabLabelMedia, TabLabelControls, TabLabelFocus, TabLabelDrop];
        FontIcon[] icons = [TabIconStatus, TabIconMedia, TabIconControls, TabIconFocus, TabIconDrop];

        var accent = App.Accent.CurrentAccent;
        var activeBg = new SolidColorBrush(Color.FromArgb(46, accent.R, accent.G, accent.B));
        var activeBorder = new SolidColorBrush(Color.FromArgb(95, accent.R, accent.G, accent.B));
        var idleBg = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255));
        var idleBorder = new SolidColorBrush(Color.FromArgb(14, 255, 255, 255));
        var activeFg = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250));
        var idleFg = new SolidColorBrush(Color.FromArgb(255, 154, 163, 178));

        for (int i = 0; i < tabs.Length; i++)
        {
            bool active = i == _activeTabIndex;
            tabs[i].Width = active ? 92.0 : 34.0;
            tabs[i].Background = active ? activeBg : idleBg;
            tabs[i].BorderBrush = active ? activeBorder : idleBorder;
            labels[i].Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            labels[i].Foreground = activeFg;
            icons[i].Foreground = active ? activeFg : idleFg;
        }
    }

    private void TabButton_Click(object sender, RoutedEventArgs e)
    {
        _collapseDelayTimer.Stop();
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int idx))
        {
            _activeTabIndex = Math.Clamp(idx, 0, 4);
            ApplyActiveTabVisuals();
            ResizeAndPositionIsland();

            if (_activeTabIndex == 2)
            {
                SyncControlCenterState();
                _ = RefreshRadioTilesAsync();
            }
            else if (_activeTabIndex == 3)
            {
                UpdateFocusPresetVisuals();
                RenderFocusRing();
            }
            else if (_activeTabIndex == 4)
            {
                _ = App.NekoDrop.RefreshSnapshotAsync();
            }
        }
    }

    private void StatusFocusCard_Click(object sender, RoutedEventArgs e) => OpenExpandedTab(3);
    private void StatusMediaCard_Click(object sender, RoutedEventArgs e) => OpenExpandedTab(1);

    private void CollapsedView_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _collapseDelayTimer.Stop();
        SetExpanded(true);
    }

    private void CollapseButton_Click(object sender, RoutedEventArgs e)
    {
        _collapseDelayTimer.Stop();
        SetExpanded(false);
    }

    private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _collapseDelayTimer.Stop();
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_isExpanded)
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
        EqBar3.Background = brush;
        MediaAmbientCard.Background = new SolidColorBrush(Color.FromArgb(26, color.R, color.G, color.B));
        MediaAmbientCard.BorderBrush = new SolidColorBrush(Color.FromArgb(52, color.R, color.G, color.B));
        ApplyActiveTabVisuals();
        UpdateFocusPresetVisuals();
        RenderFocusRing();
        RenderDropRadar(App.NekoDrop.Current);
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        CompactClockText.Text = now.ToString("h:mm tt");
        StatusClockText.Text = now.ToString("h:mm:ss tt");
        StatusDateText.Text = now.ToString("dddd, MMMM d");
    }

    private void OnWeatherChanged(object? sender, WeatherSnapshot snapshot)
    {
        DispatcherQueue.TryEnqueue(() => ApplyWeather(snapshot));
    }

    private void ApplyWeather(WeatherSnapshot snapshot)
    {
        string tempText = snapshot.IsLoaded ? $"{snapshot.TempFahrenheit}°" : "--°";
        CompactTempText.Text = tempText;
        CompactWeatherIcon.Glyph = snapshot.Glyph;

        StatusTempText.Text = tempText;
        StatusWeatherIcon.Glyph = snapshot.Glyph;
        StatusConditionText.Text = snapshot.Condition;
        StatusLocationText.Text = snapshot.Location;
    }

    private async void RefreshWeather_Click(object sender, RoutedEventArgs e)
    {
        await App.Weather.RefreshAsync(force: true);
    }

    private void OnMediaChanged(object? sender, MediaSnapshot snapshot)
    {
        DispatcherQueue.TryEnqueue(() => ApplyMedia(snapshot));
    }

    private async void ApplyMedia(MediaSnapshot snapshot)
    {
        bool playing = snapshot.HasSession && snapshot.IsPlaying;
        CompactIdlePanel.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
        CompactMediaPanel.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;

        if (playing)
        {
            if (!_eqTimer.IsEnabled) _eqTimer.Start();
        }
        else
        {
            _eqTimer.Stop();
        }

        string title = string.IsNullOrWhiteSpace(snapshot.Title) ? "Nothing Playing" : snapshot.Title;
        string artist = string.IsNullOrWhiteSpace(snapshot.Artist)
            ? (snapshot.HasSession ? "Active Media Session" : "Start playback in any app")
            : snapshot.Artist;

        CompactMediaTitle.Text = title;
        MediaTitleText.Text = title;
        MediaArtistText.Text = artist;
        StatusMediaPillText.Text = snapshot.HasSession ? title : "Idle";
        MediaPlayPauseIcon.Glyph = snapshot.IsPlaying ? "\uE769" : "\uE768";
        MediaPlayPauseIcon.Margin = snapshot.IsPlaying ? new Thickness(0) : new Thickness(2, 0, 0, 0);

        if (snapshot.Duration > TimeSpan.Zero)
        {
            double pct = Math.Clamp((snapshot.Position.TotalSeconds / snapshot.Duration.TotalSeconds) * 100.0, 0, 100);
            MediaTimelineBar.Value = pct;
            MediaPositionText.Text = FormatDuration(snapshot.Position);
            MediaDurationText.Text = FormatDuration(snapshot.Duration);
        }
        else
        {
            MediaTimelineBar.Value = 0;
            MediaPositionText.Text = "0:00";
            MediaDurationText.Text = "0:00";
        }

        if (snapshot.Thumbnail is not null)
        {
            try
            {
                using var stream = await snapshot.Thumbnail.OpenReadAsync();
                var bmp = new BitmapImage();
                await bmp.SetSourceAsync(stream);
                CompactAlbumArt.Source = bmp;
                CompactAlbumArt.Visibility = Visibility.Visible;
                CompactAlbumFallbackIcon.Visibility = Visibility.Collapsed;

                ExpandedAlbumArt.Source = bmp;
                ExpandedAlbumArt.Visibility = Visibility.Visible;
                ExpandedAlbumFallbackIcon.Visibility = Visibility.Collapsed;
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

        if (!_isExpanded)
        {
            ResizeAndPositionIsland();
        }
    }

    private void ClearAlbumArt()
    {
        CompactAlbumArt.Visibility = Visibility.Collapsed;
        CompactAlbumFallbackIcon.Visibility = Visibility.Visible;
        ExpandedAlbumArt.Visibility = Visibility.Collapsed;
        ExpandedAlbumFallbackIcon.Visibility = Visibility.Visible;
    }

    private void AnimateEqualizerBars()
    {
        EqBar1.Height = _rng.Next(4, 13);
        EqBar2.Height = _rng.Next(5, 14);
        EqBar3.Height = _rng.Next(4, 13);
        EqBar4.Height = _rng.Next(5, 14);
    }

    private static string FormatDuration(TimeSpan ts) =>
        ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");

    private async void MediaPrev_Click(object sender, RoutedEventArgs e) => await App.Media.SkipPreviousAsync();
    private async void MediaPlayPause_Click(object sender, RoutedEventArgs e) => await App.Media.TogglePlayPauseAsync();
    private async void MediaNext_Click(object sender, RoutedEventArgs e) => await App.Media.SkipNextAsync();

    // --- Control Center ---
    private void SyncControlCenterState()
    {
        _suppressSliderEvents = true;
        try
        {
            int vol = App.SystemControl.GetVolumePercent();
            bool muted = App.SystemControl.GetMuted();
            CtrlVolumeSlider.Value = vol;
            MediaVolumeSlider.Value = vol;
            CtrlVolumeText.Text = $"{vol}%";
            MediaVolumeLabel.Text = $"{vol}%";
            CtrlMuteIcon.Glyph = muted ? "\uE74F" : "\uE767";

            int bri = App.SystemControl.GetBrightnessPercent();
            if (App.SystemControl.IsBrightnessSupported && bri >= 0)
            {
                CtrlBrightnessSlider.IsEnabled = true;
                CtrlBrightnessSlider.Value = bri;
                CtrlBrightnessText.Text = $"{bri}%";
            }
            else
            {
                CtrlBrightnessSlider.IsEnabled = false;
                CtrlBrightnessText.Text = "N/A";
            }

            CtrlTaskbarSub.Text = App.Taskbar.HideTaskbar ? "Hidden" : "Visible";
            UpdateDndVisuals();
        }
        finally
        {
            _suppressSliderEvents = false;
        }
    }

    private async Task RefreshRadioTilesAsync()
    {
        var wifi = await App.SystemControl.GetRadioStateAsync(RadioKind.WiFi);
        var bt = await App.SystemControl.GetRadioStateAsync(RadioKind.Bluetooth);
        DispatcherQueue.TryEnqueue(() =>
        {
            CtrlWifiSub.Text = wifi.Available ? (wifi.IsOn ? "Connected" : "Off") : "Settings";
            CtrlBtSub.Text = bt.Available ? (bt.IsOn ? "On" : "Off") : "Settings";
        });
    }

    private void VolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_isInitialized || _suppressSliderEvents || CtrlVolumeSlider is null || MediaVolumeSlider is null || CtrlVolumeText is null || MediaVolumeLabel is null) return;
        int val = (int)Math.Round(e.NewValue);
        App.SystemControl.SetVolumePercent(val);

        _suppressSliderEvents = true;
        CtrlVolumeSlider.Value = val;
        MediaVolumeSlider.Value = val;
        CtrlVolumeText.Text = $"{val}%";
        MediaVolumeLabel.Text = $"{val}%";
        _suppressSliderEvents = false;
    }

    private void BrightnessSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_isInitialized || _suppressSliderEvents || !App.SystemControl.IsBrightnessSupported || CtrlBrightnessText is null) return;
        int val = (int)Math.Round(e.NewValue);
        App.SystemControl.SetBrightnessPercent(val);
        CtrlBrightnessText.Text = $"{val}%";
    }

    private async void CtrlWifi_Click(object sender, RoutedEventArgs e)
    {
        await App.SystemControl.ToggleRadioOrOpenSettingsAsync(RadioKind.WiFi);
        await RefreshRadioTilesAsync();
    }

    private async void CtrlBt_Click(object sender, RoutedEventArgs e)
    {
        await App.SystemControl.ToggleRadioOrOpenSettingsAsync(RadioKind.Bluetooth);
        await RefreshRadioTilesAsync();
    }

    private void CtrlMute_Click(object sender, RoutedEventArgs e)
    {
        bool next = !App.SystemControl.GetMuted();
        App.SystemControl.SetMuted(next);
        SyncControlCenterState();
    }

    private void CtrlDnd_Click(object sender, RoutedEventArgs e)
    {
        _isDndEnabled = !_isDndEnabled;
        UpdateDndVisuals();
    }

    private void UpdateDndVisuals()
    {
        CtrlDndSub.Text = _isDndEnabled ? "Active" : "Off";
        FocusDndBadge.Text = _isDndEnabled ? "DND On" : "DND Off";
        var accent = App.Accent.CurrentAccent;
        CtrlDndBtn.Background = _isDndEnabled
            ? new SolidColorBrush(Color.FromArgb(46, accent.R, accent.G, accent.B))
            : new SolidColorBrush(Color.FromArgb(255, 21, 24, 33));
        CtrlDndBtn.BorderBrush = _isDndEnabled
            ? new SolidColorBrush(Color.FromArgb(110, accent.R, accent.G, accent.B))
            : new SolidColorBrush(Color.FromArgb(18, 255, 255, 255));
    }

    private void CtrlTaskbar_Click(object sender, RoutedEventArgs e)
    {
        App.Taskbar.HideTaskbar = !App.Taskbar.HideTaskbar;
        CtrlTaskbarSub.Text = App.Taskbar.HideTaskbar ? "Hidden" : "Visible";
    }

    private void OnHideTaskbarChanged(object? sender, bool hidden)
    {
        DispatcherQueue.TryEnqueue(() => CtrlTaskbarSub.Text = hidden ? "Hidden" : "Visible");
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            app.OpenSettings();
        }
    }

    // --- Focus Timer Circular Ring, Presets & Goal ---
    private void FocusPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int minutes))
        {
            _focusRunning = false;
            _focusTimer.Stop();
            _focusPresetMinutes = minutes;
            _focusTotalSeconds = minutes * 60.0;
            _focusRemaining = TimeSpan.FromMinutes(minutes);
            FocusStartPauseBtn.Content = "Start";
            UpdateFocusPresetVisuals();
            UpdateFocusText();
        }
    }

    private void UpdateFocusPresetVisuals()
    {
        if (PresetBtn15 is null || PresetBtn25 is null || PresetBtn45 is null || PresetBtn60 is null) return;
        Button[] btns = [PresetBtn15, PresetBtn25, PresetBtn45, PresetBtn60];
        int[] mins = [15, 25, 45, 60];
        var accent = App.Accent.CurrentAccent;

        var activeBg = new SolidColorBrush(Color.FromArgb(46, accent.R, accent.G, accent.B));
        var activeBorder = new SolidColorBrush(Color.FromArgb(115, accent.R, accent.G, accent.B));
        var idleBg = new SolidColorBrush(Color.FromArgb(255, 30, 34, 45));
        var idleBorder = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255));
        var activeFg = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250));
        var idleFg = new SolidColorBrush(Color.FromArgb(255, 154, 163, 178));

        for (int i = 0; i < btns.Length; i++)
        {
            bool active = mins[i] == _focusPresetMinutes;
            btns[i].Background = active ? activeBg : idleBg;
            btns[i].BorderBrush = active ? activeBorder : idleBorder;
            btns[i].Foreground = active ? activeFg : idleFg;
        }
    }

    private void LoadFocusGoal()
    {
        try
        {
            if (File.Exists(FocusGoalPath))
            {
                FocusGoalBox.Text = File.ReadAllText(FocusGoalPath).Trim();
            }
        }
        catch { }
    }

    private void FocusGoalBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || FocusGoalBox is null) return;
        try
        {
            string? dir = System.IO.Path.GetDirectoryName(FocusGoalPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(FocusGoalPath, FocusGoalBox.Text);
        }
        catch { }
    }

    private void FocusStartPause_Click(object sender, RoutedEventArgs e)
    {
        _focusRunning = !_focusRunning;
        if (_focusRunning)
        {
            if (_focusRemaining <= TimeSpan.Zero)
            {
                _focusRemaining = TimeSpan.FromMinutes(_focusPresetMinutes);
            }
            _focusTimer.Start();
            FocusStartPauseBtn.Content = "Pause";
        }
        else
        {
            _focusTimer.Stop();
            FocusStartPauseBtn.Content = "Start";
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
    }

    private void OnFocusTick(object? sender, object e)
    {
        if (_focusRemaining > TimeSpan.Zero)
        {
            _focusRemaining = _focusRemaining.Subtract(TimeSpan.FromSeconds(1));
        }

        if (_focusRemaining <= TimeSpan.Zero)
        {
            _focusRunning = false;
            _focusTimer.Stop();
            FocusStartPauseBtn.Content = "Start";
        }

        UpdateFocusText();
    }

    private void UpdateFocusText()
    {
        string formatted = $"{(int)_focusRemaining.TotalMinutes:00}:{_focusRemaining.Seconds:00}";
        FocusCountdownText.Text = formatted;
        StatusFocusPillText.Text = _focusRunning ? $"{formatted} Active" : $"{formatted} Ready";
        RenderFocusRing();
    }

    private void RenderFocusRing()
    {
        if (FocusRingCanvas is null) return;
        FocusRingCanvas.Children.Clear();

        const double size = 106.0;
        const double stroke = 4.5;
        const double r = (size - stroke) / 2.0 - 2.0;
        const double cx = size / 2.0;
        const double cy = size / 2.0;

        var track = new Ellipse
        {
            Width = r * 2,
            Height = r * 2,
            Stroke = new SolidColorBrush(Color.FromArgb(255, 30, 34, 45)),
            StrokeThickness = stroke
        };
        Canvas.SetLeft(track, cx - r);
        Canvas.SetTop(track, cy - r);
        FocusRingCanvas.Children.Add(track);

        double fraction = Math.Clamp(_focusRemaining.TotalSeconds / Math.Max(1.0, _focusTotalSeconds), 0.0, 1.0);
        if (fraction <= 0.002) return;

        var accent = App.Accent.CurrentAccent;
        if (fraction >= 0.999)
        {
            var fullRing = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Stroke = new SolidColorBrush(accent),
                StrokeThickness = stroke
            };
            Canvas.SetLeft(fullRing, cx - r);
            Canvas.SetTop(fullRing, cy - r);
            FocusRingCanvas.Children.Add(fullRing);
            return;
        }

        double angleRad = (fraction * 360.0 - 90.0) * Math.PI / 180.0;
        var startPt = new Point(cx, cy - r);
        var endPt = new Point(cx + r * Math.Cos(angleRad), cy + r * Math.Sin(angleRad));

        var fig = new PathFigure { StartPoint = startPt, IsClosed = false };
        fig.Segments.Add(new ArcSegment
        {
            Point = endPt,
            Size = new Size(r, r),
            IsLargeArc = fraction > 0.5,
            SweepDirection = SweepDirection.Clockwise
        });

        var geo = new PathGeometry();
        geo.Figures.Add(fig);

        var arcPath = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = geo,
            Stroke = new SolidColorBrush(accent),
            StrokeThickness = stroke,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        FocusRingCanvas.Children.Add(arcPath);
    }

    // --- Nectar Drop Radar ---
    private void OnNekoDropChanged(object? sender, NekoSnapshot snapshot)
    {
        DispatcherQueue.TryEnqueue(() => ApplyNekoDrop(snapshot));
    }

    private void ApplyNekoDrop(NekoSnapshot snapshot)
    {
        DropStatusSubtitle.Text = snapshot.Connected
            ? $"NekoDrop live • {snapshot.Devices.Count} nearby"
            : "NekoDrop offline • LAN ready";
        DropRadarTitle.Text = snapshot.Devices.Count switch
        {
            0 => "0 devices nearby",
            1 => "1 device nearby — click to send",
            _ => $"{snapshot.Devices.Count} devices nearby — click to send"
        };
        RenderDropRadar(snapshot);
    }

    private void RenderDropRadar(NekoSnapshot snapshot)
    {
        if (RadarCanvas is null) return;
        RadarCanvas.Children.Clear();

        const double w = 260.0;
        const double h = 134.0;
        const double cx = w / 2.0;
        const double cy = h - 18.0;
        var accent = App.Accent.CurrentAccent;

        double[] radii = [36.0, 68.0, 100.0];
        foreach (double r in radii)
        {
            var fig = new PathFigure { StartPoint = new Point(cx - r, cy), IsClosed = false };
            fig.Segments.Add(new ArcSegment
            {
                Point = new Point(cx + r, cy),
                Size = new Size(r, r),
                IsLargeArc = false,
                SweepDirection = SweepDirection.Clockwise
            });
            var geo = new PathGeometry();
            geo.Figures.Add(fig);

            RadarCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = geo,
                Stroke = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
                StrokeThickness = 1.0
            });
        }

        RadarCanvas.Children.Add(new Line
        {
            X1 = cx - 108,
            Y1 = cy,
            X2 = cx + 108,
            Y2 = cy,
            Stroke = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
            StrokeThickness = 1.0
        });

        var halo = new Ellipse
        {
            Width = 20,
            Height = 20,
            Fill = new SolidColorBrush(Color.FromArgb(46, accent.R, accent.G, accent.B))
        };
        Canvas.SetLeft(halo, cx - 10);
        Canvas.SetTop(halo, cy - 10);
        RadarCanvas.Children.Add(halo);

        var centerDot = new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = new SolidColorBrush(accent)
        };
        Canvas.SetLeft(centerDot, cx - 4);
        Canvas.SetTop(centerDot, cy - 4);
        RadarCanvas.Children.Add(centerDot);

        var peers = snapshot.Devices;
        if (peers.Count == 0) return;

        int count = Math.Min(peers.Count, 4);
        for (int i = 0; i < count; i++)
        {
            var peer = peers[i];
            double angleDeg = count == 1 ? 90.0 : 32.0 + (116.0 * i / (count - 1));
            double rad = angleDeg * Math.PI / 180.0;
            double dist = 68.0;
            double px = cx + Math.Cos(rad) * dist;
            double py = cy - Math.Sin(rad) * dist;

            var peerBtn = new Button
            {
                Content = peer.Name,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 10.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Padding = new Thickness(9, 4, 9, 4),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250)),
                Foreground = new SolidColorBrush(Color.FromArgb(255, 13, 15, 20)),
                BorderThickness = new Thickness(0)
            };

            var capturedPeer = peer;
            peerBtn.Click += async (_, _) => await SendQueuedFilesToPeerAsync(capturedPeer);

            Canvas.SetLeft(peerBtn, Math.Clamp(px - 36, 4, w - 84));
            Canvas.SetTop(peerBtn, Math.Clamp(py - 14, 4, h - 40));
            RadarCanvas.Children.Add(peerBtn);
        }
    }

    private async Task SendQueuedFilesToPeerAsync(NekoPeer peer)
    {
        if (_queuedDropFiles.Count == 0)
        {
            await PickFilesAsync();
        }
        if (_queuedDropFiles.Count == 0) return;

        DropRadarTitle.Text = $"Sending {_queuedDropFiles.Count} file(s) to {peer.Name}...";
        bool ok = await App.NekoDrop.SendFilesAsync(peer.Id, _queuedDropFiles);
        DropRadarTitle.Text = ok
            ? $"Sent to {peer.Name}"
            : $"Could not reach {peer.Name} via NekoDrop";
    }

    private void DropZone_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            _collapseDelayTimer.Stop();
            if (!_isExpanded || _activeTabIndex != 4)
            {
                OpenExpandedTab(4);
            }
        }
    }

    private async void DropZone_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;

        var items = await e.DataView.GetStorageItemsAsync();
        _queuedDropFiles = items.OfType<StorageFile>().Select(f => f.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (_queuedDropFiles.Count > 0)
        {
            DropSelectedFilesText.Text = $"{_queuedDropFiles.Count} file(s) queued";
            DropRadarTitle.Text = "Select a peer to send";
            await App.NekoDrop.RefreshSnapshotAsync();
        }
    }

    private async void DropPickFiles_Click(object sender, RoutedEventArgs e) => await PickFilesAsync();

    private async Task PickFilesAsync()
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Desktop };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, _hwnd);

            var files = await picker.PickMultipleFilesAsync();
            if (files is not null && files.Count > 0)
            {
                _queuedDropFiles = files.Select(f => f.Path).ToList();
                DropSelectedFilesText.Text = $"{_queuedDropFiles.Count} file(s) queued";
                DropRadarTitle.Text = "Select a peer to send";
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DropPickFiles error: {ex.Message}");
        }
    }

    private async void DropReceive_Click(object sender, RoutedEventArgs e)
    {
        bool ok = await App.NekoDrop.OpenReceiveAsync();
        DropRadarTitle.Text = ok
            ? "Ready for incoming AirDrop"
            : "0 devices nearby";
    }

    private async void DropRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (!App.NekoDrop.Current.Connected && App.NekoDrop.Current.Installed)
        {
            App.NekoDrop.TryLaunchCompanionHeadless();
            await Task.Delay(700);
        }
        await App.NekoDrop.RefreshSnapshotAsync();
    }
}
