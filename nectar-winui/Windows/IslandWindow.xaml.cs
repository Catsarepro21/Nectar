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
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

public sealed partial class IslandWindow : Window
{
    private const double TopDetachedOffsetDip = 10.0;
    private const double CollapsedIdleWidthDip = 236.0;
    private const double CollapsedMediaWidthDip = 276.0;
    private const double CollapsedHeightDip = 44.0;
    private const double ExpandedWidthDip = 472.0;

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
    private int _activeTabIndex; // Persists across hover/collapse; never resets to 0 unexpectedly
    private bool _isInitialized;
    private bool _suppressSliderEvents = true;
    private bool _isDndEnabled;
    private bool _focusRunning;
    private TimeSpan _focusRemaining = TimeSpan.FromMinutes(25);
    private List<string> _queuedDropFiles = [];

    public IslandWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        ConfigureDarkObsidianAcrylic();

        App.Accent.AccentChanged += OnAccentChanged;
        App.Media.MediaChanged += OnMediaChanged;
        App.Weather.WeatherChanged += OnWeatherChanged;
        App.Taskbar.HideTaskbarChanged += OnHideTaskbarChanged;
        App.Notifications.NotificationsChanged += OnNotificationsChanged;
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

        _collapseDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(950) };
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

        ApplyAccent(App.Accent.CurrentAccent);
        UpdateClock();
        ApplyWeather(App.Weather.Current);
        ApplyMedia(App.Media.Current);
        ApplyNotifications();
        ApplyNekoDrop(App.NekoDrop.Current);
        SyncControlCenterState();
        ApplyActiveTabVisuals();
        ResizeAndPositionIsland();
        _isInitialized = true;
        _suppressSliderEvents = false;

        Activated += (_, _) =>
        {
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
            App.Notifications.NotificationsChanged -= OnNotificationsChanged;
            App.NekoDrop.SnapshotChanged -= OnNekoDropChanged;
            _acrylicController?.Dispose();
            _acrylicController = null;
        };
    }

    public void OpenExpandedTab(int tabIndex)
    {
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
                _ = App.Notifications.RefreshAsync();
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

    private void ConfigureDarkObsidianAcrylic()
    {
        if (!DesktopAcrylicController.IsSupported())
        {
            PillSurface.Background = new SolidColorBrush(Color.FromArgb(236, 16, 18, 22));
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
            TintColor = Color.FromArgb(255, 16, 18, 22),
            TintOpacity = 0.75f,
            LuminosityOpacity = 0.85f,
            FallbackColor = Color.FromArgb(230, 16, 18, 22)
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
        PillSurface.CornerRadius = new CornerRadius(_isExpanded ? 24 : 22);
        PillSurface.Padding = _isExpanded ? new Thickness(16, 12, 16, 12) : new Thickness(14, 6, 14, 6);

        if (_isExpanded)
        {
            ApplyActiveTabVisuals();
            if (_activeTabIndex == 2)
            {
                SyncControlCenterState();
                _ = RefreshRadioTilesAsync();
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
        0 => 204.0, // Status
        1 => 210.0, // Media
        2 => 256.0, // Controls (2-col grid, zero scrollbars)
        3 => 242.0, // Notifications & Focus
        4 => 242.0, // Nectar Drop radar
        _ => 210.0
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
            double radiusDip = _isExpanded ? 24.0 : 22.0;

            int widthPx = Math.Max(160, (int)Math.Round(widthDip * scale));
            int heightPx = Math.Max(36, (int)Math.Round(heightDip * scale));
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
        var accent = App.Accent.CurrentAccent;
        var activeBg = new SolidColorBrush(Color.FromArgb(215, accent.R, accent.G, accent.B));
        var idleBg = new SolidColorBrush(Color.FromArgb(22, 255, 255, 255));
        var activeFg = new SolidColorBrush(Colors.White);
        var idleFg = new SolidColorBrush(Color.FromArgb(195, 255, 255, 255));

        for (int i = 0; i < tabs.Length; i++)
        {
            bool active = i == _activeTabIndex;
            tabs[i].Background = active ? activeBg : idleBg;
            tabs[i].Foreground = active ? activeFg : idleFg;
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
                _ = App.Notifications.RefreshAsync();
            }
            else if (_activeTabIndex == 4)
            {
                _ = App.NekoDrop.RefreshSnapshotAsync();
            }
        }
    }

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
        MediaPlayPauseButton.Background = brush;
        FocusStartPauseBtn.Background = brush;
        ApplyActiveTabVisuals();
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
            ? (snapshot.HasSession ? "Active Media Session" : "Start audio in any app to control playback")
            : snapshot.Artist;

        CompactMediaTitle.Text = title;
        MediaTitleText.Text = title;
        MediaArtistText.Text = artist;
        StatusMediaPillText.Text = snapshot.HasSession ? title : "No active playback";
        MediaPlayPauseIcon.Glyph = snapshot.IsPlaying ? "\uE769" : "\uE768";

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
        EqBar1.Height = _rng.Next(4, 15);
        EqBar2.Height = _rng.Next(5, 16);
        EqBar3.Height = _rng.Next(4, 15);
        EqBar4.Height = _rng.Next(5, 16);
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
            CtrlMuteSub.Text = muted ? "Muted" : "Active";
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
            CtrlWifiSub.Text = wifi.Available ? (wifi.IsOn ? "On" : "Off") : "Settings";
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
        CtrlDndSub.Text = _isDndEnabled ? "On" : "Off";
        FocusDndBadge.Text = _isDndEnabled ? "DND On" : "DND Off";
        var accent = App.Accent.CurrentAccent;
        CtrlDndBtn.Background = _isDndEnabled
            ? new SolidColorBrush(Color.FromArgb(140, accent.R, accent.G, accent.B))
            : new SolidColorBrush(Color.FromArgb(24, 255, 255, 255));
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

    // --- Focus Timer & Notifications ---
    private void FocusStartPause_Click(object sender, RoutedEventArgs e)
    {
        _focusRunning = !_focusRunning;
        if (_focusRunning)
        {
            if (_focusRemaining <= TimeSpan.Zero)
            {
                _focusRemaining = TimeSpan.FromMinutes(25);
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
        _focusRemaining = TimeSpan.FromMinutes(25);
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
        StatusFocusPillText.Text = _focusRunning ? $"Active • {formatted}" : $"Ready • {formatted}";
    }

    private void OnNotificationsChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(ApplyNotifications);
    }

    private void ApplyNotifications()
    {
        NotificationsListPanel.Children.Clear();
        if (App.Notifications.Items.Count == 0)
        {
            NotificationsListPanel.Children.Add(new TextBlock
            {
                Text = App.Notifications.StatusMessage,
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(165, 255, 255, 255)),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        foreach (var toast in App.Notifications.Items.Take(3))
        {
            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 6, 8, 6)
            };

            var stack = new StackPanel { Spacing = 1 };
            stack.Children.Add(new TextBlock
            {
                Text = toast.AppName,
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            stack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(toast.Title) ? toast.Body : toast.Title,
                FontSize = 11.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(240, 255, 255, 255)),
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            card.Child = stack;
            NotificationsListPanel.Children.Add(card);
        }
    }

    private async void RefreshNotifications_Click(object sender, RoutedEventArgs e)
    {
        await App.Notifications.RefreshAsync();
    }

    // --- Nectar Drop Radar ---
    private void OnNekoDropChanged(object? sender, NekoSnapshot snapshot)
    {
        DispatcherQueue.TryEnqueue(() => ApplyNekoDrop(snapshot));
    }

    private void ApplyNekoDrop(NekoSnapshot snapshot)
    {
        DropStatusSubtitle.Text = snapshot.StatusText;
        if (_queuedDropFiles.Count == 0)
        {
            DropSelectedFilesText.Text = snapshot.Connected
                ? $"NekoDrop live • {snapshot.Devices.Count} nearby"
                : "LAN / LocalSend fallback ready";
        }
        RenderDropRadar(snapshot);
    }

    private void RenderDropRadar(NekoSnapshot snapshot)
    {
        RadarCanvas.Children.Clear();
        double w = 430.0;
        double h = 120.0;
        double cx = w / 2.0;
        double cy = h - 18.0;
        var accent = App.Accent.CurrentAccent;

        // Concentric semicircular radar rings
        double[] radii = [42.0, 74.0, 106.0];
        foreach (double r in radii)
        {
            var ring = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Stroke = new SolidColorBrush(Color.FromArgb(42, accent.R, accent.G, accent.B)),
                StrokeThickness = 1.2
            };
            Canvas.SetLeft(ring, cx - r);
            Canvas.SetTop(ring, cy - r);
            RadarCanvas.Children.Add(ring);
        }

        // Center Nectar beacon
        var centerDot = new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = new SolidColorBrush(accent)
        };
        Canvas.SetLeft(centerDot, cx - 5);
        Canvas.SetTop(centerDot, cy - 5);
        RadarCanvas.Children.Add(centerDot);

        // Nearby peer nodes along upper semicircle
        var peers = snapshot.Devices;
        if (peers.Count == 0)
        {
            return;
        }

        for (int i = 0; i < Math.Min(peers.Count, 5); i++)
        {
            var peer = peers[i];
            double angleDeg = peers.Count == 1 ? 90.0 : 28.0 + (124.0 * i / (Math.Min(peers.Count, 5) - 1));
            double rad = angleDeg * Math.PI / 180.0;
            double dist = 76.0;
            double px = cx + Math.Cos(rad) * dist;
            double py = cy - Math.Sin(rad) * dist;

            var peerBtn = new Button
            {
                Content = peer.Name,
                FontSize = 10.5,
                Padding = new Thickness(9, 4, 9, 4),
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.FromArgb(190, accent.R, accent.G, accent.B)),
                Foreground = new SolidColorBrush(Colors.White),
                BorderThickness = new Thickness(0)
            };

            var capturedPeer = peer;
            peerBtn.Click += async (_, _) => await SendQueuedFilesToPeerAsync(capturedPeer);

            Canvas.SetLeft(peerBtn, Math.Clamp(px - 36, 6, w - 96));
            Canvas.SetTop(peerBtn, Math.Clamp(py - 14, 4, h - 42));
            RadarCanvas.Children.Add(peerBtn);
        }
    }

    private async Task SendQueuedFilesToPeerAsync(NekoPeer peer)
    {
        if (_queuedDropFiles.Count == 0)
        {
            await PickFilesAsync();
        }

        if (_queuedDropFiles.Count == 0)
        {
            return;
        }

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
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        var items = await e.DataView.GetStorageItemsAsync();
        _queuedDropFiles = items.OfType<StorageFile>().Select(f => f.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (_queuedDropFiles.Count > 0)
        {
            DropSelectedFilesText.Text = $"{_queuedDropFiles.Count} file(s) ready — click a peer";
            DropRadarTitle.Text = $"{_queuedDropFiles.Count} file(s) queued for Nectar Drop";
            await App.NekoDrop.RefreshSnapshotAsync();
        }
    }

    private async void DropPickFiles_Click(object sender, RoutedEventArgs e)
    {
        await PickFilesAsync();
    }

    private async Task PickFilesAsync()
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.Desktop
            };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, _hwnd);

            var files = await picker.PickMultipleFilesAsync();
            if (files is not null && files.Count > 0)
            {
                _queuedDropFiles = files.Select(f => f.Path).ToList();
                DropSelectedFilesText.Text = $"{_queuedDropFiles.Count} file(s) ready — click a peer";
                DropRadarTitle.Text = $"{_queuedDropFiles.Count} file(s) queued for Nectar Drop";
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
            ? "Ready to receive incoming AirDrop"
            : "NekoDrop companion offline — LAN / LocalSend fallback active";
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
