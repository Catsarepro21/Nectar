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
    private const int ExpandedWidth = 460;
    private const int ExpandedHeight = 166;

    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _eqTimer;
    private readonly DispatcherTimer _collapseTimer;
    private readonly Random _rng = new();

    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;
    private IslandState _state = IslandState.CompactIdle;
    private bool _isPlayingMedia;
    private bool _focusEnabled;
    private int _activeTabIndex;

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

        _collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            TransitionTo(_isPlayingMedia ? IslandState.CompactMedia : IslandState.CompactIdle);
        };

        App.Accent.AccentChanged += OnAccentChanged;
        App.Media.MediaChanged += OnMediaChanged;

        UpdateClock();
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
        Win32InteropHelper.ApplyNonActivatingOverlayStyles(_hwnd);
        Win32InteropHelper.SetCornerPreference(_hwnd, Win32InteropHelper.DWMWCP_ROUND);
        Win32InteropHelper.ExtendFrameForAcrylic(_hwnd);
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

    private void TransitionTo(IslandState nextState, bool animateSpring = true)
    {
        _state = nextState;

        CompactIdleView.Visibility = nextState == IslandState.CompactIdle ? Visibility.Visible : Visibility.Collapsed;
        CompactMediaView.Visibility = nextState == IslandState.CompactMedia ? Visibility.Visible : Visibility.Collapsed;
        ExpandedView.Visibility = nextState == IslandState.Expanded ? Visibility.Visible : Visibility.Collapsed;

        PillSurface.CornerRadius = nextState == IslandState.Expanded ? new CornerRadius(24) : new CornerRadius(18);

        (int widthDip, int heightDip) = nextState switch
        {
            IslandState.CompactMedia => (CompactMediaWidth, CompactMediaHeight),
            IslandState.Expanded => (ExpandedWidth, ExpandedHeight),
            _ => (CompactIdleWidth, CompactIdleHeight),
        };

        PositionTopCenter(widthDip, heightDip);

        if (animateSpring)
        {
            RunSpringScalePulse();
        }
    }

    private void PositionTopCenter(int widthDip, int heightDip)
    {
        double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
        var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);

        int widthPx = (int)Math.Round(widthDip * scale);
        int heightPx = (int)Math.Round(heightDip * scale);
        int topPx = monitor.rcMonitor.Top + (int)Math.Round(TopDetachDip * scale);
        int screenWidth = monitor.rcMonitor.Right - monitor.rcMonitor.Left;
        int leftPx = monitor.rcMonitor.Left + (screenWidth - widthPx) / 2;

        _appWindow.MoveAndResize(new RectInt32(leftPx, topPx, widthPx, heightPx));
    }

    private void RunSpringScalePulse()
    {
        Visual visual = ElementCompositionPreview.GetElementVisual(PillSurface);
        Compositor compositor = visual.Compositor;

        visual.CenterPoint = new Vector3((float)PillSurface.ActualWidth / 2f, 0f, 0f);
        visual.Scale = new Vector3(0.96f, 0.94f, 1f);

        SpringVector3NaturalMotionAnimation spring = compositor.CreateSpringVector3Animation();
        spring.Target = "Scale";
        spring.FinalValue = Vector3.One;
        spring.DampingRatio = 0.68f;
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

    private void AnimateEqualizer()
    {
        if (!_isPlayingMedia) return;
        EqBar1.Height = _rng.Next(6, 17);
        EqBar2.Height = _rng.Next(8, 19);
        EqBar3.Height = _rng.Next(6, 18);
        EqBar4.Height = _rng.Next(5, 15);
    }

    private void ApplyAccentStyling()
    {
        var accentSolid = App.Accent.CreateSolidBrush();
        var accentTint = App.Accent.CreateGlassTintBrush(58);
        var accentBorder = App.Accent.CreateGlassBorderBrush(140);
        var neutralTint = new SolidColorBrush(Color.FromArgb(32, 255, 255, 255));
        var neutralBorder = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255));
        var transparent = new SolidColorBrush(Colors.Transparent);

        EqBar1.Background = accentSolid;
        EqBar3.Background = accentSolid;
        EqBar2.Background = new SolidColorBrush(Colors.White);
        EqBar4.Background = new SolidColorBrush(Colors.White);

        Button[] tabs = [TabHome, TabMedia, TabFocus, TabNotes, TabDrop];
        for (int i = 0; i < tabs.Length; i++)
        {
            bool active = i == _activeTabIndex;
            tabs[i].Background = active ? accentTint : transparent;
            tabs[i].BorderBrush = active ? accentBorder : transparent;
        }

        FocusPillButton.Background = _focusEnabled ? accentTint : neutralTint;
        FocusPillButton.BorderBrush = _focusEnabled ? accentBorder : neutralBorder;

        MediaPillButton.Background = _isPlayingMedia ? accentTint : neutralTint;
        MediaPillButton.BorderBrush = _isPlayingMedia ? accentBorder : neutralBorder;
    }

    private void OnAccentChanged(object? sender, Color e)
    {
        DispatcherQueue.TryEnqueue(ApplyAccentStyling);
    }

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

            ExpandedMediaLine.Text = snapshot.HasSession && !string.IsNullOrWhiteSpace(snapshot.Title)
                ? string.IsNullOrWhiteSpace(snapshot.Artist)
                    ? snapshot.Title
                    : $"{snapshot.Title} - {snapshot.Artist}"
                : "No media playing";

            MediaPlayIcon.Glyph = _isPlayingMedia ? "\uE769" : "\uE768";
            MediaPlayLabel.Text = _isPlayingMedia ? "Pause" : "Play";

            if (snapshot.Thumbnail is not null)
            {
                try
                {
                    using var stream = await snapshot.Thumbnail.OpenReadAsync();
                    var bitmap = new BitmapImage();
                    await bitmap.SetSourceAsync(stream);
                    AlbumArtImage.Source = bitmap;
                    MediaFallbackIcon.Visibility = Visibility.Collapsed;
                }
                catch
                {
                    AlbumArtImage.Source = null;
                    MediaFallbackIcon.Visibility = Visibility.Visible;
                }
            }
            else
            {
                AlbumArtImage.Source = null;
                MediaFallbackIcon.Visibility = Visibility.Visible;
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

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _collapseTimer.Start();
    }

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
            _activeTabIndex = idx;
            ApplyAccentStyling();
        }
    }

    private void OnFocusPillClick(object sender, RoutedEventArgs e)
    {
        _focusEnabled = !_focusEnabled;
        ApplyAccentStyling();
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        _ = App.Media.TogglePlayPauseAsync();
    }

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
        App.Accent.AccentChanged -= OnAccentChanged;
        App.Media.MediaChanged -= OnMediaChanged;
        _acrylicController?.Dispose();
        _acrylicController = null;
        _backdropConfig = null;
    }
}
