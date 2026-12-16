using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using Windows.Graphics;
using Windows.UI;
using WinRT;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

public sealed partial class IslandWindow : Window
{
    private enum IslandState
    {
        CompactIdle,
        CompactMedia,
        Expanded
    }

    private const int TopDetachDip = 10;
    private const int CompactIdleWidth = 156;
    private const int CompactIdleHeight = 36;
    private const int CompactMediaWidth = 132;
    private const int CompactMediaHeight = 36;

    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _eqTimer;
    private readonly DispatcherTimer _collapseTimer;
    private readonly DispatcherTimer _focusCountdownTimer;
    private readonly Random _rng = new();

    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;
    private IslandState _state = IslandState.CompactIdle;
    private bool _isPlayingMedia;
    private bool _focusEnabled;
    private bool _isMuted;
    private bool _suppressSliderEvents;
    private int _activeTabIndex;
    private int _focusRemainingSeconds = 25 * 60;
    private bool _focusTimerRunning;

    public IslandWindow()
    {
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        ConfigureWindowChrome();
        ConfigureAcrylicBackdrop();

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();

        _eqTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _eqTimer.Tick += (_, _) => AnimateEqualizer();

        _collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(360) };
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            TransitionTo(_isPlayingMedia ? IslandState.CompactMedia : IslandState.CompactIdle);
        };

        _focusCountdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _focusCountdownTimer.Tick += (_, _) => TickFocusTimer();

        App.Accent.AccentChanged += OnAccentChanged;
        App.Media.MediaChanged += OnMediaChanged;
        App.Weather.WeatherChanged += OnWeatherChanged;
        App.Taskbar.HideTaskbarChanged += OnTaskbarChanged;

        Activated += (_, _) => Win32InteropHelper.ApplyBorderlessOverlayStyles(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND);

        UpdateClock();
        ApplyWeather(App.Weather.Current);
        SyncSystemControls();
        SwitchTab(0, resizeIfExpanded: false);
        ApplyAccentStyling();
        TransitionTo(IslandState.CompactIdle, animateSpring: false);

        Closed += OnWindowClosed;
    }

    private void ConfigureWindowChrome()
    {
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }

        _appWindow.IsShownInSwitchers = false;
        Win32InteropHelper.ApplyBorderlessOverlayStyles(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND);
    }

    private void ConfigureAcrylicBackdrop()
    {
        if (!DesktopAcrylicController.IsSupported()) return;

        _backdropConfig = new SystemBackdropConfiguration
        {
            IsInputActive = true,
            Theme = SystemBackdropTheme.Dark
        };

        _acrylicController = new DesktopAcrylicController
        {
            Kind = DesktopAcrylicKind.Thin,
            TintColor = Color.FromArgb(255, 12, 13, 18),
            TintOpacity = 0.78f,
            LuminosityOpacity = 0.88f,
            FallbackColor = Color.FromArgb(240, 12, 13, 18)
        };

        _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
    }

    private (int WidthDip, int HeightDip) GetExpandedDimensionsForTab(int tabIndex) => tabIndex switch
    {
        1 => (440, 168),
        2 => (480, 206),
        3 => (420, 158),
        4 => (430, 142),
        _ => (460, 168),
    };

    private void TransitionTo(IslandState nextState, bool animateSpring = true)
    {
        _state = nextState;

        CompactIdleView.Visibility = nextState == IslandState.CompactIdle ? Visibility.Visible : Visibility.Collapsed;
        CompactMediaView.Visibility = nextState == IslandState.CompactMedia ? Visibility.Visible : Visibility.Collapsed;
        ExpandedView.Visibility = nextState == IslandState.Expanded ? Visibility.Visible : Visibility.Collapsed;

        int cornerRadiusDip = nextState == IslandState.Expanded ? 22 : 18;
        PillSurface.CornerRadius = new CornerRadius(cornerRadiusDip);

        (int widthDip, int heightDip) = nextState switch
        {
            IslandState.CompactMedia => (CompactMediaWidth, CompactMediaHeight),
            IslandState.Expanded => GetExpandedDimensionsForTab(_activeTabIndex),
            _ => (CompactIdleWidth, CompactIdleHeight),
        };

        PositionTopCenter(widthDip, heightDip, cornerRadiusDip);

        if (nextState == IslandState.Expanded && _activeTabIndex == 2)
        {
            SyncSystemControls();
        }

        if (animateSpring)
        {
            RunSpringScalePulse();
        }
    }

    private void PositionTopCenter(int widthDip, int heightDip, int cornerRadiusDip)
    {
        double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
        var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);

        int widthPx = Math.Max(1, (int)Math.Round(widthDip * scale));
        int heightPx = Math.Max(1, (int)Math.Round(heightDip * scale));
        int topPx = monitor.rcMonitor.Top + (int)Math.Round(TopDetachDip * scale);
        int screenWidth = monitor.rcMonitor.Right - monitor.rcMonitor.Left;
        int leftPx = monitor.rcMonitor.Left + (screenWidth - widthPx) / 2;

        _appWindow.MoveAndResize(new RectInt32(leftPx, topPx, widthPx, heightPx));
        _ = Win32InteropHelper.SetWindowPos(_hwnd, Win32InteropHelper.HWND_TOPMOST, leftPx, topPx, widthPx, heightPx,
            Win32InteropHelper.SWP_NOACTIVATE);

        int diameterPx = (int)Math.Round(cornerRadiusDip * 2 * scale);
        IntPtr rgn = Win32InteropHelper.CreateRoundRectRgn(0, 0, widthPx + 1, heightPx + 1, diameterPx, diameterPx);
        if (rgn != IntPtr.Zero)
        {
            _ = Win32InteropHelper.SetWindowRgn(_hwnd, rgn, true);
        }
    }

    private void SwitchTab(int tabIndex, bool resizeIfExpanded = true)
    {
        _activeTabIndex = Math.Clamp(tabIndex, 0, 4);

        StatusPanel.Visibility = _activeTabIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        MediaPanel.Visibility = _activeTabIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        ControlsPanel.Visibility = _activeTabIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        FocusPanel.Visibility = _activeTabIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        DropPanel.Visibility = _activeTabIndex == 4 ? Visibility.Visible : Visibility.Collapsed;

        if (_activeTabIndex == 2)
        {
            SyncSystemControls();
        }

        ApplyAccentStyling();

        if (resizeIfExpanded && _state == IslandState.Expanded)
        {
            (int w, int h) = GetExpandedDimensionsForTab(_activeTabIndex);
            PositionTopCenter(w, h, 22);
            RunSpringScalePulse();
        }
    }

    private void SyncSystemControls()
    {
        _suppressSliderEvents = true;
        try
        {
            int vol = App.SystemControl.GetVolumePercent();
            _isMuted = App.SystemControl.GetMuted();
            VolumeSlider.Value = vol;
            VolumePercentText.Text = _isMuted ? "Muted" : $"{vol}%";

            int brightness = App.SystemControl.GetBrightnessPercent();
            BrightnessSlider.IsEnabled = App.SystemControl.IsBrightnessSupported;
            BrightnessSlider.Value = brightness;
            BrightnessPercentText.Text = App.SystemControl.IsBrightnessSupported ? $"{brightness}%" : "N/A";
        }
        finally
        {
            _suppressSliderEvents = false;
        }
    }

    private void RunSpringScalePulse()
    {
        Visual visual = ElementCompositionPreview.GetElementVisual(PillSurface);
        Compositor compositor = visual.Compositor;

        visual.CenterPoint = new Vector3((float)PillSurface.ActualWidth / 2f, 0f, 0f);
        visual.Scale = new Vector3(0.97f, 0.95f, 1f);

        SpringVector3NaturalMotionAnimation spring = compositor.CreateSpringVector3Animation();
        spring.Target = "Scale";
        spring.FinalValue = Vector3.One;
        spring.DampingRatio = 0.70f;
        spring.Period = TimeSpan.FromMilliseconds(55);

        visual.StartAnimation("Scale", spring);
    }

    private void UpdateClock()
    {
        DateTime now = DateTime.Now;
        string timeText = now.ToString("h:mm");
        IdleClockText.Text = timeText;
        ExpandedClockText.Text = timeText;
        ExpandedDateText.Text = now.ToString("dddd, MMM d");
    }

    private void TickFocusTimer()
    {
        if (_focusRemainingSeconds > 0)
        {
            _focusRemainingSeconds--;
            UpdateFocusUi();
        }
        else
        {
            _focusCountdownTimer.Stop();
            _focusTimerRunning = false;
            UpdateFocusUi();
        }
    }

    private void UpdateFocusUi()
    {
        TimeSpan ts = TimeSpan.FromSeconds(_focusRemainingSeconds);
        FocusTimerText.Text = $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}";
        FocusStatusSubtext.Text = _focusEnabled
            ? (_focusTimerRunning ? "Focus active - timer running" : "Focus mode active")
            : "Focus mode inactive";
        FocusPillLabel.Text = _focusEnabled ? "Focused" : "Focus";
        FocusToggleLargeLabel.Text = _focusEnabled ? "Disable Focus" : "Enable Focus";
        FocusTimerStartLabel.Text = _focusTimerRunning ? "Pause" : "Start";
    }

    private void AnimateEqualizer()
    {
        if (!_isPlayingMedia) return;
        EqBar1.Height = _rng.Next(6, 17);
        EqBar2.Height = _rng.Next(8, 19);
        EqBar3.Height = _rng.Next(6, 18);
        EqBar4.Height = _rng.Next(5, 15);
    }

    private void ApplyWeather(WeatherSnapshot weather)
    {
        IdleWeatherGlyph.Glyph = weather.Glyph;
        IdleWeatherTemp.Text = weather.IsLoaded ? $"{weather.TempFahrenheit}\u00B0" : "--\u00B0";
        WeatherTileGlyph.Glyph = weather.Glyph;
        WeatherTileTemp.Text = weather.IsLoaded ? $"{weather.TempFahrenheit}\u00B0 {weather.Condition}" : $"--\u00B0 {weather.Condition}";
        WeatherTileLocation.Text = weather.Location;
    }

    private void ApplyAccentStyling()
    {
        var accentSolid = App.Accent.CreateSolidBrush();
        var accentTint = App.Accent.CreateGlassTintBrush(62);
        var accentBorder = App.Accent.CreateGlassBorderBrush(145);
        var neutralTint = new SolidColorBrush(Color.FromArgb(32, 255, 255, 255));
        var neutralBorder = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255));
        var transparent = new SolidColorBrush(Colors.Transparent);

        EqBar1.Background = accentSolid;
        EqBar3.Background = accentSolid;
        EqBar2.Background = new SolidColorBrush(Colors.White);
        EqBar4.Background = new SolidColorBrush(Colors.White);

        Button[] tabs = [TabStatus, TabMedia, TabControls, TabFocus, TabDrop];
        for (int i = 0; i < tabs.Length; i++)
        {
            bool active = i == _activeTabIndex;
            tabs[i].Background = active ? accentTint : transparent;
            tabs[i].BorderBrush = active ? accentBorder : transparent;
        }

        FocusPillButton.Background = _focusEnabled ? accentTint : neutralTint;
        FocusPillButton.BorderBrush = _focusEnabled ? accentBorder : neutralBorder;

        ControlsFocusTile.Background = _focusEnabled ? accentTint : neutralTint;
        ControlsFocusTile.BorderBrush = _focusEnabled ? accentBorder : neutralBorder;

        FocusToggleLargeButton.Background = _focusEnabled ? accentTint : neutralTint;
        FocusToggleLargeButton.BorderBrush = _focusEnabled ? accentBorder : neutralBorder;

        MediaPillButton.Background = _isPlayingMedia ? accentTint : neutralTint;
        MediaPillButton.BorderBrush = _isPlayingMedia ? accentBorder : neutralBorder;

        MediaTabPlayPauseButton.Background = _isPlayingMedia ? accentTint : neutralTint;
        MediaTabPlayPauseButton.BorderBrush = _isPlayingMedia ? accentBorder : neutralBorder;

        MuteTileButton.Background = _isMuted ? accentTint : neutralTint;
        MuteTileButton.BorderBrush = _isMuted ? accentBorder : neutralBorder;
        MuteTileIcon.Glyph = _isMuted ? "\uE74F" : "\uE767";
        MuteTileLabel.Text = _isMuted ? "Muted" : "Sound";

        bool hideTaskbar = App.Taskbar.HideTaskbar;
        TaskbarTileButton.Background = hideTaskbar ? accentTint : neutralTint;
        TaskbarTileButton.BorderBrush = hideTaskbar ? accentBorder : neutralBorder;
        TaskbarTileLabel.Text = hideTaskbar ? "Bar Hidden" : "Bar Shown";

        UpdateFocusUi();
    }

    private void OnAccentChanged(object? sender, Color e) => DispatcherQueue.TryEnqueue(ApplyAccentStyling);
    private void OnWeatherChanged(object? sender, WeatherSnapshot w) => DispatcherQueue.TryEnqueue(() => ApplyWeather(w));
    private void OnTaskbarChanged(object? sender, bool hidden) => DispatcherQueue.TryEnqueue(ApplyAccentStyling);

    private void OnMediaChanged(object? sender, MediaSnapshot snapshot)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            _isPlayingMedia = snapshot.HasSession && snapshot.IsPlaying;
            if (_isPlayingMedia)
            {
                if (!_eqTimer.IsEnabled) _eqTimer.Start();
            }
            else
            {
                _eqTimer.Stop();
            }

            string title = !string.IsNullOrWhiteSpace(snapshot.Title) ? snapshot.Title : "Nothing Playing";
            string artist = !string.IsNullOrWhiteSpace(snapshot.Artist) ? snapshot.Artist : "Start audio in any Windows app";

            ExpandedMediaLine.Text = snapshot.HasSession && !string.IsNullOrWhiteSpace(snapshot.Title)
                ? string.IsNullOrWhiteSpace(snapshot.Artist) ? snapshot.Title : $"{snapshot.Title} - {snapshot.Artist}"
                : "No media playing";

            MediaTabTitle.Text = title;
            MediaTabArtist.Text = artist;

            string glyph = _isPlayingMedia ? "\uE769" : "\uE768";
            string label = _isPlayingMedia ? "Pause" : "Play";
            MediaPlayIcon.Glyph = glyph;
            MediaPlayLabel.Text = label;
            MediaTabPlayIcon.Glyph = glyph;
            MediaTabPlayLabel.Text = label;

            if (snapshot.Thumbnail is not null)
            {
                try
                {
                    using var stream = await snapshot.Thumbnail.OpenReadAsync();
                    var bitmap = new BitmapImage();
                    await bitmap.SetSourceAsync(stream);
                    AlbumArtImage.Source = bitmap;
                    MediaTabArtImage.Source = bitmap;
                    MediaFallbackIcon.Visibility = Visibility.Collapsed;
                    MediaTabFallbackIcon.Visibility = Visibility.Collapsed;
                }
                catch
                {
                    AlbumArtImage.Source = null;
                    MediaTabArtImage.Source = null;
                    MediaFallbackIcon.Visibility = Visibility.Visible;
                    MediaTabFallbackIcon.Visibility = Visibility.Visible;
                }
            }
            else
            {
                AlbumArtImage.Source = null;
                MediaTabArtImage.Source = null;
                MediaFallbackIcon.Visibility = Visibility.Visible;
                MediaTabFallbackIcon.Visibility = Visibility.Visible;
            }

            ApplyAccentStyling();

            if (_state != IslandState.Expanded)
            {
                TransitionTo(_isPlayingMedia ? IslandState.CompactMedia : IslandState.CompactIdle);
            }
        });
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _collapseTimer.Stop();
        if (_state != IslandState.Expanded)
        {
            TransitionTo(IslandState.Expanded);
        }
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e) => _collapseTimer.Start();

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _collapseTimer.Stop();
        if (_state != IslandState.Expanded)
        {
            TransitionTo(IslandState.Expanded);
        }
    }

    private void OnTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && int.TryParse(tag, out int idx))
        {
            SwitchTab(idx);
        }
    }

    private void OnFocusPillClick(object sender, RoutedEventArgs e)
    {
        _focusEnabled = !_focusEnabled;
        ApplyAccentStyling();
    }

    private void OnFocusTimerToggleClick(object sender, RoutedEventArgs e)
    {
        _focusTimerRunning = !_focusTimerRunning;
        if (_focusTimerRunning)
        {
            _focusEnabled = true;
            _focusCountdownTimer.Start();
        }
        else
        {
            _focusCountdownTimer.Stop();
        }
        ApplyAccentStyling();
    }

    private void OnFocusTimerResetClick(object sender, RoutedEventArgs e)
    {
        _focusCountdownTimer.Stop();
        _focusTimerRunning = false;
        _focusRemainingSeconds = 25 * 60;
        UpdateFocusUi();
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => _ = App.Media.TogglePlayPauseAsync();
    private void OnPreviousClick(object sender, RoutedEventArgs e) => _ = App.Media.SkipPreviousAsync();
    private void OnNextClick(object sender, RoutedEventArgs e) => _ = App.Media.SkipNextAsync();

    private void OnVolumeSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressSliderEvents) return;
        int pct = (int)Math.Round(e.NewValue);
        App.SystemControl.SetVolumePercent(pct);
        if (_isMuted && pct > 0)
        {
            _isMuted = false;
            App.SystemControl.SetMuted(false);
            ApplyAccentStyling();
        }
        VolumePercentText.Text = $"{pct}%";
    }

    private void OnBrightnessSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressSliderEvents) return;
        int pct = (int)Math.Round(e.NewValue);
        if (App.SystemControl.SetBrightnessPercent(pct))
        {
            BrightnessPercentText.Text = $"{pct}%";
        }
        else
        {
            BrightnessPercentText.Text = "N/A";
            BrightnessSlider.IsEnabled = false;
        }
    }

    private void OnMuteTileClick(object sender, RoutedEventArgs e)
    {
        _isMuted = !_isMuted;
        App.SystemControl.SetMuted(_isMuted);
        VolumePercentText.Text = _isMuted ? "Muted" : $"{(int)Math.Round(VolumeSlider.Value)}%";
        ApplyAccentStyling();
    }

    private void OnTaskbarTileClick(object sender, RoutedEventArgs e) => App.Taskbar.HideTaskbar = !App.Taskbar.HideTaskbar;

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            app.OpenSettings();
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _clockTimer.Stop();
        _eqTimer.Stop();
        _collapseTimer.Stop();
        _focusCountdownTimer.Stop();
        App.Accent.AccentChanged -= OnAccentChanged;
        App.Media.MediaChanged -= OnMediaChanged;
        App.Weather.WeatherChanged -= OnWeatherChanged;
        App.Taskbar.HideTaskbarChanged -= OnTaskbarChanged;
        _acrylicController?.Dispose();
        _acrylicController = null;
        _backdropConfig = null;
    }
}
