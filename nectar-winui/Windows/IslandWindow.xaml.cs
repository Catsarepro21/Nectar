using Nectar.WinUI.Services.Integrations;
using System.Diagnostics;
using System.Numerics;
using System.Text;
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
    private const double CollapsedIdleWidth = 214.0;   // matte obsidian idle notch with room for Izzy + clock + weather
    private const double CollapsedMediaWidth = 276.0;  // compact active media ticker
    private const double CollapsedHeight = 32.0;
    private const double ThinStripWidth = 112.0;
    private const double ThinStripHeight = 6.0;
    private const double ExpandedWidth = 580.0;
    private const double FixedHwndWidthDip = 612.0;   // +16 DIP per side for Apple-style spring overshoot
    private const double FixedHwndHeightDip = 404.0;  // +24 DIP vertical overshoot headroom
    private const double EarRadiusDip = 12.0;

    private static readonly SolidColorBrush DarkInkBrush = new(Color.FromArgb(255, 11, 14, 20));
    private static readonly SolidColorBrush LightInkBrush = new(Color.FromArgb(255, 230, 236, 245));
    private static readonly SolidColorBrush MatteIdleFillBrush = new(Color.FromArgb(238, 7, 9, 13));
    private static readonly SolidColorBrush MatteIdleStrokeBrush = new(Color.FromArgb(24, 255, 255, 255));

    private readonly IntPtr _hwnd;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _mediaTickTimer;
    private readonly DispatcherTimer _focusTimer;
    private readonly DispatcherTimer _hoverExpandTimer;
    private readonly DispatcherTimer _collapseDelayTimer;
    private readonly DispatcherTimer _edgePollTimer;
    private readonly ScreenEdgeIntent _sideEdges = new();
    private bool _isRetracted;
    private long _topEdgeEnterTick;
    private long _lastRetractCheckTick;
    private long _lastTabWheelTick;
    private double _hudTargetWidthDip = 192.0;
    private readonly DispatcherTimer _focusGoalSaveTimer;
    private readonly List<string> _queuedDropFiles = [];
    private readonly FileBadgeService _fileBadges = new();
    private readonly List<GlassChromeAttachment> _shelfChrome = [];
    private bool _shelfDragActive, _shelfRenderPending;
    private DateTimeOffset? _lastCaughtFileUtc;
    private bool _isOsDragOver;
    private bool _globalOsFileDragActive;
    private bool _globalDragAutoPeeking;
    private long _globalDragReleaseDeadlineMs;
    private long _lastGlobalDragNekoRefreshMs;
    private bool _isThinStripActive;
    private bool _agentDotVisible;
    private bool _caughtFileAutoPeeking;
    private readonly DispatcherTimer _caughtFilePeekTimer;
    private readonly DispatcherTimer _postDragCollapseTimer;
    private int? _activeBannerTargetTab;
    private Action? _activeBannerAction;
    private List<AudioOutputDevice> _audioDevices = [];

    private bool _phoneBadgeVisible, _phoneSweepActive;
    private int _phoneUiRevision;
    private bool _isInitialized;
    private volatile bool _closed;
    private bool _isExpanded;
    private bool _openedExternally;
    private long _externalOpenTick;
    private bool _prevLeftDown;
    private bool _prevPasteChordDown;
    private bool _hideOnSpringSettle;
    private int _fanCycleIndex;
    private int _signalRgbCycleIndex;
    private string? _activeBannerOtp;
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
    private int _activeTab;
    private int _prevActiveTab;
    private double _springZeta = SpringMath.ExpandZeta;
    private bool _isPointerInside;
    private string _lastClockMinute = string.Empty;
    private string _lastMediaSignature = string.Empty;
    private IRandomAccessStreamReference? _lastThumbRef;
    private TimeSpan _lastDuration = TimeSpan.Zero;
    private int _eqTick;
    private bool _dndEnabled;

    // Fixed-HWND footprint & zero-hitch critically damped spring state (0% idle CPU)
    private bool _fixedHwndApplied;
    private Win32InteropHelper.DisplayChangeWatcher? _displayWatcher;
    private CompositionRoundedRectangleGeometry? _notchClipGeometry;
    private CompositionGeometricClip? _notchGpuClip;
    private int _lastAppliedWidthPx;
    private int _lastAppliedHeightPx;
    private int _lastAppliedRadPx;
    private double _curWidthDip = CollapsedIdleWidth;
    private double _curHeightDip = CollapsedHeight;
    private double _targetWidthDip = CollapsedIdleWidth;
    private double _targetHeightDip = CollapsedHeight;
    private double _velWidthDip;
    private double _velHeightDip;
    private double _springOmega = 19.0;
    private bool _springActive;
    private long _lastSpringTick;
    private long _springDeadline;

    // Ephemeral HUD & Live Notification Banner state (strictly RAM-only)
    private readonly DispatcherTimer _hudDismissTimer;
    private readonly DispatcherTimer _bannerDismissTimer;
    private readonly HashSet<string> _seenAlertIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _showingHud;
    private bool _showingBanner;
    private ToastItem? _activeBannerToast;
    private BlueBubblesMessage? _activeBlueBubblesMessage;

    // Power action 1-click inline confirmation state
    private DateTimeOffset _restartConfirmUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _shutdownConfirmUntil = DateTimeOffset.MinValue;

    // RAM-cached live telemetry & controls (zero synchronous WMI/COM on UI thread)
    private int _cachedVolume = 50;
    private bool _cachedMuted;
    private int _cachedBrightness = 80;
    private bool _cachedBrightnessSupported = true;
    private int _cachedCpu;
    private int _cachedRam;
    private int _pendingBrightness = -1;
    private bool _scrubbingCtrlVol;
    private bool _scrubbingMediaVol;
    private bool _scrubbingBrightness;
    private bool _scrubbingTimeline;
    private double _timelinePct;
    private int _brightnessWorkerActive;
    private int _metricsRefreshInFlight;
    private int _controlsRefreshInFlight;
    private int _audioDevicesRefreshInFlight;

    private static readonly int[] VisualTabOrder = ShellIntuitionEngine.IslandVisualTabOrder;

    private enum FocusPhase { Work, ShortBreak, LongBreak }

    // Focus timer & debounced disk write state
    private int _focusPresetMinutes = 25;
    private TimeSpan _focusRemaining = TimeSpan.FromMinutes(25);
    private bool _focusRunning;
    private FocusPhase _focusPhase = FocusPhase.Work;
    private int _completedWorkSessionsToday;
    private DateOnly _focusSessionDate = DateOnly.FromDateTime(DateTime.Now);
    private string _lastSavedFocusGoal = string.Empty;

    public IslandWindow()
    {
        // UpdateClock reads this timer through Izzy during the first render.
        _focusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _focusTimer.Tick += OnFocusTick;

        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        try
        {
            ConfigureWindowChrome();
            ConfigureObsidianAcrylic();

            // Enable Translation on each tab panel for lightweight GPU transitions
            foreach (var p in new FrameworkElement[] { PanelStatus, PanelMedia, PanelControls, PanelClips, PanelFocus, PanelShelf, PanelDrop, PanelAlerts, PanelCalendar, PanelPhone })
            {
                ElementCompositionPreview.SetIsTranslationEnabled(p, true);
            }

            _glassChrome = GlassChromeHelper.Attach(
            null,
            RootGrid,
            NotchSheenOverlay,
            null,
            isLightTheme: DisplayMotionHelper.ResolveEffectiveTheme(App.Settings.CurrentPreset) == ElementTheme.Light,
            lightweightMode: App.GamingMode.IsActive || App.StreamingMode.IsActive);
        Closed += (_, _) => _glassChrome?.Dispose();
        ApplyGlassPreset(App.Settings.CurrentPreset);
            EnsureFixedHwndFootprint();

            ApplyAccent(App.Accent.CurrentAccent);
            ApplyWeather(App.Weather.Current);
            ApplyMedia(App.Media.Current);
            UpdateClock();
            ApplyCachedSystemMetrics();
            ApplyCachedControlCenterState();
            LoadFocusGoal();
            UpdateFocusPresetVisuals();
            UpdateFocusText();
            RefreshAlertsView();
            UpdateGamingModeVisual();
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
        App.Settings.PresetChanged += OnPresetChanged;
        App.Privacy.StateChanged += OnPrivacyStateChanged;
        ApplyPrivacyIndicator(App.Privacy.Current);
        App.Settings.NotchVisibilityModeChanged += OnNotchVisibilityModeChanged;
        App.Settings.ThinStripRestingModeChanged += OnThinStripModeChanged;
        App.AgentHook.AgentEventReceived += OnAgentHookEventReceived;
        App.Settings.DisplayPreferencesChanged += OnDisplayPreferencesChanged;
        App.Adaptive.StateChanged += OnAdaptiveStateChanged;
        App.Integrations.StateChanged += OnIntegrationsStateChanged;
        RefreshAdaptiveStatusUi();
        App.GamingMode.GamingModeChanged += OnGamingModeChanged;
        App.GamingMode.ForegroundWindowChanged += OnForegroundWindowChanged;
        App.HardwareHud.HudEventRaised += OnHardwareHudEvent;
        App.Notifications.NotificationsChanged += OnNotificationsChanged;
        App.Notifications.NewToastArrived += OnNewToastArrived;
        App.BlueBubbles.NewMessageArrived += OnBlueBubblesMessageArrived;
        App.BlueBubbles.MessagesChanged += OnBlueBubblesMessagesChanged;
        App.Notifications.SuppressNativeToastsChanged += OnSuppressToastsChanged;
        App.Calendar.CalendarChanged += OnCalendarChanged;
        App.NekoDrop.SnapshotChanged += OnNekoDropChanged;
        App.NekoDrop.DragFloatDetected += OnNekoDropDragFloatDetected;
        App.Settings.TabStyleChanged += OnTabStyleChanged;
        ApplyTabStylePreferences();
        Win32InteropHelper.SetExcludeFromCapture(_hwnd, App.Settings.ExcludeNotchFromCapture);
        App.Taskbar.HideTaskbarChanged += OnHideTaskbarChanged;
        App.Dock.VisibilityModeChanged += OnDockVisibilityChanged;
        App.ClipboardHistory.HistoryChanged += OnClipboardHistoryChanged;
        App.SignalRgb.PresetsChanged += OnControlsWave2DataChanged;
        App.Telemetry.FanProfilesChanged += OnControlsWave2DataChanged;
        App.KeepAwake.StateChanged += OnKeepAwakeStateChanged;
        App.IPhoneLink.TransitionChanged += OnPhoneTransitionChanged;
        ApplyKeepAwakeIndicator();

        // Low-overhead clock tick (only touches UI when minute changes; CPU/RAM only when expanded on Status tab)
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _clockTimer.Tick += (_, _) =>
        {
            UpdateClock();
            if (_phoneBadgeVisible && !App.IPhoneLink.IsTransitioning && !App.IPhoneLink.IsMirroringVisible) UpdatePhoneContinuity();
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
            if (MediaTickNeeded())
            {
                if (_isExpanded)
                {
                    App.Media.RefreshTimelineOnly();
                    UpdateTimeline(App.Media.Current);
                }
                else AnimateEqualizerBars();
            }
            else
            {
                _mediaTickTimer.Stop();
            }
        };

        // Calm 190ms hover-intent debounce (immediate hover-peek feedback, no accidental opens reaching for browser tabs)
        _hoverExpandTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ShellIntuitionEngine.IslandHoverIntentMs) };
        _hoverExpandTimer.Tick += (_, _) =>
        {
            _hoverExpandTimer.Stop();
            if (_isPointerInside && !_isExpanded && !App.GamingMode.IsActive && !IsCursorOnPhoneBadge()
                && !ShouldSuppressNotchHoverExpand())
            {
                _activeTab = ResolveContextualOpenTab();
                SetExpanded(true);
            }
        };

        _caughtFilePeekTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ShellIntuitionEngine.CaughtFileAutoPeekMs) };
        _caughtFilePeekTimer.Tick += (_, _) =>
        {
            _caughtFilePeekTimer.Stop();
            _caughtFileAutoPeeking = false;
            if (_isExpanded && _activeTab == ShellIntuitionEngine.TabShelf && !_isPointerInside && !_shelfDragActive && !_openedExternally && !IsInteractingWithExpandedNotch())
            {
                SetExpanded(false);
            }
        };

        _postDragCollapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ShellIntuitionEngine.PostDragCollapseMs) };
        _postDragCollapseTimer.Tick += (_, _) =>
        {
            _postDragCollapseTimer.Stop();
            if (_isExpanded && _activeTab == ShellIntuitionEngine.TabShelf && !_shelfDragActive && !_isPointerInside && !IsInteractingWithExpandedNotch())
            {
                _caughtFileAutoPeeking = false;
                _openedExternally = false;
                SetExpanded(false);
            }
        };

        // Smooth 280ms collapse delay after cursor leaves expanded notch
        _collapseDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _collapseDelayTimer.Tick += (_, _) =>
        {
            _collapseDelayTimer.Stop();
            _caughtFilePeekTimer?.Stop();
            _postDragCollapseTimer?.Stop();
            if (!IsInteractingWithExpandedNotch() && _isExpanded && !_openedExternally && !ShouldHoldExpandedForBackgroundTask())
            {
                SetExpanded(false);
            }
        };

        // Lightweight top-center edge hover & Smart Auto-Hide monitor (0 B/s disk I/O, <0.05% idle CPU)
        _edgePollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _edgePollTimer.Tick += (_, _) => EvaluateSmartAutoHideAndHover();
        _edgePollTimer.Start();

        _hudDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
        _hudDismissTimer.Tick += (_, _) =>
        {
            _hudDismissTimer.Stop();
            DismissEphemeralOverlays();
        };

        _bannerDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(4000) };
        _bannerDismissTimer.Tick += (_, _) =>
        {
            if (BannerReplyBox is not null && BannerReplyBox.FocusState != FocusState.Unfocused)
            {
                return;
            }
            _bannerDismissTimer.Stop();
            if (!_isPointerInside) DismissEphemeralOverlays();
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
            if (_backdropConfig is not null)
            {
                _backdropConfig.IsInputActive = true;
            }
            Win32InteropHelper.ApplyBorderlessOverlayStyles(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND, nonActivating: true);
        };

        Closed += (_, _) =>
        {
            _closed = true;
            DisposeShelfChrome();
            _clockTimer.Stop();
            _mediaTickTimer.Stop();
            _focusTimer.Stop();
            _hoverExpandTimer.Stop();
            _edgePollTimer.Stop();
            StopNotchSpring();
            _hudDismissTimer.Stop();
            _bannerDismissTimer.Stop();
            _collapseDelayTimer.Stop();
            _focusGoalSaveTimer.Stop();
            PersistFocusGoalIfChanged();
            App.Accent.AccentChanged -= OnAccentChanged;
            App.Weather.WeatherChanged -= OnWeatherChanged;
            App.Media.MediaChanged -= OnMediaChanged;
            App.Settings.PresetChanged -= OnPresetChanged;
            App.Privacy.StateChanged -= OnPrivacyStateChanged;
            App.Settings.NotchVisibilityModeChanged -= OnNotchVisibilityModeChanged;
            App.Settings.ThinStripRestingModeChanged -= OnThinStripModeChanged;
            App.AgentHook.AgentEventReceived -= OnAgentHookEventReceived;
            App.Settings.DisplayPreferencesChanged -= OnDisplayPreferencesChanged;
        App.Adaptive.StateChanged -= OnAdaptiveStateChanged;
        App.Integrations.StateChanged -= OnIntegrationsStateChanged;
            App.GamingMode.GamingModeChanged -= OnGamingModeChanged;
            App.GamingMode.ForegroundWindowChanged -= OnForegroundWindowChanged;
            App.HardwareHud.HudEventRaised -= OnHardwareHudEvent;
            App.Notifications.NotificationsChanged -= OnNotificationsChanged;
            App.Notifications.NewToastArrived -= OnNewToastArrived;
            App.BlueBubbles.NewMessageArrived -= OnBlueBubblesMessageArrived;
            App.BlueBubbles.MessagesChanged -= OnBlueBubblesMessagesChanged;
            App.Notifications.SuppressNativeToastsChanged -= OnSuppressToastsChanged;
            App.Calendar.CalendarChanged -= OnCalendarChanged;
            App.NekoDrop.SnapshotChanged -= OnNekoDropChanged;
            App.NekoDrop.DragFloatDetected -= OnNekoDropDragFloatDetected;
            App.Settings.TabStyleChanged -= OnTabStyleChanged;
            App.Taskbar.HideTaskbarChanged -= OnHideTaskbarChanged;
            App.Dock.VisibilityModeChanged -= OnDockVisibilityChanged;
            App.ClipboardHistory.HistoryChanged -= OnClipboardHistoryChanged;
            App.SignalRgb.PresetsChanged -= OnControlsWave2DataChanged;
            App.Telemetry.FanProfilesChanged -= OnControlsWave2DataChanged;
            App.KeepAwake.StateChanged -= OnKeepAwakeStateChanged;
            App.IPhoneLink.TransitionChanged -= OnPhoneTransitionChanged;
            MotionKit.SweepAcross(PhoneSpecularSweep, false);
            _displayWatcher?.Dispose();
            _displayWatcher = null;
            _acrylicController?.Dispose();
            _acrylicController = null;
        };

        _displayWatcher = new Win32InteropHelper.DisplayChangeWatcher(
            _hwnd,
            101,
            onDisplayOrDpiChanged: () =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_isInitialized) return;
                    _fixedHwndApplied = false;
                    EnsureFixedHwndFootprint();
                    ResizeAndPositionIsland(immediate: true);
                });
            },
            onSystemResume: () =>
            {
                App.WakeAnchor.NotifyDisplayOrWakeEvent();
                App.Taskbar.EnsureTrayGuardHealthy();
                App.BlueBubbles.TriggerCatchUpSync();
                App.Accent.RefreshFromWindows();
                _ = App.Weather.RefreshAsync();
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_isInitialized) return;
                    _fixedHwndApplied = false;
                    EnsureFixedHwndFootprint();
                    ResizeAndPositionIsland(immediate: true);
                });
            },
            onExplorerRestart: () => DispatcherQueue.TryEnqueue(() => App.Taskbar.EnsureTrayGuardHealthy(force: true)),
            onTopologyChanged: App.WakeAnchor.NotifyDisplayOrWakeEvent);
    }

    public void ToggleNotchFromHotkey()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (App.GamingMode.IsActive) return;
            if (_isExpanded)
            {
                _openedExternally = false;
                SetExpanded(false);
            }
            else
            {
                OpenExpandedTab(_activeTab, openedExternally: true);
            }
        });
    }

    private int _izzyPetClicks;

    public void SyncIzzyPetVisibility()
    {
        DispatcherQueue.TryEnqueue(UpdateIzzyPetVisual);
    }

    public void PetIzzyFromCommand()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _izzyPetClicks++;
            PlayIzzyPurrBounce();
            ShowTransientToast("Izzy", IzzyPetEngine.PickPurrMessage(_izzyPetClicks), "Notch Companion");
        });
    }

    private void IzzyPet_Click(object sender, RoutedEventArgs e)
    {
        _izzyPetClicks++;
        PlayIzzyPurrBounce();
        ShowTransientToast("Izzy", IzzyPetEngine.PickPurrMessage(_izzyPetClicks), "Notch Companion");
    }

    private void PlayIzzyPurrBounce()
    {
        try
        {
            if (IzzyPetButton is null) return;
            ElementCompositionPreview.SetIsTranslationEnabled(IzzyPetButton, true);
            var visual = ElementCompositionPreview.GetElementVisual(IzzyPetButton);
            var compositor = visual.Compositor;
            var easeOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));
            var easeIn = compositor.CreateCubicBezierEasingFunction(new Vector2(0.64f, 0f), new Vector2(0.78f, 0f));

            var hop = compositor.CreateVector3KeyFrameAnimation();
            hop.Duration = TimeSpan.FromMilliseconds(320);
            hop.InsertKeyFrame(0.00f, Vector3.Zero);
            hop.InsertKeyFrame(0.32f, new Vector3(0f, -5.5f, 0f), easeOut);
            hop.InsertKeyFrame(0.62f, Vector3.Zero, easeIn);
            hop.InsertKeyFrame(0.82f, new Vector3(0f, -2.0f, 0f), easeOut);
            hop.InsertKeyFrame(1.00f, Vector3.Zero, easeIn);
            visual.StartAnimation("Translation", hop);
        }
        catch { }
    }

    private void UpdateIzzyPetVisual()
    {
        if (IzzyPetButton is null) return;
        bool enabled = App.Settings.IzzyPetEnabled && !App.GamingMode.IsActualGamingActive;
        IzzyPetButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled) return;

        double dx = 0, dy = 0;
        if (Win32InteropHelper.GetCursorPos(out var pt))
        {
            var mon = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
            double notchCenterX = (mon.rcWork.Left + mon.rcWork.Right) * 0.5;
            dx = pt.X - notchCenterX;
            dy = pt.Y - (mon.rcWork.Top + 18);
        }

        var ctx = new IzzyInputContext(
            IsGamingActive: App.GamingMode.IsActualGamingActive,
            HasPendingAlertOrApproval: App.AgentHook.HasPendingApproval,
            IsAgentOrBuildRunning: App.AgentHook.IsTaskRunning,
            IsDraggingOrHoveringNotch: Math.Abs(dx) < 260 && dy < 140,
            IsFocusTimerActive: _focusTimer.IsEnabled,
            IdleSeconds: Win32InteropHelper.GetSystemIdleSeconds(),
            CursorDeltaX: dx,
            CursorDeltaY: dy,
            TickMs: Environment.TickCount64);

        var frame = IzzyPetEngine.BuildFrame(ctx);
        IzzyEyesOpen.Visibility = frame.EyesClosed ? Visibility.Collapsed : Visibility.Visible;
        IzzyEyesClosed.Visibility = frame.EyesClosed ? Visibility.Visible : Visibility.Collapsed;
        IzzyPupilTranslate.X = frame.EyeOffsetX;
        IzzyPupilTranslate.Y = frame.EyeOffsetY;
        IzzyTailRotate.Angle = frame.TailAngleDeg;
        IzzyEarTranslate.Y = frame.EarTwitchOffsetY;
        ToolTipService.SetToolTip(IzzyPetButton, frame.Tooltip);
    }

    private void OnDisplayPreferencesChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() => { if (_isExpanded && _activeTab == 6) RefreshAlertsView(); });
        DispatcherQueue.TryEnqueue(() =>
        {
            Win32InteropHelper.SetExcludeFromCapture(_hwnd, App.Settings.ExcludeNotchFromCapture);
            _lastClockMinute = string.Empty;
            UpdateClock();
            ApplyWeather(App.Weather.Current);
            if (_isExpanded && _activeTab == 3) RefreshClipsList();
            RefreshCalendarView();
        });
    }

    public void OpenExpandedTab(int tabIndex, bool openedExternally = false, bool toggleIfAlreadyOpen = true)
    {
        if (_shelfDragActive) return;
        int clamped = Math.Clamp(tabIndex, 0, 9);
        if (toggleIfAlreadyOpen && openedExternally && _isExpanded && _openedExternally && _activeTab == clamped)
        {
            _openedExternally = false;
            SetExpanded(false);
            return;
        }

        _activeTab = clamped;
        if (openedExternally)
        {
            _openedExternally = true;
            _externalOpenTick = Stopwatch.GetTimestamp();
            _prevLeftDown = (GetAsyncKeyState(0x01) & 0x8000) != 0;
            _collapseDelayTimer.Stop();
        }
        SetExpanded(true);
    }

    public void OpenCalendarAgenda(bool openedExternally = false) => OpenExpandedTab(7, openedExternally);
    public void OpenAlertsInbox(bool openedExternally = false)
    {
        App.BlueBubbles.ClearUnreadCount();
        OpenExpandedTab(6, openedExternally);
    }
    public void OpenPhoneTab(bool openedExternally = false) => OpenExpandedTab(8, openedExternally);

    public void CollapseForCapture()
    {
        _openedExternally = false;
        SetExpanded(false);
    }

    public void StageDropFileAndOpen(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        StageDropFilesAndOpen([filePath]);
    }

    public void StageDropFilesAndOpen(IReadOnlyList<string> filePaths)
    {
        if (filePaths is null || filePaths.Count == 0) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed) return;
            bool anyAdded = false;
            bool anyValid = false;
            foreach (string filePath in filePaths)
            {
                if (string.IsNullOrWhiteSpace(filePath) || !System.IO.File.Exists(filePath)) continue;
                anyValid = true;
                if (RecentFileCatcherEngine.IsScreenshotPath(filePath))
                {
                    App.RecentFileCatcher.TrackScreenshot(filePath);
                }
                if (!_queuedDropFiles.Contains(filePath, StringComparer.OrdinalIgnoreCase))
                {
                    _queuedDropFiles.Insert(0, filePath);
                    if (_queuedDropFiles.Count > 16) _queuedDropFiles.RemoveAt(_queuedDropFiles.Count - 1);
                    anyAdded = true;
                }
            }
            if (!anyValid) return;
            _lastCaughtFileUtc = DateTimeOffset.UtcNow;
            UpdateDropQueueEarBadge();
            if (_isExpanded && _activeTab == ShellIntuitionEngine.TabShelf)
            {
                if (anyAdded) RenderDropShelf();
                _openedExternally = true;
                _externalOpenTick = Stopwatch.GetTimestamp();
                _prevLeftDown = (GetAsyncKeyState(0x01) & 0x8000) != 0;
                _collapseDelayTimer.Stop();
            }
            else OpenExpandedTab(ShellIntuitionEngine.TabShelf, openedExternally: true, toggleIfAlreadyOpen: false);
        });
    }

    public void StageCaughtFile(CaughtFileEvent evt)
    {
        if (evt is null || string.IsNullOrWhiteSpace(evt.FullPath)) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || !System.IO.File.Exists(evt.FullPath)) return;
            if (!_queuedDropFiles.Contains(evt.FullPath, StringComparer.OrdinalIgnoreCase))
            {
                _queuedDropFiles.Insert(0, evt.FullPath);
                if (_queuedDropFiles.Count > 16) _queuedDropFiles.RemoveAt(_queuedDropFiles.Count - 1);
            }
            _lastCaughtFileUtc = evt.CaughtAtUtc;
            RenderDropShelf();
            UpdateDropQueueEarBadge();

            if (!App.GamingMode.IsActive)
            {
                _caughtFileAutoPeeking = true;
                _postDragCollapseTimer.Stop();
                if (!_isExpanded || _activeTab != ShellIntuitionEngine.TabShelf)
                {
                    OpenExpandedTab(ShellIntuitionEngine.TabShelf, openedExternally: false, toggleIfAlreadyOpen: false);
                }
                else
                {
                    _collapseDelayTimer.Stop();
                }
                SetDropStatusText(evt.Kind == CaughtFileKind.Screenshot
                    ? $"Screenshot ready: {evt.FileName} · Drag out"
                    : $"Download ready: {evt.FileName} · Drag out");
                _caughtFilePeekTimer.Stop();
                if (!_isPointerInside && !_shelfDragActive)
                {
                    _caughtFilePeekTimer.Start();
                }
            }
        });
    }

    private int ResolveContextualOpenTab()
    {
        bool isGlobalDrag = _isOsDragOver || _globalOsFileDragActive;
        bool hasFreshCaught = _queuedDropFiles.Count > 0 && ShellIntuitionEngine.IsFreshCaughtFile(_lastCaughtFileUtc, DateTimeOffset.UtcNow);
        bool isMediaPlaying = App.Media.Current.HasSession && App.Media.Current.IsPlaying;
        int unseenWin = App.Notifications.IsSupported
            ? App.Notifications.Items.Count(it => !_seenAlertIds.Contains(it.Id.ToString()))
            : 0;
        int unreadAlerts = App.BlueBubbles.UnreadCount + unseenWin;
        return ShellIntuitionEngine.ResolveContextualOpenTab(
            hasFreshCaughtFile: hasFreshCaught,
            isMediaPlaying: isMediaPlaying,
            isFocusRunning: _focusRunning,
            unreadAlertsCount: unreadAlerts,
            isGlobalOsFileDragActive: isGlobalDrag);
    }

    private bool ShouldSuppressNotchHoverExpand()
    {
        bool left = (GetAsyncKeyState(0x01) & 0x8000) != 0;
        bool right = (GetAsyncKeyState(0x02) & 0x8000) != 0;
        bool middle = (GetAsyncKeyState(0x04) & 0x8000) != 0;
        return ShellIntuitionEngine.ShouldSuppressHoverExpand(left, right, middle, _isOsDragOver);
    }

    private void UpdateDropQueueEarBadge()
    {
        if (DropQueueEarBadge is null || DropQueueEarText is null) return;
        int count = _queuedDropFiles.Count;
        bool visible = count > 0;
        bool wasVisible = DropQueueEarBadge.Visibility == Visibility.Visible;
        DropQueueEarText.Text = count > 9 ? "9+" : count.ToString();
        DropQueueEarBadge.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible != wasVisible && !_isExpanded && !_showingBanner && !_showingHud)
        {
            ResizeAndPositionIsland();
        }
    }

    private void DropQueueEarBadge_Click(object sender, RoutedEventArgs e)
    {
        _hoverExpandTimer.Stop();
        OpenExpandedTab(ShellIntuitionEngine.TabShelf, openedExternally: true, toggleIfAlreadyOpen: false);
    }

    private void DropQueueEarBadge_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_isExpanded || App.GamingMode.IsActive || ShouldSuppressNotchHoverExpand()) return;
        _hoverExpandTimer.Stop();
        OpenExpandedTab(ShellIntuitionEngine.TabShelf, openedExternally: false, toggleIfAlreadyOpen: false);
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

        _acrylicController = new DesktopAcrylicController();
        DisplayMotionHelper.ApplyLiquidGlassMaterial(
            _acrylicController,
            _backdropConfig,
            App.Settings.CurrentPreset,
            useDockSurface: false,
            lightweightMode: App.GamingMode.IsActive || App.StreamingMode.IsActive);

        _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
    }

    private void SetExpanded(bool expanded)
    {
        if (!expanded && _shelfDragActive) return;
        _isExpanded = expanded;
        UpdateMediaTimer();
        if (!expanded)
        {
            _openedExternally = false;
            _caughtFileAutoPeeking = false;
            _caughtFilePeekTimer?.Stop();
            _postDragCollapseTimer?.Stop();
        }
        if (expanded)
        {
            _isThinStripActive = false;
            if (CollapsedView is not null) CollapsedView.Opacity = 1.0;
            _hideOnSpringSettle = false;
            _showingHud = false;
            _showingBanner = false;
            _hudDismissTimer.Stop();
            _bannerDismissTimer.Stop();
            HardwareHudView.Visibility = Visibility.Collapsed;
            NotificationBannerView.Visibility = Visibility.Collapsed;
            EnsureNotchVisible();
        }

        CollapsedView.Visibility = expanded || _showingHud || _showingBanner ? Visibility.Collapsed : Visibility.Visible;
        ExpandedView.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (expanded)
        {
            DisplayMotionHelper.AnimateElementOpacity(ExpandedView, 1.0f, TimeSpan.FromMilliseconds(140));
        }

        PillSurface.Margin = expanded ? new Thickness(14, 0, 14, 0) : new Thickness(12, 0, 12, 0);
        PillSurface.Padding = expanded ? new Thickness(12, 10, 12, 12) : new Thickness(8, 1, 8, 1);

        ApplyNotchSurfaceVisual();
        ResizeAndPositionIsland(immediate: !_isInitialized);

        if (expanded)
        {
            ApplyActiveTabVisuals(animateTabSlide: true);
            RefreshActiveTabAsync();
        }
        else if (_isInitialized)
        {
            UpdateRetractedState();
        }
    }

    private double GetExpandedHeightForTab(int tab) => tab switch
    {
        0 => (AdaptiveSuggestionBar?.Visibility == Visibility.Visible ? 226.0 : 194.0), // Status
        1 => 226.0, // Media — keep full volume and output controls inside the visible clip
        2 => _cachedBrightnessSupported ? 248.0 : 210.0, // Controls (clean 3-row layout, auto-tightens if Brightness hidden)
        3 => App.ClipboardHistory.Entries.Count == 0 ? 196.0 : 274.0, // Clips
        4 => 188.0, // Focus
        5 => 196.0, // Drop (full-width AirDrop radar + peer avatars + Hold on Shelf)
        6 => 264.0, // Alerts Inbox
        7 => 268.0, // Calendar Agenda
        8 => App.Settings.PhoneTabStyle == PhoneTabStyle.CompactBar ? 136.0 : 186.0, // Phone
        9 => 212.0, // Shelf (Obsidian Liquid Glass card strip with filename + size)
        _ => 192.0
    };

    /// <summary>
    /// Allocates the Win32 HWND ONCE at its maximum footprint (580x300 DIPs flush at y=0)
    /// so DXGI never triggers synchronous ResizeBuffers stalls during spring morphing.
    /// </summary>
    private void EnsureFixedHwndFootprint()
    {
        try
        {
            var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            int monitorW = monitor.rcMonitor.Width;
            if (monitorW <= 0) return;

            int maxW = Math.Max(320, (int)Math.Round(FixedHwndWidthDip * scale));
            int maxH = Math.Max(180, (int)Math.Round(FixedHwndHeightDip * scale));
            int x = monitor.rcMonitor.Left + (monitorW - maxW) / 2;
            int y = monitor.rcMonitor.Top; // Flush to top bezel (y = 0)

            Win32InteropHelper.SetWindowPos(
                _hwnd,
                Win32InteropHelper.HWND_TOPMOST,
                x, y, maxW, maxH,
                Win32InteropHelper.SWP_NOACTIVATE | Win32InteropHelper.SWP_SHOWWINDOW | Win32InteropHelper.SWP_FRAMECHANGED);

            _fixedHwndApplied = true;
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"IslandWindow.EnsureFixedHwndFootprint error: {ex.Message}");
        }
    }

    private void ResizeAndPositionIsland(bool immediate = false)
    {
        if (!_fixedHwndApplied) EnsureFixedHwndFootprint();

        double targetW;
        double targetH;
        if (_isExpanded)
        {
            targetW = ExpandedWidth;
            targetH = GetExpandedHeightForTab(_activeTab);
        }
        else if (_showingBanner)
        {
            targetW = 436.0;
            targetH = _activeBlueBubblesMessage is not null ? 106.0 : 74.0;
        }
        else if (_showingHud)
        {
            targetW = _hudTargetWidthDip;
            targetH = 34.0;
        }
        else if (_isThinStripActive)
        {
            targetW = ThinStripWidth;
            targetH = ThinStripHeight;
        }
        else
        {
            targetW = (App.Media.Current.HasSession ? CollapsedMediaWidth : (_focusRunning ? CollapsedIdleWidth + 68.0 : CollapsedIdleWidth))
                + (_phoneBadgeVisible ? 106 : 0)
                + (_queuedDropFiles.Count > 0 ? 44 : 0)
                + (_agentDotVisible ? 24 : 0);
            targetH = CollapsedHeight;
        }

        bool isExpanding = targetW > _curWidthDip + 16.0 || targetH > _curHeightDip + 16.0;
        bool isCollapsing = targetW < _curWidthDip - 16.0 || targetH < _curHeightDip - 16.0;
        if (isExpanding)
        {
            _springOmega = SpringMath.ExpandOmega;
            _springZeta = SpringMath.ExpandZeta;
        }
        else if (isCollapsing)
        {
            _springOmega = SpringMath.CollapseOmega;
            _springZeta = SpringMath.CollapseZeta;
        }
        else
        {
            _springOmega = SpringMath.MorphOmega;
            _springZeta = SpringMath.MorphZeta;
        }

        double minW = _isThinStripActive ? 96.0 : 144.0;
        double minH = _isThinStripActive ? ThinStripHeight : 28.0;
        double width = Math.Clamp(targetW, minW, FixedHwndWidthDip);
        double height = Math.Clamp(targetH, minH, FixedHwndHeightDip);
        bool changed = Math.Abs(width - _targetWidthDip) > .01 || Math.Abs(height - _targetHeightDip) > .01;
        _targetWidthDip = width;
        _targetHeightDip = height;
        if (changed || !_springActive)
            _springDeadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * .48);

        if (!immediate && !_springActive &&
            Math.Abs(_curWidthDip - _targetWidthDip) < 0.01 &&
            Math.Abs(_curHeightDip - _targetHeightDip) < 0.01) return;

        if (immediate || App.GamingMode.IsActive || DisplayMotionHelper.IsReducedMotionEnabled())
        {
            StopNotchSpring();
            _curWidthDip = _targetWidthDip;
            _curHeightDip = _targetHeightDip;
            _velWidthDip = 0;
            _velHeightDip = 0;
            ApplyNotchGeometryFrame(_curWidthDip, _curHeightDip);
            return;
        }

        if (!_springActive)
        {
            _springActive = true;
            _lastSpringTick = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnNotchSpringRendering;
        }
    }

    private void StopNotchSpring()
    {
        if (_springActive)
        {
            CompositionTarget.Rendering -= OnNotchSpringRendering;
            _springActive = false;
        }
    }

    private void OnNotchSpringRendering(object? sender, object e)
    {
        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - _lastSpringTick) / (double)Stopwatch.Frequency, 0.001, 0.033);
        _lastSpringTick = now;

        // Apple Dynamic Island asymmetric spring: organic overshoot on expand, clean tuck on collapse
        double omega = _springOmega;
        double zeta = _springZeta;
        SpringMath.Step(ref _curWidthDip, ref _velWidthDip, _targetWidthDip, omega, zeta, dt);
        SpringMath.Step(ref _curHeightDip, ref _velHeightDip, _targetHeightDip, omega, zeta, dt);

        ApplyNotchGeometryFrame(_curWidthDip, _curHeightDip);

        if (now >= _springDeadline || (Math.Abs(_curWidthDip - _targetWidthDip) < 0.35 &&
            Math.Abs(_curHeightDip - _targetHeightDip) < 0.35 &&
            Math.Abs(_velWidthDip) < 0.5 &&
            Math.Abs(_velHeightDip) < 0.5))
        {
            _curWidthDip = _targetWidthDip;
            _curHeightDip = _targetHeightDip;
            _velWidthDip = 0;
            _velHeightDip = 0;
            ApplyNotchGeometryFrame(_curWidthDip, _curHeightDip);
            StopNotchSpring();
            if (_hideOnSpringSettle && !_isExpanded && !_showingHud && !_showingBanner)
            {
                _hideOnSpringSettle = false;
                Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
            }
        }
    }

    private void ApplyNotchGeometryFrame(double widthDip, double heightDip)
    {
        try
        {
            double w = Math.Clamp(widthDip, 96.0, FixedHwndWidthDip);
            double h = Math.Clamp(heightDip, ThinStripHeight, FixedHwndHeightDip);
            double bottomRadDip = h <= 12.0 ? Math.Max(3.0, h * 0.5) : SpringMath.InterpolateCornerRadius(h);
            double earDip = h <= 12.0 ? Math.Max(3.0, h * 0.5) : EarRadiusDip;

            NotchHost.Width = w;
            NotchHost.Height = h;
            NotchOutlinePath.Data = BuildFlushBezelNotchGeometry(w, h, bottomRadDip, earDip);
            UpdateNotchGpuClip(w, h, bottomRadDip);

            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            int maxWPx = Math.Max(320, (int)Math.Round(FixedHwndWidthDip * scale));
            int pillWPx = Math.Max(80, (int)Math.Round(w * scale));
            int pillHPx = Math.Max(4, (int)Math.Round(h * scale));
            int radPx = Math.Max(3, Math.Min(pillHPx / 2, (int)Math.Round(bottomRadDip * scale)));
            int earPx = Math.Max(3, (int)Math.Round(earDip * scale));

            if (pillWPx == _lastAppliedWidthPx && pillHPx == _lastAppliedHeightPx && radPx == _lastAppliedRadPx)
            {
                return;
            }

            _lastAppliedWidthPx = pillWPx;
            _lastAppliedHeightPx = pillHPx;
            _lastAppliedRadPx = radPx;

            int pillLeftPx = Math.Max(0, (maxWPx - pillWPx) / 2);
            IntPtr rgn = Win32InteropHelper.CreateNotchRegion(pillLeftPx, pillWPx, pillHPx, radPx, earPx);
            Win32InteropHelper.ApplyWindowRegion(_hwnd, rgn, redraw: true);
        }
        catch { }
    }

    private void UpdateNotchGpuClip(double widthDip, double heightDip, double bottomRadDip)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(NotchHost);
            if (_notchClipGeometry is null || _notchGpuClip is null)
            {
                var comp = visual.Compositor;
                _notchClipGeometry = comp.CreateRoundedRectangleGeometry();
                _notchGpuClip = comp.CreateGeometricClip(_notchClipGeometry);
                visual.Clip = _notchGpuClip;
            }
            float w = (float)Math.Max(1.0, widthDip);
            float h = (float)Math.Max(1.0, heightDip);
            float r = (float)Math.Clamp(bottomRadDip, 0.0, Math.Min(w, h) * 0.5);
            // Extend slightly above y=0 so top bezel ears remain unclipped while bottom corners clip on GPU
            _notchClipGeometry.Offset = new Vector2(0f, -r);
            _notchClipGeometry.Size = new Vector2(w, h + r);
            _notchClipGeometry.CornerRadius = new Vector2(r, r);
        }
        catch { }
    }

    private static PathGeometry BuildFlushBezelNotchGeometry(double w, double h, double bottomRad, double earRad)
    {
        double ear = Math.Clamp(earRad, 0, Math.Min(w / 4.0, h / 2.0));
        double br = Math.Clamp(bottomRad, 4.0, Math.Min((w - ear * 2.0) / 2.0, h - ear));
        double bodyL = ear;
        double bodyR = w - ear;

        var fig = new PathFigure
        {
            StartPoint = new global::Windows.Foundation.Point(0, 0),
            IsClosed = true,
            IsFilled = true
        };

        // Left concave top-bezel shoulder
        fig.Segments.Add(new QuadraticBezierSegment
        {
            Point1 = new global::Windows.Foundation.Point(bodyL, 0),
            Point2 = new global::Windows.Foundation.Point(bodyL, ear)
        });
        // Left vertical wall
        fig.Segments.Add(new LineSegment { Point = new global::Windows.Foundation.Point(bodyL, h - br) });
        // Bottom-left rounded corner
        fig.Segments.Add(new ArcSegment
        {
            Point = new global::Windows.Foundation.Point(bodyL + br, h),
            Size = new global::Windows.Foundation.Size(br, br),
            SweepDirection = SweepDirection.Counterclockwise
        });
        // Bottom horizontal rim
        fig.Segments.Add(new LineSegment { Point = new global::Windows.Foundation.Point(bodyR - br, h) });
        // Bottom-right rounded corner
        fig.Segments.Add(new ArcSegment
        {
            Point = new global::Windows.Foundation.Point(bodyR, h - br),
            Size = new global::Windows.Foundation.Size(br, br),
            SweepDirection = SweepDirection.Counterclockwise
        });
        // Right vertical wall
        fig.Segments.Add(new LineSegment { Point = new global::Windows.Foundation.Point(bodyR, ear) });
        // Right concave top-bezel shoulder
        fig.Segments.Add(new QuadraticBezierSegment
        {
            Point1 = new global::Windows.Foundation.Point(bodyR, 0),
            Point2 = new global::Windows.Foundation.Point(w, 0)
        });

        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        return geo;
    }

    private void ApplyActiveTabVisuals(bool animateTabSlide = true)
    {
        UpdateMediaTimer();
        Button[] btns = [TabBtnStatus, TabBtnMedia, TabBtnControls, TabBtnClips, TabBtnFocus, TabBtnShelf, TabBtnDrop, TabBtnPhone];
        TextBlock[] labels = [TabLabelStatus, TabLabelMedia, TabLabelControls, TabLabelClips, TabLabelFocus, TabLabelShelf, TabLabelDrop, TabLabelPhone];
        FontIcon[] icons = [TabIconStatus, TabIconMedia, TabIconControls, TabIconClips, TabIconFocus, TabIconShelf, TabIconDrop, TabIconPhone];
        int[] railTabIndices = [0, 1, 2, 3, 4, 9, 5, 8];
        Grid[] panels = [PanelStatus, PanelMedia, PanelControls, PanelClips, PanelFocus, PanelDrop, PanelAlerts, PanelCalendar, PanelPhone, PanelShelf];

        var activeBg = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));
        var activeBorder = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255));
        var activeFg = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250));
        var idleBg = new SolidColorBrush(Colors.Transparent);
        var idleFg = new SolidColorBrush(Color.FromArgb(255, 154, 163, 178));

        int activeRailSlot = -1;
        for (int i = 0; i < btns.Length; i++)
        {
            bool active = railTabIndices[i] == _activeTab;
            if (active) activeRailSlot = i;
            btns[i].Width = active ? 84 : 32;
            btns[i].Padding = active ? new Thickness(10, 0, 10, 0) : new Thickness(0);
            btns[i].Background = idleBg;
            btns[i].BorderBrush = idleBg;
            btns[i].BorderThickness = new Thickness(0);
            labels[i].Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            labels[i].Foreground = active ? activeFg : idleFg;
            icons[i].Foreground = active ? activeFg : idleFg;
        }

        if (TabSelectionPill is not null)
        {
            if (activeRailSlot >= 0)
            {
                TabSelectionPill.Visibility = Visibility.Visible;
                float targetX = activeRailSlot * 37f;
                MotionKit.AnimateSpringTranslation(TabSelectionPill, new Vector3(targetX, 0f, 0f), useSelectionGlide: true);
            }
            else
            {
                TabSelectionPill.Visibility = Visibility.Collapsed;
            }
        }

        // Right-rail icon pills for Alerts (6) and Calendar (7)
        TabBtnAlerts.Background = _activeTab == 6 ? activeBg : new SolidColorBrush(Color.FromArgb(13, 255, 255, 255));
        TabIconAlerts.Foreground = _activeTab == 6 ? activeFg : idleFg;
        TabBtnCalendar.Background = _activeTab == 7 ? activeBg : new SolidColorBrush(Color.FromArgb(13, 255, 255, 255));
        TabIconCalendar.Foreground = _activeTab == 7 ? activeFg : idleFg;

        for (int i = 0; i < panels.Length; i++)
        {
            bool active = i == _activeTab;
            panels[i].Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            if (active && animateTabSlide)
            {
                int dir = _activeTab == _prevActiveTab ? 0 : (_activeTab > _prevActiveTab ? 1 : -1);
                AnimateTabPanelEntrance(panels[i], dir);
            }
        }
        _prevActiveTab = _activeTab;
    }

    private static void AnimateTabPanelEntrance(FrameworkElement panel, int direction)
    {
        MotionKit.AnimateContentCrossfade(panel, null, direction);
    }

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_isExpanded) return;

        if (e.Key == VirtualKey.Escape)
        {
            if (e.OriginalSource is TextBox or PasswordBox) return;
            _openedExternally = false;
            SetExpanded(false);
            e.Handled = true;
            return;
        }

        bool ctrlDown = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!ctrlDown) return;

        if (e.Key == VirtualKey.Tab)
        {
            bool shiftDown = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);
            int curIdx = Array.IndexOf(VisualTabOrder, _activeTab);
            if (curIdx < 0) curIdx = 0;
            int nextIdx = (curIdx + (shiftDown ? VisualTabOrder.Length - 1 : 1)) % VisualTabOrder.Length;
            SwitchToTab(VisualTabOrder[nextIdx]);
            e.Handled = true;
            return;
        }

        if ((e.Key >= VirtualKey.Number1 && e.Key <= VirtualKey.Number9) || e.Key == VirtualKey.Number0)
        {
            int keyIdx = e.Key == VirtualKey.Number0 ? 9 : (int)e.Key - (int)VirtualKey.Number1;
            if (keyIdx >= 0 && keyIdx < VisualTabOrder.Length)
            {
                SwitchToTab(VisualTabOrder[keyIdx]);
                e.Handled = true;
            }
        }
    }

    private void SwitchToTab(int tabIndex)
    {
        if (tabIndex < 0 || tabIndex > 9 || tabIndex == _activeTab) return;
        _activeTab = tabIndex;
        ResizeAndPositionIsland();
        ApplyActiveTabVisuals(animateTabSlide: true);
        RefreshActiveTabAsync();
    }

    private void RefreshActiveTabAsync()
    {
        if (_activeTab == 0)
        {
            ApplyCachedSystemMetrics();
            RefreshSystemMetricsAsync();
            RefreshAdaptiveStatusUi();
            RefreshStatusUpNext();
            _ = RefreshBluetoothBatteryAsync();
        }
        else if (_activeTab == 1)
        {
            ApplyCachedControlCenterState();
            RefreshAudioOutputDevicesAsync();
            RefreshControlCenterAsync();
            RefreshMicAndPowerPlanUi();
        }
        else if (_activeTab == 2)
        {
            ApplyCachedControlCenterState();
            RefreshControlCenterAsync();
            RefreshMicAndPowerPlanUi();
            _ = RefreshRadioTilesAsync();
        }
        else if (_activeTab == 3)
        {
            RefreshClipsList();
        }
        else if (_activeTab == 4)
        {
            RenderFocusRing();
        }
        else if (_activeTab == 5)
        {
            ApplyNekoDrop(App.NekoDrop.Current);
            _ = App.NekoDrop.RefreshSnapshotAsync();
        }
        else if (_activeTab == ShellIntuitionEngine.TabShelf)
        {
            RenderDropShelf();
        }
        else if (_activeTab == 6)
        {
            RefreshAlertsView();
        }
        else if (_activeTab == 7)
        {
            RefreshCalendarView();
        }
        else if (_activeTab == 8)
        {
            _ = RefreshPhoneViewAsync();
        }
    }

#if CI_SMOKE || DEBUG
    internal bool SmokeDropContains(string path) => _queuedDropFiles.Count(f =>
        string.Equals(f, path, StringComparison.OrdinalIgnoreCase)) == 1 && SmokeTabVisible(ShellIntuitionEngine.TabShelf);
    internal void ClearSmokeDrop() => DropClearShelf_Click(DropClearBtn, new RoutedEventArgs());
    internal bool SmokeDropEmpty => _queuedDropFiles.Count == 0;
    internal bool SmokeMediaFits()
    {
        if (!SmokeTabVisible(1)) return false;
        var origin = MediaVolumeTrack.TransformToVisual(NotchHost).TransformPoint(new global::Windows.Foundation.Point(0, 0));
        var output = MediaOutputPillBtn.TransformToVisual(NotchHost).TransformPoint(new global::Windows.Foundation.Point(0, 0));
        return MediaVolumeTrack.ActualHeight >= 29 &&
            Math.Max(origin.Y + MediaVolumeTrack.ActualHeight, output.Y + MediaOutputPillBtn.ActualHeight) <= _curHeightDip - 4;
    }
    internal void InvokeSmokeTab(int index)
    {
        Button[] buttons = [TabBtnStatus, TabBtnMedia, TabBtnControls, TabBtnClips, TabBtnFocus,
                            TabBtnDrop, TabBtnAlerts, TabBtnCalendar, TabBtnPhone, TabBtnShelf];
        var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(buttons[index]);
        var pattern = peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke);
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)pattern).Invoke();
    }

    internal bool SmokeTabVisible(int index)
    {
        Grid[] panels = [PanelStatus, PanelMedia, PanelControls, PanelClips, PanelFocus,
                         PanelDrop, PanelAlerts, PanelCalendar, PanelPhone, PanelShelf];
        return _isExpanded && _activeTab == index && ExpandedView.Visibility == Visibility.Visible
            && panels[index].IsLoaded && panels[index].ActualWidth > 0 && panels[index].ActualHeight > 0
            && panels[index].Visibility == Visibility.Visible
            && panels.Count(panel => panel.Visibility == Visibility.Visible) == 1;
    }
#endif

    private void TabButton_Click(object sender, RoutedEventArgs e)
    {
        if (_shelfDragActive) return;
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int idx))
        {
            _collapseDelayTimer.Stop();
            int next = Math.Clamp(idx, 0, 9);
            if (next == _activeTab && _isExpanded) return;
            _activeTab = next;
            ResizeAndPositionIsland();
            ApplyActiveTabVisuals(animateTabSlide: true);
            RefreshActiveTabAsync();
        }
    }

    private void TabBtnDrop_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var flyout = new MenuFlyout();
        bool isRipple = App.Settings.DropTabStyle == DropTabStyle.MinimalistRipple;

        var peerItem = new ToggleMenuFlyoutItem
        {
            Text = "Peer Avatars",
            IsChecked = !isRipple
        };
        peerItem.Click += (_, _) => App.Settings.SetDropTabStyle(DropTabStyle.PeerAvatars);

        var rippleItem = new ToggleMenuFlyoutItem
        {
            Text = "Minimalist Ripple",
            IsChecked = isRipple
        };
        rippleItem.Click += (_, _) => App.Settings.SetDropTabStyle(DropTabStyle.MinimalistRipple);

        flyout.Items.Add(peerItem);
        flyout.Items.Add(rippleItem);
        flyout.ShowAt(TabBtnDrop);
        e.Handled = true;
    }

    private void TabBtnPhone_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var flyout = new MenuFlyout();
        bool isCompact = App.Settings.PhoneTabStyle == PhoneTabStyle.CompactBar;

        var lockItem = new ToggleMenuFlyoutItem
        {
            Text = "Lockscreen Preview",
            IsChecked = !isCompact
        };
        lockItem.Click += (_, _) => App.Settings.SetPhoneTabStyle(PhoneTabStyle.LockscreenPreview);

        var compactItem = new ToggleMenuFlyoutItem
        {
            Text = "Compact Action Bar",
            IsChecked = isCompact
        };
        compactItem.Click += (_, _) => App.Settings.SetPhoneTabStyle(PhoneTabStyle.CompactBar);

        flyout.Items.Add(lockItem);
        flyout.Items.Add(compactItem);
        flyout.ShowAt(TabBtnPhone);
        e.Handled = true;
    }

    private void CtrlSnipDrop_Click(object sender, RoutedEventArgs e)
    {
        (Application.Current as App)?.LaunchScreenCapture(ScreenCaptureMode.SnipToDrop);
    }

    private void CtrlOcr_Click(object sender, RoutedEventArgs e)
    {
        (Application.Current as App)?.LaunchScreenCapture(ScreenCaptureMode.Ocr);
    }

    private void CtrlEyedropper_Click(object sender, RoutedEventArgs e)
    {
        (Application.Current as App)?.LaunchScreenCapture(ScreenCaptureMode.Eyedropper);
    }

    private async Task RefreshBluetoothBatteryAsync()
    {
        if (StatusBluetoothPill is null || StatusBluetoothText is null) return;
        try
        {
            var devices = await Task.Run(() => App.BluetoothBattery.GetDevices());
            DispatcherQueue.TryEnqueue(() =>
            {
                if (devices.Count == 0)
                {
                    StatusBluetoothPill.Visibility = Visibility.Collapsed;
                    return;
                }

                static string ShortBtName(string name) =>
                    name.Length > 14 ? name[..13].TrimEnd() + "…" : name;

                StatusBluetoothText.Text = string.Join(" · ",
                    devices.Take(2).Select(d => $"{ShortBtName(d.Name)} {d.BatteryPercent}%"));
                string fullTip = string.Join(Environment.NewLine,
                    devices.Select(d => $"{d.Name}: {d.BatteryPercent}%"));
                ToolTipService.SetToolTip(StatusBluetoothPill, fullTip);
                StatusBluetoothPill.Visibility = Visibility.Visible;
            });
        }
        catch { }
    }

    private void StatusVolumeQuick_Click(object sender, RoutedEventArgs e)
    {
        (Application.Current as App)?.ToggleVolumeFlyout();
    }

    private void SpotlightRail_Click(object sender, RoutedEventArgs e)
    {
        _openedExternally = false;
        SetExpanded(false);
        (Application.Current as App)?.ToggleSpotlight();
    }

    private void OnPrivacyStateChanged(object? sender, PrivacyIndicatorState state)
    {
        DispatcherQueue.TryEnqueue(() => ApplyPrivacyIndicator(state));
    }

    private void ApplyPrivacyIndicator(PrivacyIndicatorState state)
    {
        if (PrivacyCollapsedDot is null) return;
        if (state.CamActive)
        {
            PrivacyCollapsedDot.Fill = new SolidColorBrush(Color.FromArgb(255, 48, 209, 88)); // macOS Camera Green
            PrivacyCollapsedDot.Visibility = Visibility.Visible;
            ToolTipService.SetToolTip(PrivacyCollapsedDot, $"Camera active: {state.CamApp ?? "App"}");
        }
        else if (state.MicActive)
        {
            PrivacyCollapsedDot.Fill = new SolidColorBrush(Color.FromArgb(255, 255, 159, 10)); // macOS Mic Orange
            PrivacyCollapsedDot.Visibility = Visibility.Visible;
            ToolTipService.SetToolTip(PrivacyCollapsedDot, $"Microphone active: {state.MicApp ?? "App"}");
        }
        else
        {
            PrivacyCollapsedDot.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshMicAndPowerPlanUi()
    {
        if (CtrlMicMuteBtn is not null && CtrlMicMuteIcon is not null && CtrlMicMuteText is not null)
        {
            bool micMuted = App.SystemControl.GetMicMuted();
            CtrlMicMuteIcon.Glyph = micMuted ? "\uF781" : "\uE720";
            CtrlMicMuteText.Text = micMuted ? "Muted" : "Mic";
            CtrlMicMuteBtn.Background = new SolidColorBrush(micMuted
                ? Color.FromArgb(52, 239, 68, 68)
                : Color.FromArgb(20, 255, 255, 255));
        }

        if (CtrlPowerPlanText is not null)
        {
            CtrlPowerPlanText.Text = App.SystemControl.GetActivePowerPlanName();
        }
    }

    private void CtrlMicMute_Click(object sender, RoutedEventArgs e)
    {
        App.SystemControl.ToggleMicMuted();
        RefreshMicAndPowerPlanUi();
    }

    private void CtrlPowerPlan_Click(object sender, RoutedEventArgs e)
    {
        string plan = App.SystemControl.CyclePowerPlan();
        if (CtrlPowerPlanText is not null) CtrlPowerPlanText.Text = plan;
    }

    public void ShowTransientToast(string appName, string title, string body, int? targetTab = null, Action? onClick = null)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || !_isInitialized || _isExpanded) return;
            if (_dndEnabled && string.IsNullOrEmpty(OtpCodeExtractor.TryExtract($"{title} {body}"))) return;

            _hudDismissTimer.Stop();
            HardwareHudView.Visibility = Visibility.Collapsed;

            _activeBannerToast = null;
            _activeBlueBubblesMessage = null;
            _activeBannerOtp = null;
            _activeBannerTargetTab = ShellIntuitionEngine.ResolveBannerTargetTab(appName, title, body, targetTab);
            _activeBannerAction = onClick;
            if (BannerOtpBtn is not null) BannerOtpBtn.Visibility = Visibility.Collapsed;
            if (BannerQuickReplyRow is not null) BannerQuickReplyRow.Visibility = Visibility.Collapsed;

            _showingBanner = true;
            BannerAppNameText.Text = appName;
            BannerTitleText.Text = title;
            BannerBodyText.Text = body;
            BannerBodyText.Visibility = string.IsNullOrWhiteSpace(body) ? Visibility.Collapsed : Visibility.Visible;

            CollapsedView.Visibility = Visibility.Collapsed;
            NotificationBannerView.Visibility = Visibility.Visible;
            ApplyNotchSurfaceVisual();
            ResizeAndPositionIsland();

            _bannerDismissTimer.Stop();
            _bannerDismissTimer.Interval = TimeSpan.FromMilliseconds(4000);
            if (!_isPointerInside) _bannerDismissTimer.Start();
        });
    }

    private void StatusSettingsQuick_Click(object sender, RoutedEventArgs e)
    {
        _openedExternally = false;
        SetExpanded(false);
        (Application.Current as App)?.OpenSettings();
    }

    private void StatusLockQuick_Click(object sender, RoutedEventArgs e)
    {
        _openedExternally = false;
        SetExpanded(false);
        App.SystemControl.LockWorkstation();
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
        if (IsCursorOnPhoneBadge()) return;
        if (!_isExpanded)
        {
            _activeTab = ResolveContextualOpenTab();
            SetExpanded(true);
        }
    }

    private void CollapseButton_Click(object sender, RoutedEventArgs e)
    {
        _hoverExpandTimer.Stop();
        SetExpanded(false);
    }

    private bool IsActiveBannerInteractive() =>
        _activeBlueBubblesMessage is not null
        || _activeBannerToast is not null
        || _activeBannerAction is not null
        || _activeBannerTargetTab.HasValue
        || (BannerOtpBtn?.Visibility == Visibility.Visible)
        || (BannerQuickReplyRow?.Visibility == Visibility.Visible);

    private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = true;
        _collapseDelayTimer.Stop();
        _caughtFilePeekTimer.Stop();
        _postDragCollapseTimer.Stop();
        _openedExternally = false;
        if (_showingBanner && IsActiveBannerInteractive())
        {
            _bannerDismissTimer.Stop();
        }
        if (!_isExpanded && !_showingBanner && !_showingHud && !App.GamingMode.IsActive)
        {
            SyncThinStripState();
            SetHoverPeekVisual(true);
            if (!ShouldSuppressNotchHoverExpand() && !_hoverExpandTimer.IsEnabled)
            {
                _hoverExpandTimer.Start();
            }
        }
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (BannerReplyBox is not null && BannerReplyBox.FocusState != FocusState.Unfocused) return;
        _isPointerInside = false;
        _hoverExpandTimer.Stop();
        SetHoverPeekVisual(false);
        if (_showingBanner)
        {
            if (!_bannerDismissTimer.IsEnabled) _bannerDismissTimer.Start();
        }
        else if (_isExpanded && !_openedExternally && !IsInteractingWithExpandedNotch())
        {
            if (_caughtFileAutoPeeking && !_shelfDragActive && !_globalOsFileDragActive)
            {
                _caughtFilePeekTimer.Stop();
                _caughtFilePeekTimer.Start();
            }
            else if (!ShouldHoldExpandedForBackgroundTask())
            {
                _collapseDelayTimer.Start();
            }
        }
    }

    private void SetHoverPeekVisual(bool active)
    {
        if (_hoverPeekActive == active) return;
        _hoverPeekActive = active;
        if (NotchHost is null) return;
        if (active && !_isExpanded && !App.GamingMode.IsActive)
        {
            var center = new Vector3((float)Math.Max(1.0, NotchHost.ActualWidth * 0.5), 0f, 0f);
            MotionKit.AnimateSpringScale(NotchHost, new Vector3(1.035f, 1.02f, 1f), center, useIslandExpand: true);
            if (NotchOutlinePath is not null)
            {
                bool isLight = DisplayMotionHelper.ResolveEffectiveTheme(App.Settings.CurrentPreset) == ElementTheme.Light;
                NotchOutlinePath.Stroke = GlassChromeHelper.CreateSpecularRimBrush(isLight);
                NotchOutlinePath.StrokeThickness = 1.0;
            }
        }
        else
        {
            var center = new Vector3((float)Math.Max(1.0, NotchHost.ActualWidth * 0.5), 0f, 0f);
            MotionKit.AnimateSpringScale(NotchHost, Vector3.One, center);
            ApplyNotchSurfaceVisual();
        }
    }

    private void ExpandedView_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!_isInitialized || !_isExpanded || e.Handled) return;

        // Never hijack wheel events inside scrollable lists, combo boxes, or text inputs
        if (e.OriginalSource is DependencyObject src && IsInsideScrollableOrInputControl(src))
        {
            return;
        }

        long nowTick = Stopwatch.GetTimestamp();
        if ((nowTick - _lastTabWheelTick) * 1000.0 / Stopwatch.Frequency < 140.0)
        {
            e.Handled = true;
            return;
        }

        int delta = e.GetCurrentPoint(ExpandedView).Properties.MouseWheelDelta;
        if (delta == 0) return;

        _lastTabWheelTick = nowTick;
        int nextTab = ShellIntuitionEngine.StepVisualTab(_activeTab, delta);

        _activeTab = nextTab;
        ApplyActiveTabVisuals();
        ResizeAndPositionIsland();
        RefreshActiveTabAsync();
        e.Handled = true;
    }

    private bool IsInsideScrollableOrInputControl(DependencyObject source)
    {
        DependencyObject? cur = source;
        while (cur is not null && cur != ExpandedView)
        {
            if (cur is ScrollViewer or ComboBox or TextBox)
            {
                return true;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    // Hold expanded during reply submission, 5.5s caught-file screenshot auto-peek, or active global OS file drag.
    private bool ShouldHoldExpandedForBackgroundTask() =>
        ShellIntuitionEngine.ShouldHoldIslandExpanded(
            _bannerReplyInFlight,
            _showingBanner,
            _caughtFileAutoPeeking,
            _globalOsFileDragActive || _isOsDragOver);

    private bool IsCursorInVisibleNotch(Win32InteropHelper.POINT pt)
    {
        var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
        double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
        int width = (int)Math.Round(_curWidthDip * scale);
        int height = (int)Math.Round(_curHeightDip * scale);
        int left = monitor.rcMonitor.Left + (monitor.rcMonitor.Width - width) / 2;
        return pt.X >= left - 4 && pt.X <= left + width + 4 &&
            pt.Y >= monitor.rcMonitor.Top && pt.Y <= monitor.rcMonitor.Top + height + 6;
    }

    private bool IsInteractingWithExpandedNotch()
    {
        if (_shelfDragActive || _scrubbingCtrlVol || _scrubbingMediaVol || _scrubbingBrightness || _scrubbingTimeline)
        {
            return true;
        }
        try
        {
            if (RootGrid?.XamlRoot is not null &&
                VisualTreeHelper.GetOpenPopupsForXamlRoot(RootGrid.XamlRoot).Count > 0)
            {
                return true;
            }
        }
        catch { }
        if (Win32InteropHelper.GetForegroundWindow() == _hwnd &&
            ((_activeTab == 4 && FocusGoalBox is not null && FocusGoalBox.FocusState != FocusState.Unfocused) ||
             (_activeTab == 3 && ClipsSearchBox is not null && ClipsSearchBox.FocusState != FocusState.Unfocused) ||
             (_showingBanner && BannerReplyBox is not null && BannerReplyBox.FocusState != FocusState.Unfocused)))
            return true;
        if (Win32InteropHelper.GetCursorPos(out var pt))
            return IsCursorInVisibleNotch(pt);
        return _isPointerInside;
    }

    private void OnNotchVisibilityModeChanged(object? sender, NotchVisibilityMode mode)
    {
        DispatcherQueue.TryEnqueue(UpdateRetractedState);
    }

    private void OnThinStripModeChanged(object? sender, bool enabled)
    {
        DispatcherQueue.TryEnqueue(UpdateRetractedState);
    }

    private void OnAgentHookEventReceived(object? sender, AgentHookEvent ev)
    {
        DispatcherQueue.TryEnqueue(() => UpdateAgentSessionEarDot(ev));
    }

    private void UpdateAgentSessionEarDot(AgentHookEvent? ev)
    {
        if (_closed || AgentSessionEarBadge is null || AgentSessionDot is null) return;
        var state = App.AgentHook.VisualState;
        bool visible = state != AgentSessionVisualState.Hidden;
        bool wasVisible = _agentDotVisible;
        _agentDotVisible = visible;
        AgentSessionEarBadge.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        Color dotColor = state switch
        {
            AgentSessionVisualState.Working => Color.FromArgb(255, 59, 130, 246),         // Blue = working
            AgentSessionVisualState.WaitingApproval => Color.FromArgb(255, 245, 158, 11), // Amber = waiting on approval/input
            AgentSessionVisualState.Done => Color.FromArgb(255, 34, 197, 94),             // Green = done
            _ => Color.FromArgb(255, 148, 163, 184)
        };
        AgentSessionDot.Fill = new SolidColorBrush(dotColor);

        string tip = ev is not null
            ? $"{ev.Agent} · {ev.Status}{(string.IsNullOrWhiteSpace(ev.Detail) ? "" : " — " + ev.Detail)}"
            : $"{App.AgentHook.LastAgentName} · {App.AgentHook.LastAgentStatus}";
        ToolTipService.SetToolTip(AgentSessionEarBadge, tip);

        try
        {
            var dotVisual = ElementCompositionPreview.GetElementVisual(AgentSessionDot);
            dotVisual.StopAnimation(nameof(dotVisual.Opacity));
            if (state == AgentSessionVisualState.Working &&
                !DisplayMotionHelper.IsReducedMotionEnabled() &&
                !App.GamingMode.IsActive)
            {
                var pulse = dotVisual.Compositor.CreateScalarKeyFrameAnimation();
                pulse.InsertKeyFrame(0.0f, 1.0f);
                pulse.InsertKeyFrame(0.5f, 0.35f);
                pulse.InsertKeyFrame(1.0f, 1.0f);
                pulse.Duration = TimeSpan.FromMilliseconds(1200);
                pulse.IterationBehavior = AnimationIterationBehavior.Forever;
                dotVisual.StartAnimation(nameof(dotVisual.Opacity), pulse);
            }
            else
            {
                dotVisual.Opacity = 1.0f;
            }
        }
        catch { }

        if (visible != wasVisible && !_isExpanded && !_showingBanner && !_showingHud)
        {
            ResizeAndPositionIsland();
        }
    }

    private bool IsFullscreenVideoForeground()
    {
        try
        {
            IntPtr fg = Win32InteropHelper.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == _hwnd) return false;
            if (!Win32InteropHelper.IsWindowVisible(fg) || Win32InteropHelper.IsIconic(fg)) return false;
            string proc = Win32InteropHelper.GetWindowProcessName(fg);
            if (!ShellIntuitionEngine.IsFullscreenVideoProcess(proc)) return false;
            if (!Win32InteropHelper.GetWindowRect(fg, out var rect)) return false;
            var mon = Win32InteropHelper.GetPrimaryMonitorInfo(fg);
            return rect.Left <= mon.rcMonitor.Left + 2
                && rect.Top <= mon.rcMonitor.Top + 2
                && rect.Right >= mon.rcMonitor.Right - 2
                && rect.Bottom >= mon.rcMonitor.Bottom - 2;
        }
        catch
        {
            return false;
        }
    }

    private void SyncThinStripState()
    {
        bool nextThin = !App.GamingMode.IsActive && ShellIntuitionEngine.ShouldUseThinStripRestingMode(
            thinStripOptIn: App.Settings.ThinStripRestingMode,
            isExpanded: _isExpanded,
            showingBanner: _showingBanner,
            showingHud: _showingHud,
            isPointerInside: _isPointerInside,
            isFullscreenVideoForeground: IsFullscreenVideoForeground());

        if (nextThin == _isThinStripActive) return;
        _isThinStripActive = nextThin;
        if (CollapsedView is not null)
        {
            CollapsedView.Opacity = nextThin ? 0.0 : 1.0;
        }
        if (!_isExpanded && !_showingBanner && !_showingHud && !_isRetracted)
        {
            ResizeAndPositionIsland();
        }
    }

    private void OnForegroundWindowChanged(object? sender, IntPtr hwnd)
    {
        DispatcherQueue.TryEnqueue(UpdateRetractedState);
    }

    private bool ShouldRetractNotch()
    {
        if (_isExpanded || _showingHud || _showingBanner || _isPointerInside) return false;
        if (App.GamingMode.IsActive) return true;
        if (App.Settings.ThinStripRestingMode || IsFullscreenVideoForeground()) return false;
        if (_phoneBadgeVisible || App.Settings.NotchVisibilityMode == NotchVisibilityMode.AlwaysVisible) return false;

        IntPtr fg = Win32InteropHelper.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == _hwnd) return false;
        if (!Win32InteropHelper.IsWindowVisible(fg) || Win32InteropHelper.IsIconic(fg)) return false;

        var cls = new StringBuilder(64);
        Win32InteropHelper.GetClassNameW(fg, cls, cls.Capacity);
        string className = cls.ToString();
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
        {
            return false;
        }

        string proc = Win32InteropHelper.GetWindowProcessName(fg);
        if (proc is "searchhost.exe" or "startmenuexperiencehost.exe" or "shellexperiencehost.exe" or "nectar.exe")
        {
            return false;
        }

        if (Win32InteropHelper.IsZoomed(fg)) return true;

        if (Win32InteropHelper.GetWindowRect(fg, out var rect))
        {
            var mon = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
            int centerX = mon.rcMonitor.Left + mon.rcMonitor.Width / 2;
            bool hitsTopBezel = rect.Top <= mon.rcWork.Top + 32
                                && rect.Bottom > mon.rcWork.Top
                                && rect.Right >= centerX - 110
                                && rect.Left <= centerX + 110;
            if (hitsTopBezel) return true;
        }

        return false;
    }

    private void EnsureNotchVisible()
    {
        _hideOnSpringSettle = false;
        if (_isRetracted)
        {
            _isRetracted = false;
            UpdateMediaTimer();
            if (!_springActive)
            {
                _curWidthDip = App.Media.Current.HasSession ? CollapsedMediaWidth : CollapsedIdleWidth;
                _curHeightDip = CollapsedHeight;
                _velWidthDip = 0;
                _velHeightDip = 0;
                ApplyNotchGeometryFrame(_curWidthDip, _curHeightDip);
            }
        }
        Win32InteropHelper.SetWindowPos(
            _hwnd,
            Win32InteropHelper.HWND_TOPMOST,
            0, 0, 0, 0,
            Win32InteropHelper.SWP_NOMOVE | Win32InteropHelper.SWP_NOSIZE | Win32InteropHelper.SWP_NOACTIVATE | Win32InteropHelper.SWP_SHOWWINDOW);
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOWNOACTIVATE);
    }

    private void UpdateRetractedState()
    {
        if (!_isInitialized) return;
        SyncThinStripState();
        bool retract = ShouldRetractNotch();
        if (retract == _isRetracted) return;

        _isRetracted = retract;
        UpdateMediaTimer();
        if (retract)
        {
            _hoverExpandTimer.Stop();
            _hideOnSpringSettle = true;
            ResizeAndPositionIsland();
            if (!_springActive)
            {
                _hideOnSpringSettle = false;
                Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
            }
        }
        else
        {
            _hideOnSpringSettle = false;
            if (!_springActive)
            {
                _curWidthDip = CollapsedIdleWidth;
                _curHeightDip = CollapsedHeight;
                _velWidthDip = 0;
                _velHeightDip = 0;
                ApplyNotchGeometryFrame(_curWidthDip, _curHeightDip);
            }
            Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOWNOACTIVATE);
            ResizeAndPositionIsland();
        }
    }

    private void EvaluateSmartAutoHideAndHover()
    {
        if (!_isInitialized) return;

        long nowTick = Stopwatch.GetTimestamp();

        // Periodically re-check Gaming Mode + Smart Auto-Hide (~300ms) in case a window resized to borderless or moved to top edge
        if (!_isExpanded && !_showingHud && !_showingBanner &&
            (nowTick - _lastRetractCheckTick) * 1000.0 / Stopwatch.Frequency >= 300.0)
        {
            _lastRetractCheckTick = nowTick;
            App.GamingMode.ReevaluateForeground();
            UpdateRetractedState();
        }

        if (App.GamingMode.IsActive)
        {
            _topEdgeEnterTick = 0;
            return;
        }

        if (!Win32InteropHelper.GetCursorPos(out var pt)) return;
        bool pointerInNotch = IsCursorInVisibleNotch(pt);
        if (!pointerInNotch) _isPointerInside = false;
        bool lmbDown = (GetAsyncKeyState(0x01) & 0x8000) != 0;
        if (!lmbDown)
            _scrubbingCtrlVol = _scrubbingMediaVol = _scrubbingBrightness = _scrubbingTimeline = false;

        // Global OS file-drag detection (zero polling when LMB is up; ~180ms release grace).
        long nowMs = Environment.TickCount64;
        if (lmbDown)
        {
            if (NekoDropService.IsExternalOsFileDragVisible())
            {
                _globalDragReleaseDeadlineMs = 0;
                if (!_globalOsFileDragActive)
                {
                    _globalOsFileDragActive = true;
                    App.NekoDrop.CloakExistingDragFloats();
                    if (nowMs - _lastGlobalDragNekoRefreshMs > 5000)
                    {
                        _lastGlobalDragNekoRefreshMs = nowMs;
                        _ = App.NekoDrop.RefreshSnapshotAsync();
                    }
                    if (!_isExpanded || _activeTab != 5)
                    {
                        _globalDragAutoPeeking = true;
                        OpenExpandedTab(5, openedExternally: false, toggleIfAlreadyOpen: false);
                    }
                }
            }
        }
        else if (_globalOsFileDragActive)
        {
            if (_globalDragReleaseDeadlineMs == 0)
            {
                _globalDragReleaseDeadlineMs = nowMs + NekoDropDragMatcher.GlobalDragReleaseGraceMs;
            }
            else if (NekoDropDragMatcher.ShouldExpireGlobalDragRelease(_globalOsFileDragActive, false, _globalDragReleaseDeadlineMs, nowMs))
            {
                _globalOsFileDragActive = false;
                _globalDragReleaseDeadlineMs = 0;
                if (_globalDragAutoPeeking)
                {
                    _globalDragAutoPeeking = false;
                    if (_isExpanded && !_isPointerInside && !ShouldHoldExpandedForBackgroundTask() && !_collapseDelayTimer.IsEnabled)
                    {
                        _collapseDelayTimer.Start();
                    }
                }
            }
        }

        // Adaptive idle poll cadence: 200ms when collapsed & cursor is far from top edge (~70% fewer wakeups),
        // 60ms when expanded or approaching the top edge for responsive hover/reveal.
        var monFast = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
        var work = monFast.rcWork;
        var hover = _sideEdges.Sample(pt.X, pt.Y, work.Left, work.Top, work.Right, work.Bottom,
            App.Settings.BrightnessEdgeSliderEnabled, Environment.TickCount64);
        bool volumeOpen = ((App)Application.Current).SampleFlyouts(hover.Open, pt);
        bool fastPoll = _isExpanded || _showingHud || _showingBanner || hover.Near || volumeOpen ||
            (pt.Y >= monFast.rcMonitor.Top && pt.Y <= monFast.rcMonitor.Top + 90);
        var desiredEdgeInterval = fastPoll ? TimeSpan.FromMilliseconds(60) : TimeSpan.FromMilliseconds(200);
        if (_edgePollTimer.Interval != desiredEdgeInterval) _edgePollTimer.Interval = desiredEdgeInterval;

        // 1. Top-center edge hover reveal when Smart Auto-Hidden (60ms intent debounce -> straight to expanded)
        if (_isRetracted && !_isExpanded)
        {
            int centerX = monFast.rcMonitor.Left + monFast.rcMonitor.Width / 2;
            bool atTopCenter = pt.Y >= monFast.rcMonitor.Top && pt.Y <= monFast.rcMonitor.Top + 3 && Math.Abs(pt.X - centerX) <= 110;
            if (atTopCenter)
            {
                if (_topEdgeEnterTick == 0)
                {
                    _topEdgeEnterTick = nowTick;
                }
                else if (!ShouldSuppressNotchHoverExpand()
                    && (nowTick - _topEdgeEnterTick) * 1000.0 / Stopwatch.Frequency >= ShellIntuitionEngine.IslandHoverIntentMs)
                {
                    _topEdgeEnterTick = 0;
                    _activeTab = ResolveContextualOpenTab();
                    SetExpanded(true);
                }
            }
            else
            {
                _topEdgeEnterTick = 0;
            }
            return;
        }

        // 1a. Bulletproof collapsed-pill hover-expand fallback (handles focus changes / non-activating clicks)
        if (!_isExpanded && !_isRetracted && !_showingBanner && !_showingHud)
        {
            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            int pillHalfW = (int)Math.Round((_curWidthDip * scale) / 2.0) + 6;
            int pillH = (int)Math.Round(_curHeightDip * scale) + 4;
            int centerX = monFast.rcMonitor.Left + monFast.rcMonitor.Width / 2;
            bool inCollapsedPill = pt.Y >= monFast.rcMonitor.Top && pt.Y <= monFast.rcMonitor.Top + pillH &&
                                   Math.Abs(pt.X - centerX) <= pillHalfW;
            if (inCollapsedPill && !IsCursorOnPhoneBadge())
            {
                if (_topEdgeEnterTick == 0)
                {
                    _topEdgeEnterTick = nowTick;
                }
                else if (!ShouldSuppressNotchHoverExpand()
                    && (nowTick - _topEdgeEnterTick) * 1000.0 / Stopwatch.Frequency >= ShellIntuitionEngine.IslandHoverIntentMs)
                {
                    _topEdgeEnterTick = 0;
                    _activeTab = ResolveContextualOpenTab();
                    SetExpanded(true);
                }
            }
            else
            {
                _topEdgeEnterTick = 0;
            }
            return;
        }

        _topEdgeEnterTick = 0;

        // 1b. Ctrl+V paste shortcut while Drop tab (5) is open and Nectar owns foreground focus
        if (_isExpanded && (_activeTab == 5 || _activeTab == ShellIntuitionEngine.TabShelf) && Win32InteropHelper.GetForegroundWindow() == _hwnd)
        {
            bool pasteChord = (GetAsyncKeyState(0x11) & 0x8000) != 0 && (GetAsyncKeyState(0x56) & 0x8000) != 0;
            if (pasteChord && !_prevPasteChordDown)
            {
                _ = PasteToDropShelfAsync();
            }
            _prevPasteChordDown = pasteChord;
        }
        else
        {
            _prevPasteChordDown = false;
        }

        // OLE owns Escape and mouse release during a shelf drag. Never collapse its source.
        if (_shelfDragActive) return;
        // 1c. Universal Dismiss for active banners on Escape or outside click
        if (_showingBanner && !_isExpanded)
        {
            if ((GetAsyncKeyState(0x1B) & 0x8000) != 0)
            {
                DismissEphemeralOverlays();
                return;
            }
            bool bannerLeftDown = (GetAsyncKeyState(0x01) & 0x8000) != 0;
            if (bannerLeftDown && !_prevLeftDown && !pointerInNotch)
            {
                _prevLeftDown = bannerLeftDown;
                DismissEphemeralOverlays();
                return;
            }
            _prevLeftDown = bannerLeftDown;
        }

        // 2. Keep expanded notch open continuously while interacting or externally latched; collapse after leaving
        if (_isExpanded)
        {
            if ((GetAsyncKeyState(0x1B) & 0x8000) != 0)
            {
                _openedExternally = false;
                SetExpanded(false);
                return;
            }
            if (!_openedExternally)
            {
                bool outsideLeftDown = (GetAsyncKeyState(0x01) & 0x8000) != 0;
                if (outsideLeftDown && !_prevLeftDown && !pointerInNotch && !IsInteractingWithExpandedNotch())
                {
                    _prevLeftDown = outsideLeftDown;
                    SetExpanded(false);
                    return;
                }
                _prevLeftDown = outsideLeftDown;
            }
            if (_openedExternally)
            {
                _collapseDelayTimer.Stop();
                // A real pointer visit changes the temporary external latch into hover behavior.
                if (pointerInNotch)
                {
                    _openedExternally = false;
                    return;
                }

                bool leftDown = (GetAsyncKeyState(0x01) & 0x8000) != 0;
                double elapsedMs = (nowTick - _externalOpenTick) * 1000.0 / Stopwatch.Frequency;
                if (leftDown && !_prevLeftDown && elapsedMs > 280.0)
                {
                    if (!pointerInNotch && !IsInteractingWithExpandedNotch())
                    {
                        _prevLeftDown = leftDown;
                        _openedExternally = false;
                        SetExpanded(false);
                        return;
                    }
                }
                _prevLeftDown = leftDown;
                return;
            }

            if (ShouldHoldExpandedForBackgroundTask())
            {
                _collapseDelayTimer.Stop();
            }
            else
            {
                if (IsInteractingWithExpandedNotch())
                {
                    _collapseDelayTimer.Stop();
                }
                else if (!_collapseDelayTimer.IsEnabled)
                {
                    _collapseDelayTimer.Start();
                }
            }
        }
    }

    private void OnAccentChanged(object? sender, Color color)
    {
        DispatcherQueue.TryEnqueue(() => ApplyAccent(color));
    }

    private void ApplyAccent(Color color)
    {
        var brush = new SolidColorBrush(color);
        EqBar1.Background = brush;
        EqBar2.Background = brush;
        EqBar3.Background = brush;
        EqBar4.Background = brush;
        UpdateFocusStartButtonVisual();
        RenderFocusRing();
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        string clockStr = App.Settings.FormatTime(now);
        if (clockStr == _lastClockMinute) return;
        _lastClockMinute = clockStr;
        CompactClockText.Text = clockStr;
        UpdateIzzyPetVisual();
        StatusClockText.Text = clockStr;
        StatusDateText.Text = now.ToString("ddd, MMM d");
    }

    private void ApplyCachedSystemMetrics()
    {
        double cpuW = StatusCpuTrack?.ActualWidth > 0 ? StatusCpuTrack.ActualWidth : 156.0;
        double ramW = StatusRamTrack?.ActualWidth > 0 ? StatusRamTrack.ActualWidth : 156.0;
        if (StatusCpuFill is not null) StatusCpuFill.Width = Math.Round(cpuW * (Math.Clamp(_cachedCpu, 0, 100) / 100.0));
        if (StatusRamFill is not null) StatusRamFill.Width = Math.Round(ramW * (Math.Clamp(_cachedRam, 0, 100) / 100.0));
        StatusCpuText.Text = $"{_cachedCpu}%";
        StatusRamText.Text = $"{_cachedRam}%";
    }

    private void RefreshSystemMetricsAsync()
    {
        if (!_isExpanded || _activeTab != 0 || App.GamingMode.IsActive) return;
        if (Interlocked.Exchange(ref _metricsRefreshInFlight, 1) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                var snap = App.Telemetry.SampleNow(includeThermals: true);
                DispatcherQueue.TryEnqueue(() =>
                {
                    _cachedCpu = snap.CpuPercent;
                    _cachedRam = snap.RamPercent;
                    if (_isExpanded && _activeTab == 0)
                    {
                        ApplyCachedSystemMetrics();
                        ApplyThermalReadout(snap);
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

    private void ApplyThermalReadout(TelemetrySnapshot snap)
    {
        if (StatusThermalText is null) return;
        var parts = new List<string>(2);
        if (snap.CpuTempC.HasValue) parts.Add($"CPU {snap.CpuTempC.Value}°C");
        if (snap.GpuTempC.HasValue)
        {
            string gpuPart = snap.GpuPercent.HasValue
                ? $"GPU {snap.GpuTempC.Value}°C ({snap.GpuPercent.Value}%)"
                : $"GPU {snap.GpuTempC.Value}°C";
            parts.Add(gpuPart);
        }

        if (parts.Count == 0)
        {
            StatusThermalText.Visibility = Visibility.Collapsed;
        }
        else
        {
            StatusThermalText.Text = string.Join("  ·  ", parts);
            StatusThermalText.Visibility = Visibility.Visible;
        }
    }

    private void OnWeatherChanged(object? sender, WeatherSnapshot snapshot)
    {
        DispatcherQueue.TryEnqueue(() => ApplyWeather(snapshot));
    }

    private void ApplyWeather(WeatherSnapshot s)
    {
        CompactWeatherIcon.Glyph = s.Glyph;
        StatusWeatherIcon.Glyph = s.Glyph;
        bool c = App.Settings.UseCelsius;
        string unit = c ? "C" : "F";
        CompactTempText.Text = s.IsLoaded ? WeatherService.FormatTemp(s.TempFahrenheit, c, includeUnit: false) : "--°";
        StatusTempText.Text = s.IsLoaded ? WeatherService.FormatTemp(s.TempFahrenheit, c, includeUnit: true) : $"--°{unit}";
        StatusConditionText.Text = s.Condition;
        StatusWeatherHighLowText.Text = s.IsLoaded
            ? $"{s.Location} · H:{WeatherService.FormatTemp(s.HighF, c, includeUnit: false)} L:{WeatherService.FormatTemp(s.LowF, c, includeUnit: false)}"
            : $"{s.Location} · H:--° L:--°";

        if (s.IsLoaded)
        {
            var lines = new List<string>
            {
                $"{s.Location} — {s.Condition}",
                $"Feels like {WeatherService.FormatTemp(s.FeelsLikeF, c, includeUnit: true)}"
            };
            if (s.HumidityPercent >= 0) lines.Add($"Humidity: {s.HumidityPercent}%");
            if (s.WindMph >= 0)
            {
                lines.Add(c
                    ? $"Wind: {(int)Math.Round(s.WindMph * 1.60934)} km/h"
                    : $"Wind: {s.WindMph} mph");
            }
            if (s.UvIndex >= 0) lines.Add($"UV Index: {s.UvIndex:0.#}");
            if (!string.IsNullOrWhiteSpace(s.Sunrise) && !string.IsNullOrWhiteSpace(s.Sunset))
            {
                lines.Add($"Sunrise {s.Sunrise} · Sunset {s.Sunset}");
            }
            string weatherTip = string.Join("\n", lines);
            ToolTipService.SetToolTip(StatusWeatherIcon, weatherTip);
            ToolTipService.SetToolTip(StatusTempText, weatherTip);
        }
    }

    private void RefreshWeather_Click(object sender, RoutedEventArgs e)
    {
        _ = App.Weather.RefreshAsync(force: true);
    }

    private void OnMediaChanged(object? sender, MediaSnapshot snapshot)
    {
        DispatcherQueue.TryEnqueue(() => ApplyMedia(snapshot));
    }

    private bool MediaTickNeeded() => App.Media.Current.IsPlaying && !_isRetracted
        && !App.GamingMode.IsActive && (!_isExpanded || _activeTab == 1);

    private void UpdateMediaTimer()
    {
        if (_mediaTickTimer is null) return;
        if (MediaTickNeeded())
        {
            if (!_mediaTickTimer.IsEnabled) _mediaTickTimer.Start();
        }
        else if (_mediaTickTimer.IsEnabled) _mediaTickTimer.Stop();
    }

    private void UpdateTimeline(MediaSnapshot s)
    {
        _lastDuration = s.Duration;
        MediaPositionText.Text = FormatDuration(s.Position);
        MediaDurationText.Text = FormatDuration(s.Duration);

        if (!_scrubbingTimeline)
        {
            _timelinePct = s.Duration.TotalSeconds > 0
                ? Math.Clamp((s.Position.TotalSeconds / s.Duration.TotalSeconds) * 100.0, 0.0, 100.0)
                : 0.0;
            RenderMediaTimelineFill(_timelinePct);
        }
        UpdateSyncedLyricLine(s);
    }

    private GlassChromeAttachment? _glassChrome;
    private bool _lastMediaIsPlaying;
    private bool _hoverPeekActive;
    private Color? _cachedMediaDominant;
    private TrackLyricsResult? _activeLyrics;
    private string _activeLyricsTrackKey = string.Empty;

    private void UpdateSyncedLyricLine(MediaSnapshot s)
    {
        if (!s.HasSession || _activeLyrics is null || !_activeLyrics.HasSyncedLyrics)
        {
            if (MediaLyricTickerText.Visibility != Visibility.Collapsed)
            {
                MediaLyricTickerText.Visibility = Visibility.Collapsed;
                MediaLyricTickerText.Text = string.Empty;
            }
            return;
        }
        var line = LyricsService.GetActiveLine(_activeLyrics.SyncedLines, s.Position);
        if (line is null || string.IsNullOrWhiteSpace(line.Text))
        {
            MediaLyricTickerText.Visibility = Visibility.Collapsed;
            return;
        }
        MediaLyricTickerText.Text = line.Text;
        MediaLyricTickerText.Visibility = Visibility.Visible;
    }

    private async Task RefreshLyricsForTrackAsync(MediaSnapshot s)
    {
        if (!s.HasSession || string.IsNullOrWhiteSpace(s.Title))
        {
            _activeLyrics = null;
            _activeLyricsTrackKey = string.Empty;
            DispatcherQueue.TryEnqueue(() => MediaLyricTickerText.Visibility = Visibility.Collapsed);
            return;
        }
        string key = LyricsService.BuildTrackKey(s.Artist, s.Title, s.Duration.TotalSeconds);
        if (string.Equals(key, _activeLyricsTrackKey, StringComparison.OrdinalIgnoreCase)) return;
        _activeLyricsTrackKey = key;
        _activeLyrics = null;
        DispatcherQueue.TryEnqueue(() => MediaLyricTickerText.Visibility = Visibility.Collapsed);

        var fetched = await App.Lyrics.FetchLyricsAsync(s.Artist, s.Title, durationSeconds: s.Duration.TotalSeconds);
        if (!string.Equals(key, _activeLyricsTrackKey, StringComparison.OrdinalIgnoreCase)) return;
        _activeLyrics = fetched;
        DispatcherQueue.TryEnqueue(() => UpdateSyncedLyricLine(App.Media.Current));
    }

    private async void ApplyMedia(MediaSnapshot s)
    {
        UpdateMediaTimer();
        CompactIdlePanel.Visibility = s.HasSession ? Visibility.Collapsed : Visibility.Visible;
        CompactMediaPanel.Visibility = s.HasSession ? Visibility.Visible : Visibility.Collapsed;

        StatusMediaPillText.Text = s.HasSession ? s.Title : "Idle";

        CompactMediaTitle.Text = string.IsNullOrWhiteSpace(s.Title) ? "Playing" : s.Title;
        MediaTitleText.Text = s.HasSession ? s.Title : "Nothing Playing";
        MediaArtistText.Text = s.HasSession ? s.Artist : "Start music or video in any app";
        MediaPlayPauseIcon.Glyph = s.IsPlaying ? "\uE769" : "\uE768";
        MediaPlayPauseIcon.Margin = s.IsPlaying ? new Thickness(0) : new Thickness(1, 0, 0, 0);
        if (s.IsPlaying != _lastMediaIsPlaying)
        {
            _lastMediaIsPlaying = s.IsPlaying;
            if (ExpandedAlbumArtFrame is not null)
            {
                float artScale = s.IsPlaying ? 1.0f : 0.92f;
                MotionKit.AnimateSpringScale(ExpandedAlbumArtFrame, new Vector3(artScale, artScale, 1f), useIslandExpand: s.IsPlaying);
            }
        }

        UpdateTimeline(s);

        string sig = $"{s.HasSession}:{s.Title}:{s.Artist}";
        if (sig != _lastMediaSignature)
        {
            _lastMediaSignature = sig;
            _ = RefreshLyricsForTrackAsync(s);
            if (!_isExpanded)
            {
                ResizeAndPositionIsland();
            }
        }

        if (!ReferenceEquals(_lastThumbRef, s.Thumbnail))
        {
            var expectedThumb = s.Thumbnail;
            _lastThumbRef = expectedThumb;
            if (expectedThumb is not null)
            {
                try
                {
                    using var stream = await expectedThumb.OpenReadAsync();
                    var bmp = new BitmapImage();
                    await bmp.SetSourceAsync(stream);
                    if (!ReferenceEquals(_lastThumbRef, expectedThumb)) return;

                    CompactAlbumArt.Source = bmp;
                    CompactAlbumArt.Visibility = Visibility.Visible;
                    CompactAlbumFallbackIcon.Visibility = Visibility.Collapsed;
                    ExpandedAlbumArt.Source = bmp;
                    ExpandedAlbumArt.Visibility = Visibility.Visible;
                    ExpandedAlbumFallbackIcon.Visibility = Visibility.Collapsed;

                    var dominant = await MediaService.SampleDominantColorAsync(expectedThumb);
                    if (!ReferenceEquals(_lastThumbRef, expectedThumb)) return;
                    ApplyMediaAmbientBleed(dominant);
                }
                catch
                {
                    if (ReferenceEquals(_lastThumbRef, expectedThumb)) ClearAlbumArt();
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
        _cachedMediaDominant = dominant;
        if (dominant is null || App.GamingMode.IsActive)
        {
            MediaAmbientCard.Background = new SolidColorBrush(Colors.Transparent);
            return;
        }

        var c = dominant.Value;
        var bleed = new RadialGradientBrush
        {
            Center = new global::Windows.Foundation.Point(0.18, 0.45),
            GradientOrigin = new global::Windows.Foundation.Point(0.16, 0.40),
            RadiusX = 0.78,
            RadiusY = 0.95
        };
        bleed.GradientStops.Add(new GradientStop { Color = Color.FromArgb(56, c.R, c.G, c.B), Offset = 0.0 });
        bleed.GradientStops.Add(new GradientStop { Color = Color.FromArgb(20, c.R, c.G, c.B), Offset = 0.52 });
        bleed.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, c.R, c.G, c.B), Offset = 1.0 });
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
        float s1 = _eqTick switch { 0 => 0.42f, 1 => 0.94f, 2 => 0.58f, _ => 0.80f };
        float s2 = _eqTick switch { 0 => 0.92f, 1 => 0.50f, 2 => 1.00f, _ => 0.64f };
        float s3 = _eqTick switch { 0 => 0.56f, 1 => 0.78f, 2 => 0.36f, _ => 0.92f };
        float s4 = _eqTick switch { 0 => 0.78f, 1 => 0.44f, 2 => 0.86f, _ => 0.52f };

        AnimateEqBarGpu(EqBar1, s1);
        AnimateEqBarGpu(EqBar2, s2);
        AnimateEqBarGpu(EqBar3, s3);
        AnimateEqBarGpu(EqBar4, s4);
    }

    private static void AnimateEqBarGpu(FrameworkElement bar, float scaleY)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(bar);
            visual.CenterPoint = new Vector3(1.25f, 14f, 0f);
            if (DisplayMotionHelper.IsReducedMotionEnabled())
            {
                visual.StopAnimation(nameof(visual.Scale));
                visual.Scale = new Vector3(1f, scaleY, 1f);
                return;
            }
            var spring = MotionKit.SelectionGlideSpring(visual.Compositor, new Vector3(1f, scaleY, 1f));
            visual.StartAnimation(nameof(visual.Scale), spring);
        }
        catch { }
    }

    private static string FormatDuration(TimeSpan t)
    {
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}";
        return $"{t.Minutes}:{t.Seconds:D2}";
    }

    private void MediaPrev_Click(object sender, RoutedEventArgs e) => _ = App.Media.SkipPreviousAsync();
    private void MediaPlayPause_Click(object sender, RoutedEventArgs e) => _ = App.Media.TogglePlayPauseAsync();
    private void MediaNext_Click(object sender, RoutedEventArgs e) => _ = App.Media.SkipNextAsync();

    private void RenderMediaTimelineFill(double pct)
    {
        if (MediaTimelineFill is null || MediaTimelineTrack is null) return;
        double trackW = MediaTimelineTrack.ActualWidth > 0 ? MediaTimelineTrack.ActualWidth : 420.0;
        MediaTimelineFill.Width = Math.Clamp(Math.Round(trackW * (pct / 100.0)), 0.0, trackW);
    }

    private void UpdateTimelineFromPointer(PointerRoutedEventArgs e)
    {
        if (_lastDuration.TotalSeconds <= 0) return;
        double trackW = MediaTimelineTrack.ActualWidth > 0 ? MediaTimelineTrack.ActualWidth : 420.0;
        double x = e.GetCurrentPoint(MediaTimelineTrack).Position.X;
        _timelinePct = Math.Clamp((x / trackW) * 100.0, 0.0, 100.0);
        RenderMediaTimelineFill(_timelinePct);
        MediaPositionText.Text = FormatDuration(TimeSpan.FromSeconds((_timelinePct / 100.0) * _lastDuration.TotalSeconds));
    }

    private void MediaTimeline_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_lastDuration.TotalSeconds <= 0) return;
        _scrubbingTimeline = true;
        MediaTimelineHit.CapturePointer(e.Pointer);
        UpdateTimelineFromPointer(e);
    }

    private void MediaTimeline_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_scrubbingTimeline) return;
        UpdateTimelineFromPointer(e);
    }

    private void MediaTimeline_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_scrubbingTimeline) return;
        _scrubbingTimeline = false;
        MediaTimelineHit.ReleasePointerCapture(e.Pointer);
        if (_lastDuration.TotalSeconds > 0)
        {
            _ = App.Media.SeekAsync(TimeSpan.FromSeconds((_timelinePct / 100.0) * _lastDuration.TotalSeconds));
        }
    }

    private void MediaTimeline_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _scrubbingTimeline = false;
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
                    _audioDevices = devices;
                    var current = _audioDevices.FirstOrDefault(d => d.IsDefault) ?? _audioDevices.FirstOrDefault();
                    if (MediaOutputDeviceText is not null)
                    {
                        MediaOutputDeviceText.Text = CommandPaletteEngine.ShortenAudioDeviceName(current?.Name);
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

    private void MediaOutputFlyout_Opening(object? sender, object e)
    {
        if (MediaOutputFlyout is null) return;
        MediaOutputFlyout.Items.Clear();
        if (_audioDevices.Count == 0)
        {
            MediaOutputFlyout.Items.Add(new MenuFlyoutItem { Text = "No audio output devices", IsEnabled = false });
            RefreshAudioOutputDevicesAsync();
            return;
        }

        foreach (var dev in _audioDevices)
        {
            var captured = dev;
            var item = new ToggleMenuFlyoutItem
            {
                Text = CommandPaletteEngine.ShortenAudioDeviceName(captured.Name),
                IsChecked = captured.IsDefault
            };
            item.Click += (_, _) =>
            {
                if (MediaOutputDeviceText is not null)
                {
                    MediaOutputDeviceText.Text = CommandPaletteEngine.ShortenAudioDeviceName(captured.Name);
                }
                _ = Task.Run(() =>
                {
                    App.SystemControl.SetDefaultAudioOutputDevice(captured.Id);
                    RefreshAudioOutputDevicesAsync();
                });
            };
            MediaOutputFlyout.Items.Add(item);
        }

        if (App.Integrations.IsEnabled("spotify"))
        {
            MediaOutputFlyout.Items.Add(new MenuFlyoutSeparator());
            var spotifySub = new MenuFlyoutSubItem
            {
                Text = "Spotify Connect",
                Icon = new FontIcon { Glyph = "\uE8D6" }
            };
            var devices = App.Integrations.SpotifyDevices;
            if (devices.Count == 0)
            {
                var refreshItem = new MenuFlyoutItem { Text = "Refresh Spotify Connect devices…" };
                refreshItem.Click += async (_, _) =>
                {
                    var found = await App.Integrations.RefreshSpotifyDevicesAsync();
                    ShowTransientToast("Spotify Connect", found.Count > 0 ? $"Found {found.Count} device(s)" : "No active Spotify devices", "Open output menu to transfer");
                };
                spotifySub.Items.Add(refreshItem);
            }
            else
            {
                foreach (var spDev in devices)
                {
                    var capturedSp = spDev;
                    var spItem = new ToggleMenuFlyoutItem
                    {
                        Text = $"{capturedSp.Name} ({capturedSp.Type})",
                        IsChecked = capturedSp.IsActive
                    };
                    spItem.Click += async (_, _) =>
                    {
                        var (_, msg) = await App.Integrations.TransferSpotifyPlaybackAsync(capturedSp.Id, capturedSp.Name);
                        ShowTransientToast("Spotify Connect", msg, string.Empty);
                    };
                    spotifySub.Items.Add(spItem);
                }
            }
            MediaOutputFlyout.Items.Add(spotifySub);
        }
    }

    private void ApplyCachedControlCenterState()
    {
        if (CtrlVolumeFill is null || MediaVolumeFill is null || CtrlBrightnessRow is null) return;

        double ctrlVolW = CtrlVolumeTrack.ActualWidth > 0 ? CtrlVolumeTrack.ActualWidth : 360.0;
        double mediaVolW = MediaVolumeTrack.ActualWidth > 0 ? MediaVolumeTrack.ActualWidth : 326.0;
        double briW = CtrlBrightnessRow.ActualWidth > 0 ? CtrlBrightnessRow.ActualWidth : 520.0;

        int effVol = _cachedMuted ? 0 : _cachedVolume;
        CtrlVolumeFill.Width = Math.Round(ctrlVolW * (effVol / 100.0));
        MediaVolumeFill.Width = Math.Round(mediaVolW * (effVol / 100.0));
        CtrlVolumeText.Text = _cachedMuted ? "Muted" : $"{_cachedVolume}%";
        MediaVolumeLabel.Text = _cachedMuted ? "Mute" : $"{_cachedVolume}%";
        string volGlyph = _cachedMuted || _cachedVolume == 0 ? "\uE74F" : "\uE767";
        CtrlMuteIcon.Glyph = volGlyph;
        if (MediaVolumeIcon is not null) MediaVolumeIcon.Glyph = volGlyph;

        // Dynamic high-contrast ink whenever bright capsule fill extends beneath left glyph (>=10%) or right % (>=82%)
        CtrlMuteIcon.Foreground = effVol >= 10 ? DarkInkBrush : LightInkBrush;
        CtrlVolumeText.Foreground = effVol >= 82 ? DarkInkBrush : LightInkBrush;
        if (MediaVolumeIcon is not null) MediaVolumeIcon.Foreground = effVol >= 10 ? DarkInkBrush : LightInkBrush;
        MediaVolumeLabel.Foreground = effVol >= 82 ? DarkInkBrush : LightInkBrush;

        // Auto-collapse Brightness row completely on desktop monitors lacking WMI & DDC/CI
        bool wasVisible = CtrlBrightnessRow.Visibility == Visibility.Visible;
        CtrlBrightnessRow.Visibility = _cachedBrightnessSupported ? Visibility.Visible : Visibility.Collapsed;
        CtrlBrightnessFill.Width = Math.Round(briW * (_cachedBrightness / 100.0));
        CtrlBrightnessText.Text = $"{_cachedBrightness}%";
        if (CtrlBrightnessIcon is not null) CtrlBrightnessIcon.Foreground = _cachedBrightness >= 10 ? DarkInkBrush : LightInkBrush;
        CtrlBrightnessText.Foreground = _cachedBrightness >= 82 ? DarkInkBrush : LightInkBrush;

        if (wasVisible != _cachedBrightnessSupported && _isExpanded && _activeTab == 2)
        {
            ResizeAndPositionIsland();
        }

        UpdateDockAutoHideTile();
        UpdateTaskbarTile();
        UpdateDndVisuals();
        UpdateGamingModeVisual();
        PopulateControlsWave2Strip();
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

    private static SolidColorBrush SquircleBrush(bool active) =>
        new(active ? Color.FromArgb(56, 255, 255, 255) : Color.FromArgb(14, 255, 255, 255));

    private async Task RefreshRadioTilesAsync()
    {
        try
        {
            var wifi = await App.SystemControl.GetRadioStateAsync(global::Windows.Devices.Radios.RadioKind.WiFi);
            bool wifiOn = wifi.Available ? wifi.IsOn : App.SystemControl.IsNetworkAvailable();
            CtrlWifiBtn.Background = SquircleBrush(wifiOn);

            var bt = await App.SystemControl.GetRadioStateAsync(global::Windows.Devices.Radios.RadioKind.Bluetooth);
            CtrlBtBtn.Background = SquircleBrush(bt.Available && bt.IsOn);
        }
        catch { }
    }

    private void CommitVolumePercent(int val)
    {
        val = Math.Clamp(val, 0, 100);
        _cachedVolume = val;
        _cachedMuted = false;
        ApplyCachedControlCenterState();
        _ = Task.Run(() =>
        {
            App.SystemControl.SetMuted(false);
            App.SystemControl.SetVolumePercent(val);
        });
    }

    private void CommitBrightnessPercent(int val)
    {
        val = Math.Clamp(val, 0, 100);
        _cachedBrightness = val;
        ApplyCachedControlCenterState();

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

    private void CtrlVolume_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _scrubbingCtrlVol = true;
        CtrlVolumeTrack.CapturePointer(e.Pointer);
        double w = CtrlVolumeTrack.ActualWidth > 0 ? CtrlVolumeTrack.ActualWidth : 360.0;
        CommitVolumePercent((int)Math.Round(Math.Clamp(e.GetCurrentPoint(CtrlVolumeTrack).Position.X / w, 0, 1) * 100));
    }

    private void CtrlVolume_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_scrubbingCtrlVol) return;
        double w = CtrlVolumeTrack.ActualWidth > 0 ? CtrlVolumeTrack.ActualWidth : 360.0;
        CommitVolumePercent((int)Math.Round(Math.Clamp(e.GetCurrentPoint(CtrlVolumeTrack).Position.X / w, 0, 1) * 100));
    }

    private void CtrlVolume_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_scrubbingCtrlVol) return;
        _scrubbingCtrlVol = false;
        CtrlVolumeTrack.ReleasePointerCapture(e.Pointer);
    }

    private void CtrlVolume_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _scrubbingCtrlVol = false;

    private void MediaVolume_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _scrubbingMediaVol = true;
        MediaVolumeTrack.CapturePointer(e.Pointer);
        double w = MediaVolumeTrack.ActualWidth > 0 ? MediaVolumeTrack.ActualWidth : 326.0;
        CommitVolumePercent((int)Math.Round(Math.Clamp(e.GetCurrentPoint(MediaVolumeTrack).Position.X / w, 0, 1) * 100));
    }

    private void MediaVolume_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_scrubbingMediaVol) return;
        double w = MediaVolumeTrack.ActualWidth > 0 ? MediaVolumeTrack.ActualWidth : 326.0;
        CommitVolumePercent((int)Math.Round(Math.Clamp(e.GetCurrentPoint(MediaVolumeTrack).Position.X / w, 0, 1) * 100));
    }

    private void MediaVolume_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_scrubbingMediaVol) return;
        _scrubbingMediaVol = false;
        MediaVolumeTrack.ReleasePointerCapture(e.Pointer);
    }

    private void MediaVolume_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _scrubbingMediaVol = false;

    private void VolumeCapsule_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(RootGrid).Properties.MouseWheelDelta;
        if (delta == 0) return;
        CommitVolumePercent(_cachedVolume + (delta > 0 ? 2 : -2));
        e.Handled = true;
    }

    private void CtrlBrightness_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_cachedBrightnessSupported) return;
        _scrubbingBrightness = true;
        CtrlBrightnessRow.CapturePointer(e.Pointer);
        double w = CtrlBrightnessRow.ActualWidth > 0 ? CtrlBrightnessRow.ActualWidth : 520.0;
        CommitBrightnessPercent((int)Math.Round(Math.Clamp(e.GetCurrentPoint(CtrlBrightnessRow).Position.X / w, 0, 1) * 100));
    }

    private void CtrlBrightness_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_scrubbingBrightness) return;
        double w = CtrlBrightnessRow.ActualWidth > 0 ? CtrlBrightnessRow.ActualWidth : 520.0;
        CommitBrightnessPercent((int)Math.Round(Math.Clamp(e.GetCurrentPoint(CtrlBrightnessRow).Position.X / w, 0, 1) * 100));
    }

    private void CtrlBrightness_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_scrubbingBrightness) return;
        _scrubbingBrightness = false;
        CtrlBrightnessRow.ReleasePointerCapture(e.Pointer);
    }

    private void CtrlBrightness_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _scrubbingBrightness = false;

    private void BrightnessCapsule_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!_cachedBrightnessSupported) return;
        int delta = e.GetCurrentPoint(RootGrid).Properties.MouseWheelDelta;
        if (delta == 0) return;
        CommitBrightnessPercent(_cachedBrightness + (delta > 0 ? 4 : -4));
        e.Handled = true;
    }

    private async void CtrlWifi_Click(object sender, RoutedEventArgs e)
    {
        _ = await App.SystemControl.ToggleRadioOrOpenSettingsAsync(global::Windows.Devices.Radios.RadioKind.WiFi);
        await RefreshRadioTilesAsync();
    }

    private async void CtrlBt_Click(object sender, RoutedEventArgs e)
    {
        _ = await App.SystemControl.ToggleRadioOrOpenSettingsAsync(global::Windows.Devices.Radios.RadioKind.Bluetooth);
        await RefreshRadioTilesAsync();
    }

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
        if (CtrlDndBtn is not null) CtrlDndBtn.Background = SquircleBrush(_dndEnabled);
        string focusPhaseTag = _focusPhase switch
        {
            FocusPhase.ShortBreak => "BREAK",
            FocusPhase.LongBreak => "LONG BREAK",
            _ => _completedWorkSessionsToday > 0 ? $"SESSION {_completedWorkSessionsToday + 1}" : "FOCUS"
        };
        FocusDndBadge.Text = _dndEnabled ? $"{focusPhaseTag} · DND" : focusPhaseTag;
        FocusDndToggleBtn.Foreground = _dndEnabled ? DarkInkBrush : LightInkBrush;
        FocusDndToggleBtn.Background = _dndEnabled
            ? new SolidColorBrush(Color.FromArgb(228, 234, 239, 245))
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
        App.Settings.SaveToDisk();
        UpdateDockAutoHideTile();
    }

    private void OnDockVisibilityChanged(object? sender, DockVisibilityMode mode)
    {
        DispatcherQueue.TryEnqueue(UpdateDockAutoHideTile);
    }

    private void UpdateDockAutoHideTile()
    {
        if (CtrlDockAutoHideBtn is null || CtrlDockLabel is null) return;
        bool isAuto = App.Dock.VisibilityMode != DockVisibilityMode.AlwaysVisible;
        CtrlDockAutoHideBtn.Background = SquircleBrush(isAuto);
        CtrlDockLabel.Text = App.Dock.VisibilityMode switch
        {
            DockVisibilityMode.SmartAutoHide => "Smart",
            DockVisibilityMode.AlwaysAutoHide => "Auto",
            _ => "Pinned"
        };
    }

    private void CtrlTaskbar_Click(object sender, RoutedEventArgs e)
    {
        App.Taskbar.HideTaskbar = !App.Taskbar.HideTaskbar;
        App.Settings.SaveToDisk();
    }

    private void OnHideTaskbarChanged(object? sender, bool hidden)
    {
        DispatcherQueue.TryEnqueue(UpdateTaskbarTile);
    }

    private void UpdateTaskbarTile()
    {
        if (CtrlTaskbarBtn is not null) CtrlTaskbarBtn.Background = SquircleBrush(App.Taskbar.HideTaskbar);
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app) app.OpenSettings();
    }

    // === CLIPS TAB (RAM-only 15-item history) ===
    private void OnClipboardHistoryChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() => { if (_isExpanded && _activeTab == 3) ResizeAndPositionIsland(); });
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isExpanded && _activeTab == 3)
            {
                RefreshClipsList();
            }
        });
    }

    private void ClipsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized) return;
        RefreshClipsList();
    }

    private void RefreshClipsList()
    {
        if (ClipsListPanel is null || ClipsHeaderText is null) return;
        ClipsListPanel.Children.Clear();
        var entries = App.ClipboardHistory.Entries;
        string filterQuery = ClipsSearchBox?.Text ?? string.Empty;
        var filtered = ClipboardHistoryService.Filter(entries, filterQuery);

        ClipsHeaderText.Text = string.IsNullOrWhiteSpace(filterQuery)
            ? $"Clipboard ({entries.Count} / 15)"
            : $"Clipboard ({filtered.Count} / {entries.Count})";

        if (ClipsClearBtn is not null)
        {
            bool hasUnpinned = entries.Any(e => !e.IsPinned);
            ClipsClearBtn.IsEnabled = hasUnpinned;
            ClipsClearBtn.Opacity = hasUnpinned ? 1.0 : 0.4;
        }

        if (filtered.Count == 0)
        {
            bool isFiltering = !string.IsNullOrWhiteSpace(filterQuery) && entries.Count > 0;
            var emptyStack = new StackPanel
            {
                Spacing = 5,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 22, 0, 0)
            };
            emptyStack.Children.Add(new FontIcon
            {
                Glyph = isFiltering ? "\uE721" : "\uE8C8",
                FontSize = 18,
                Foreground = new SolidColorBrush(Color.FromArgb(170, 148, 163, 184)),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            emptyStack.Children.Add(new TextBlock
            {
                Text = isFiltering ? "No matching clips" : "Clipboard is empty",
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(230, 226, 232, 240)),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            emptyStack.Children.Add(new TextBlock
            {
                Text = isFiltering
                    ? "Try a different keyword or type 'pinned' to view pinned items."
                    : "Copy text, links, or files anywhere on Windows. Password-manager items are skipped automatically.",
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11.0,
                Foreground = new SolidColorBrush(Color.FromArgb(215, 134, 146, 166)),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                MaxWidth = 380,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            ClipsListPanel.Children.Add(emptyStack);
            return;
        }

        foreach (var entry in filtered)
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
                Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 2, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = entry.Kind,
                    FontFamily = new FontFamily("Segoe UI Variable"),
                    FontSize = 10,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(235, 200, 212, 232))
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
                Text = $"{App.Settings.FormatTime(entry.CapturedAt.LocalDateTime)} · Click to paste",
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 9.5,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 134, 146, 166))
            });
            Grid.SetColumn(textStack, 1);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            var captured = entry;

            var copyIcon = new FontIcon { Glyph = "\uE8C8", FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(235, 230, 236, 245)) };
            var copyBtn = new Button
            {
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
                BorderThickness = new Thickness(0),
                Content = copyIcon
            };
            ToolTipService.SetToolTip(copyBtn, "Copy without pasting");
            copyBtn.Click += async (_, _) =>
            {
                if (!await App.ClipboardHistory.CopyBackAsync(captured)) return;
                copyIcon.Glyph = "\uE73E";
                copyIcon.Foreground = new SolidColorBrush(Color.FromArgb(255, 52, 211, 153));
                await Task.Delay(900);
                copyIcon.Glyph = "\uE8C8";
                copyIcon.Foreground = new SolidColorBrush(Color.FromArgb(235, 230, 236, 245));
            };

            var pinBtn = new Button
            {
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(captured.IsPinned ? Color.FromArgb(228, 234, 239, 245) : Color.FromArgb(20, 255, 255, 255)),
                BorderThickness = new Thickness(0),
                Content = new FontIcon { Glyph = "\uE718", FontSize = 11, Foreground = captured.IsPinned ? DarkInkBrush : LightInkBrush }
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
                Background = new SolidColorBrush(Color.FromArgb(14, 255, 255, 255)),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(10),
                Child = row
            };
            card.PointerPressed += async (_, e) =>
            {
                if (e.OriginalSource is DependencyObject src && IsInsideButton(src)) return;
                e.Handled = true;
                if (!await App.ClipboardHistory.CopyBackAsync(captured)) return;
                SetExpanded(false);
                _ = SendCtrlVAsync();
            };
            ClipsListPanel.Children.Add(card);
        }
    }

    private static bool IsInsideButton(DependencyObject? obj)
    {
        while (obj is not null)
        {
            if (obj is Button) return true;
            obj = VisualTreeHelper.GetParent(obj);
        }
        return false;
    }

    private static async Task SendCtrlVAsync()
    {
        try
        {
            await Task.Delay(60);
            const uint INPUT_KEYBOARD = 1;
            const uint KEYEVENTF_KEYUP = 0x0002;
            const ushort VK_CONTROL = 0x11;
            const ushort VK_V = 0x56;

            var inputs = new Win32InteropHelper.INPUT[4];
            inputs[0].type = INPUT_KEYBOARD;
            inputs[0].u.ki.wVk = VK_CONTROL;
            inputs[1].type = INPUT_KEYBOARD;
            inputs[1].u.ki.wVk = VK_V;
            inputs[2].type = INPUT_KEYBOARD;
            inputs[2].u.ki.wVk = VK_V;
            inputs[2].u.ki.dwFlags = KEYEVENTF_KEYUP;
            inputs[3].type = INPUT_KEYBOARD;
            inputs[3].u.ki.wVk = VK_CONTROL;
            inputs[3].u.ki.dwFlags = KEYEVENTF_KEYUP;

            _ = Win32InteropHelper.SendInput(
                (uint)inputs.Length,
                inputs,
                System.Runtime.InteropServices.Marshal.SizeOf<Win32InteropHelper.INPUT>());
        }
        catch { }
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
            _focusPhase = FocusPhase.Work;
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
        var activeBg = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255));
        var activeFg = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250));
        var idleBg = new SolidColorBrush(Color.FromArgb(13, 255, 255, 255));
        var idleFg = new SolidColorBrush(Color.FromArgb(255, 168, 178, 194));

        foreach (var p in presets)
        {
            bool active = p.Tag?.ToString() == _focusPresetMinutes.ToString();
            p.Background = active ? activeBg : idleBg;
            p.Foreground = active ? activeFg : idleFg;
            p.BorderThickness = new Thickness(0);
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

    private DateTimeOffset _focusEndsAtUtc;

    private void FocusStartPause_Click(object sender, RoutedEventArgs e)
    {
        _focusRunning = !_focusRunning;
        if (_focusRunning)
        {
            _focusEndsAtUtc = DateTimeOffset.UtcNow + _focusRemaining;
            _focusTimer.Start();
            FocusStartPauseBtn.Content = "Pause";
            if (App.Integrations.IsEnabled("slack"))
            {
                _ = App.Integrations.SetSlackFocusStatusAsync(_focusEndsAtUtc);
            }
        }
        else
        {
            var rem = _focusEndsAtUtc - DateTimeOffset.UtcNow;
            if (rem > TimeSpan.Zero) _focusRemaining = rem;
            _focusTimer.Stop();
            FocusStartPauseBtn.Content = "Resume";
        }
        UpdateFocusText();
    }

    private void FocusReset_Click(object sender, RoutedEventArgs e)
    {
        _focusRunning = false;
        _focusPhase = FocusPhase.Work;
        _focusTimer.Stop();
        _focusRemaining = TimeSpan.FromMinutes(_focusPresetMinutes);
        _focusEndsAtUtc = default;
        FocusStartPauseBtn.Content = "Start";
        if (App.Integrations.IsEnabled("slack"))
        {
            _ = App.Integrations.ClearSlackFocusStatusAsync();
        }
        UpdateFocusText();
        RenderFocusRing();
    }

    private void OnFocusTick(object? sender, object e)
    {
        var computed = _focusEndsAtUtc - DateTimeOffset.UtcNow;
        if (computed.TotalSeconds <= 0.5)
        {
            _focusRunning = false;
            _focusTimer.Stop();
            FocusPhase finishedPhase = _focusPhase;
            if (App.Integrations.IsEnabled("slack"))
            {
                _ = App.Integrations.ClearSlackFocusStatusAsync();
            }

            var today = DateOnly.FromDateTime(DateTime.Now);
            if (today != _focusSessionDate)
            {
                _focusSessionDate = today;
                _completedWorkSessionsToday = 0;
            }

            if (finishedPhase == FocusPhase.Work)
            {
                _completedWorkSessionsToday++;
                bool isLongBreak = _completedWorkSessionsToday % 4 == 0;
                _focusPhase = isLongBreak ? FocusPhase.LongBreak : FocusPhase.ShortBreak;
                _focusRemaining = TimeSpan.FromMinutes(isLongBreak ? 15 : 5);
            }
            else
            {
                _focusPhase = FocusPhase.Work;
                _focusRemaining = TimeSpan.FromMinutes(_focusPresetMinutes);
            }

            FocusStartPauseBtn.Content = "Start";
            NotifyFocusSessionCompleted(finishedPhase);
        }
        else
        {
            _focusRemaining = computed;
        }

        UpdateFocusText();
        RenderFocusRing();
    }

    private void NotifyFocusSessionCompleted(FocusPhase finishedPhase)
    {
        try
        {
            if (!Win32InteropHelper.MessageBeep(Win32InteropHelper.MB_ICONASTERISK))
            {
                _ = Task.Run(() => { try { Console.Beep(880, 140); } catch { } });
            }
        }
        catch
        {
            _ = Task.Run(() => { try { Console.Beep(880, 140); } catch { } });
        }

        if (_isExpanded || App.GamingMode.IsActive) return;

        string goal = FocusGoalBox?.Text?.Trim() ?? string.Empty;
        string title = finishedPhase == FocusPhase.Work ? "Focus Session Complete" : "Break Complete";
        string nextCue = _focusPhase switch
        {
            FocusPhase.LongBreak => "Next: 15m long break",
            FocusPhase.ShortBreak => "Next: 5m break",
            _ => $"Next: {_focusPresetMinutes}m focus"
        };
        string body = finishedPhase == FocusPhase.Work
            ? (string.IsNullOrWhiteSpace(goal)
                ? $"Session #{_completedWorkSessionsToday} done · {nextCue}"
                : $"#{_completedWorkSessionsToday} · {goal} · {nextCue}")
            : $"Ready for session #{_completedWorkSessionsToday + 1} · {nextCue}";

        EnsureNotchVisible();
        _showingHud = false;
        _hudDismissTimer.Stop();
        HardwareHudView.Visibility = Visibility.Collapsed;

        _activeBannerToast = null;
        _activeBlueBubblesMessage = null;
        _activeBannerOtp = null;
        _activeBannerTargetTab = null;
        _activeBannerAction = null;
        if (BannerOtpBtn is not null) BannerOtpBtn.Visibility = Visibility.Collapsed;
        if (BannerQuickReplyRow is not null) BannerQuickReplyRow.Visibility = Visibility.Collapsed;

        _showingBanner = true;
        BannerAppNameText.Text = "Nectar Focus";
        BannerTitleText.Text = title;
        BannerBodyText.Text = body;
        BannerBodyText.Visibility = Visibility.Visible;

        CollapsedView.Visibility = Visibility.Collapsed;
        NotificationBannerView.Visibility = Visibility.Visible;
        ApplyNotchSurfaceVisual();
        ResizeAndPositionIsland();

        _bannerDismissTimer.Stop();
        if (!_isPointerInside) _bannerDismissTimer.Start();
    }

    private void UpdateFocusStartButtonVisual()
    {
        if (FocusStartPauseBtn is null) return;
        if (_focusRunning)
        {
            FocusStartPauseBtn.Background = new SolidColorBrush(Color.FromArgb(32, 255, 255, 255));
            FocusStartPauseBtn.Foreground = LightInkBrush;
        }
        else
        {
            FocusStartPauseBtn.Background = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250));
            FocusStartPauseBtn.Foreground = DarkInkBrush;
        }
    }

    private void UpdateFocusText()
    {
        UpdateFocusStartButtonVisual();
        string mmss = $"{(int)_focusRemaining.TotalMinutes:D2}:{_focusRemaining.Seconds:D2}";
        FocusCountdownText.Text = mmss;
        string phaseTag = _focusPhase switch
        {
            FocusPhase.ShortBreak => "BREAK",
            FocusPhase.LongBreak => "LONG BREAK",
            _ => _completedWorkSessionsToday > 0 ? $"SESSION {_completedWorkSessionsToday + 1}" : "FOCUS"
        };
        if (FocusDndBadge is not null)
        {
            FocusDndBadge.Text = _dndEnabled ? $"{phaseTag} · DND" : phaseTag;
        }
        StatusFocusPillText.Text = _focusRunning
            ? (_focusPhase == FocusPhase.Work ? $"Focus {mmss}" : $"Break {mmss}")
            : $"Focus {_focusPresetMinutes}m";
        if (FocusCollapsedBadge is not null && FocusCollapsedText is not null)
        {
            bool wasVisible = FocusCollapsedBadge.Visibility == Visibility.Visible;
            FocusCollapsedText.Text = mmss;
            FocusCollapsedBadge.Visibility = _focusRunning ? Visibility.Visible : Visibility.Collapsed;
            if (_focusRunning != wasVisible && !_isExpanded && !_showingBanner && !_showingHud)
            {
                ResizeAndPositionIsland();
            }
        }
    }

    private void RenderFocusRing()
    {
        if (FocusRingCanvas is null || !_isExpanded || _activeTab != 4) return;
        FocusRingCanvas.Children.Clear();

        double size = 116;
        double cx = size / 2.0;
        double cy = size / 2.0;
        double r = 50;

        var track = new Ellipse
        {
            Width = r * 2,
            Height = r * 2,
            Stroke = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)),
            StrokeThickness = 4
        };
        Canvas.SetLeft(track, cx - r);
        Canvas.SetTop(track, cy - r);
        FocusRingCanvas.Children.Add(track);

        int activePhaseMinutes = _focusPhase switch
        {
            FocusPhase.ShortBreak => 5,
            FocusPhase.LongBreak => 15,
            _ => _focusPresetMinutes
        };
        double total = Math.Max(1.0, activePhaseMinutes * 60.0);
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
                Stroke = new SolidColorBrush(_focusRunning ? Color.FromArgb(255, 52, 211, 153) : Color.FromArgb(235, 245, 247, 250)),
                StrokeThickness = 4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            FocusRingCanvas.Children.Add(arc);
        }
    }

    // === DROP TAB (Dedicated AirDrop / NekoDrop) & SHELF TAB (Dedicated File Stash) ===
    private void OnNekoDropDragFloatDetected(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || App.GamingMode.IsActive) return;
            long nowMs = Environment.TickCount64;
            _globalOsFileDragActive = true;
            _globalDragReleaseDeadlineMs = 0;
            if (nowMs - _lastGlobalDragNekoRefreshMs > 5000)
            {
                _lastGlobalDragNekoRefreshMs = nowMs;
                _ = App.NekoDrop.RefreshSnapshotAsync();
            }
            if (!_isExpanded || _activeTab != ShellIntuitionEngine.TabDrop)
            {
                _globalDragAutoPeeking = true;
                OpenExpandedTab(ShellIntuitionEngine.TabDrop, openedExternally: false, toggleIfAlreadyOpen: false);
            }
        });
    }

    private void OnNekoDropChanged(object? sender, NekoSnapshot snapshot)
    {
        if (!_isExpanded || _activeTab != 5) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isExpanded && _activeTab == 5) ApplyNekoDrop(snapshot);
        });
    }

    private void OnTabStyleChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ApplyTabStylePreferences();
            if (_isExpanded && (_activeTab == 5 || _activeTab == 8))
            {
                ResizeAndPositionIsland();
            }
        });
    }

    private void ApplyTabStylePreferences()
    {
        bool ripple = App.Settings.DropTabStyle == DropTabStyle.MinimalistRipple;
        if (DropAvatarsView is not null) DropAvatarsView.Visibility = ripple ? Visibility.Collapsed : Visibility.Visible;
        if (DropRippleView is not null) DropRippleView.Visibility = ripple ? Visibility.Visible : Visibility.Collapsed;

        bool compactPhone = App.Settings.PhoneTabStyle == PhoneTabStyle.CompactBar;
        if (PhoneLockscreenView is not null) PhoneLockscreenView.Visibility = compactPhone ? Visibility.Collapsed : Visibility.Visible;
        if (PhoneCompactView is not null) PhoneCompactView.Visibility = compactPhone ? Visibility.Visible : Visibility.Collapsed;

        if (_isExpanded && _activeTab == 5)
        {
            ApplyNekoDrop(App.NekoDrop.Current);
        }
        else if (_isExpanded && _activeTab == ShellIntuitionEngine.TabShelf)
        {
            RenderDropShelf();
        }
    }

    private void SetDropStatusText(string text)
    {
        if (DropStatusSubtitle is not null) DropStatusSubtitle.Text = text;
        if (DropRippleStatusText is not null) DropRippleStatusText.Text = text;
        if (ShelfStatusText is not null) ShelfStatusText.Text = text;
    }

    private void ApplyNekoDrop(NekoSnapshot s)
    {
        string status = s.ServiceInstalled && !s.ServiceRunning
            ? "Service stopped"
            : (s.Connected
                ? (s.Devices.Count == 0 ? "Listening nearby" : $"{s.Devices.Count} nearby")
                : (!s.ServiceInstalled ? "NekoDrop offline" : s.StatusText));
        if (!_shelfDragActive) SetDropStatusText(status);

        if (DropStartServiceBtn is not null)
        {
            DropStartServiceBtn.Visibility = s.ServiceInstalled && !s.ServiceRunning
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        UpdateDropSendControls();
        RenderDropPeerAvatars(s);
        RenderDropRadar(s);
    }

    private void UpdateDropSendControls()
    {
        bool hasFiles = _queuedDropFiles.Count > 0;
        if (DropSendBtn is not null)
        {
            DropSendBtn.Background = new SolidColorBrush(
                hasFiles ? Color.FromArgb(255, 245, 247, 250) : Color.FromArgb(26, 255, 255, 255));
            DropSendBtn.BorderBrush = new SolidColorBrush(
                hasFiles ? Colors.Transparent : Color.FromArgb(36, 255, 255, 255));
            DropSendBtn.Opacity = 1.0;
        }
        if (DropSendBtnText is not null)
        {
            DropSendBtnText.Foreground = new SolidColorBrush(
                hasFiles ? Color.FromArgb(255, 10, 12, 16) : Color.FromArgb(255, 132, 142, 160));
        }
        if (DropRippleSendBtn is not null)
        {
            DropRippleSendBtn.Visibility = hasFiles ? Visibility.Visible : Visibility.Collapsed;
        }
        if (DropClearBtn is not null)
        {
            DropClearBtn.Visibility = hasFiles ? Visibility.Visible : Visibility.Collapsed;
        }
        if (DropPromptText is not null)
        {
            DropPromptText.Text = hasFiles
                ? $"{_queuedDropFiles.Count} {(_queuedDropFiles.Count == 1 ? "file" : "files")} ready to AirDrop"
                : "Drop here to AirDrop to nearby devices";
        }
    }

    private async void DropStartService_Click(object sender, RoutedEventArgs e)
    {
        SetDropStatusText("Starting NekoDropService...");
        bool ok = await App.NekoDrop.StartWindowsServiceElevatedAsync();
        if (ok)
        {
            await App.NekoDrop.RefreshSnapshotAsync();
        }
        else
        {
            SetDropStatusText("Could not start service");
        }
    }

    private void DropOpenApp_Click(object sender, RoutedEventArgs e)
    {
        bool ok = App.NekoDrop.TryOpenOrUncloakCompanion();
        if (!ok)
        {
            SetDropStatusText("NekoDrop not installed");
        }
    }

    private static string FormatShortFileSize(string path)
    {
        try
        {
            var info = new System.IO.FileInfo(path);
            if (!info.Exists) return string.Empty;
            double bytes = info.Length;
            if (bytes < 1024) return $"{bytes:0} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
            if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.#} MB";
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GB";
        }
        catch { return string.Empty; }
    }

    private void RenderDropShelf()
    {
        if (DropShelfPanel is null || !_isExpanded || _activeTab != ShellIntuitionEngine.TabShelf) return;
        if (_shelfDragActive) { _shelfRenderPending = true; return; }
        UpdateDropQueueEarBadge();
        _shelfRenderPending = false;
        DisposeShelfChrome();
        DropShelfPanel.Children.Clear();
        UpdateDropSendControls();
        RefreshDropIntegrationsRow();

        if (_queuedDropFiles.Count == 0)
        {
            DropShelfPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
            DropShelfPanel.VerticalAlignment = VerticalAlignment.Center;

            var innerRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            innerRow.Children.Add(new FontIcon
            {
                Glyph = "\uE896",
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 168, 180, 198))
            });
            innerRow.Children.Add(new TextBlock
            {
                Text = "Drop, paste, or click to stash files on Shelf · Screenshots auto-park here",
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 188, 198, 214))
            });

            var dropHost = new Grid { Height = 96, Width = 510 };
            dropHost.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                RadiusX = 12,
                RadiusY = 12,
                Fill = new SolidColorBrush(Color.FromArgb(10, 255, 255, 255)),
                Stroke = new SolidColorBrush(Color.FromArgb(44, 255, 255, 255)),
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 4, 3 }
            });
            dropHost.Children.Add(innerRow);

            var tapZone = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Content = dropHost
            };
            tapZone.Click += DropPickFiles_Click;
            DropShelfPanel.Children.Add(tapZone);
            if (ShelfStatusText is not null) ShelfStatusText.Text = "Screenshots & downloads auto-stash here";
            return;
        }

        DropShelfPanel.HorizontalAlignment = HorizontalAlignment.Left;
        DropShelfPanel.VerticalAlignment = VerticalAlignment.Center;
        if (ShelfStatusText is not null && !_shelfDragActive)
        {
            ShelfStatusText.Text = $"{_queuedDropFiles.Count} {(_queuedDropFiles.Count == 1 ? "item" : "items")} stashed · Drag card out";
        }

        for (int i = 0; i < _queuedDropFiles.Count; i++)
        {
            string path = _queuedDropFiles[i];
            string name = System.IO.Path.GetFileName(path);
            string sizeLabel = FormatShortFileSize(path);
            bool isScreenshot = RecentFileCatcherEngine.IsScreenshotPath(path);
            string capturedPath = path;

            // Generous Obsidian Liquid Glass card (144x104)
            var cardGrid = new Grid { Width = 144, Height = 104 };
            cardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(54) });
            cardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // Preview area (crisp thumbnail for images or FileBadgeService icon incl. red PDF badge)
            var previewHost = new Grid
            {
                Background = new SolidColorBrush(Color.FromArgb(14, 255, 255, 255)),
                CornerRadius = new CornerRadius(10, 10, 4, 4),
                Margin = new Thickness(4, 4, 4, 0)
            };
            ToolTipService.SetToolTip(previewHost, "Drag to any Windows app (Shift to move)");

            var badgeSpec = FileBadgeRules.Resolve(path);
            bool loadedThumb = false;
            if (badgeSpec.Kind == FileBadgeKind.Image && File.Exists(path))
            {
                try
                {
                    var bmp = new BitmapImage
                    {
                        DecodePixelWidth = 128,
                        UriSource = new Uri(System.IO.Path.GetFullPath(path))
                    };
                    var img = new Image
                    {
                        Source = bmp,
                        Stretch = Stretch.UniformToFill,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    previewHost.Children.Add(new Border
                    {
                        CornerRadius = new CornerRadius(9, 9, 4, 4),
                        Child = img
                    });
                    loadedThumb = true;
                }
                catch { loadedThumb = false; }
            }

            if (!loadedThumb)
            {
                var fileIcon = _fileBadges.Create(path);
                fileIcon.HorizontalAlignment = HorizontalAlignment.Center;
                fileIcon.VerticalAlignment = VerticalAlignment.Center;
                fileIcon.RenderTransformOrigin = new global::Windows.Foundation.Point(0.5, 0.5);
                fileIcon.RenderTransform = new ScaleTransform { ScaleX = 1.25, ScaleY = 1.25 };
                previewHost.Children.Add(fileIcon);
            }

            // Hover micro-actions pill (Quick Look, Trash, Remove)
            var microBar = new Border
            {
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(Color.FromArgb(204, 12, 15, 22)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(3, 2, 3, 2),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 4, 0),
                Opacity = 0.0
            };
            var microStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };

            var quickLookBtn = new Button
            {
                Width = 20, Height = 20, Padding = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
                Content = new FontIcon { Glyph = "\uE890", FontSize = 9.5, Foreground = new SolidColorBrush(Color.FromArgb(255, 226, 232, 240)) }
            };
            ToolTipService.SetToolTip(quickLookBtn, "Quick Look / Open");
            quickLookBtn.Click += (_, _) =>
            {
                try
                {
                    if (!ShelfFileExists(capturedPath)) { ReportMissingShelfFile(capturedPath); return; }
                    using var pOpen = Process.Start(new ProcessStartInfo(capturedPath) { UseShellExecute = true });
                }
                catch { SetDropStatusText("Could not preview this file"); }
            };
            microStack.Children.Add(quickLookBtn);

            var trashBtn = new Button
            {
                Width = 20, Height = 20, Padding = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 9.5, Foreground = new SolidColorBrush(Color.FromArgb(255, 248, 113, 113)) }
            };
            ToolTipService.SetToolTip(trashBtn, isScreenshot ? "Recycle screenshot" : "Move to Recycle Bin");
            trashBtn.Click += (_, _) =>
            {
                bool deleted = App.RecentFileCatcher.QuickDeleteScreenshot(capturedPath, out string msg);
                if (deleted)
                {
                    _queuedDropFiles.Remove(capturedPath);
                    RenderDropShelf();
                }
                ShowTransientToast(deleted ? "Moved to Recycle Bin" : "Trash", msg, string.Empty);
            };
            microStack.Children.Add(trashBtn);

            var removeBtn = new Button
            {
                Width = 20, Height = 20, Padding = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
                Content = new FontIcon { Glyph = "\uE711", FontSize = 8.5, Foreground = new SolidColorBrush(Color.FromArgb(255, 180, 190, 206)) }
            };
            ToolTipService.SetToolTip(removeBtn, "Remove from Shelf");
            removeBtn.Click += (_, _) =>
            {
                _queuedDropFiles.Remove(capturedPath);
                RenderDropShelf();
            };
            microStack.Children.Add(removeBtn);

            microBar.Child = microStack;
            previewHost.Children.Add(microBar);
            Grid.SetRow(previewHost, 0);

            // Metadata footer (readable filename + size; WinUI drag host)
            var metaStack = new StackPanel
            {
                Spacing = 1,
                Padding = new Thickness(8, 3, 8, 4),
                VerticalAlignment = VerticalAlignment.Center
            };
            var nameText = new TextBlock
            {
                Text = !ShelfFileExists(path) && badgeSpec.Kind != FileBadgeKind.Link ? name + " (missing)" : name,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 241, 245, 249)),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTipService.SetToolTip(nameText, $"Drag or click to reveal {path}");
            nameText.Tapped += (_, _) =>
            {
                try
                {
                    if (!ShelfFileExists(capturedPath)) { ReportMissingShelfFile(capturedPath); return; }
                    string full = System.IO.Path.GetFullPath(capturedPath);
                    var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                    psi.ArgumentList.Add($"/select,{full}");
                    using var launched = Process.Start(psi);
                }
                catch { SetDropStatusText("Could not reveal this file"); }
            };
            var sizeTb = new TextBlock
            {
                Text = string.IsNullOrEmpty(sizeLabel) ? badgeSpec.Label : sizeLabel,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 9.5,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 148, 163, 184)),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            metaStack.Children.Add(nameText);
            metaStack.Children.Add(sizeTb);

            var nameDragHost = new Border { Background = new SolidColorBrush(Colors.Transparent), CanDrag = true, Child = metaStack };
            Grid.SetRow(nameDragHost, 1);

            cardGrid.Children.Add(previewHost);
            cardGrid.Children.Add(nameDragHost);

            var sheenHost = new Grid { IsHitTestVisible = false };
            var cardContent = new Grid();
            cardContent.Children.Add(cardGrid);
            cardContent.Children.Add(sheenHost);

            var cardBorder = new Border
            {
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(34, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = cardContent
            };
            var chrome = GlassChromeHelper.Attach(null, cardBorder, sheenHost,
                isLightTheme: DisplayMotionHelper.ResolveEffectiveTheme(App.Settings.CurrentPreset) == ElementTheme.Light,
                lightweightMode: App.GamingMode.IsActive || DisplayMotionHelper.IsReducedMotionEnabled());
            _shelfChrome.Add(chrome);

            void Motion(float scale, float lift)
            {
                bool instant = App.GamingMode.IsActive || DisplayMotionHelper.IsReducedMotionEnabled();
                if (instant)
                {
                    ElementCompositionPreview.SetIsTranslationEnabled(cardBorder, true);
                    var visual = ElementCompositionPreview.GetElementVisual(cardBorder);
                    visual.StopAnimation("Translation");
                    visual.Properties.InsertVector3("Translation", Vector3.Zero);
                    visual.StopAnimation("Scale");
                    visual.Scale = Vector3.One;
                    return;
                }
                MotionKit.AnimateSpringScale(cardBorder, new Vector3(scale, scale, 1), useMicroPress: true);
                MotionKit.AnimateSpringTranslation(cardBorder, new Vector3(0, lift, 0));
            }

            cardBorder.PointerEntered += (_, _) =>
            {
                chrome.UpdateState(DisplayMotionHelper.ResolveEffectiveTheme(App.Settings.CurrentPreset) == ElementTheme.Light,
                    App.GamingMode.IsActive || DisplayMotionHelper.IsReducedMotionEnabled());
                microBar.Opacity = 1.0;
                if (!_shelfDragActive) Motion(1.02f, -2f);
            };
            cardBorder.PointerExited += (_, _) =>
            {
                microBar.Opacity = 0.0;
                if (!_shelfDragActive) Motion(1f, 0f);
            };

            // Native CF_HDROP OLE drag armed from the preview zone
            uint? nativePointer = null;
            global::Windows.Foundation.Point nativeStart = default;
            previewHost.PointerPressed += (_, e) =>
            {
                var point = e.GetCurrentPoint(previewHost);
                if (_shelfDragActive || point.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse ||
                    !point.Properties.IsLeftButtonPressed) return;
                if (!ShelfFileExists(capturedPath)) { ReportMissingShelfFile(capturedPath); e.Handled = true; return; }
                if (previewHost.CapturePointer(e.Pointer))
                {
                    nativePointer = e.Pointer.PointerId;
                    nativeStart = point.Position;
                    Motion(.97f, 0f);
                    e.Handled = true;
                }
            };
            previewHost.PointerMoved += (_, e) =>
            {
                if (nativePointer != e.Pointer.PointerId) return;
                e.Handled = true;
                var pt = e.GetCurrentPoint(previewHost);
                if (!pt.Properties.IsLeftButtonPressed) { nativePointer = null; previewHost.ReleasePointerCapture(e.Pointer); Motion(1f, 0f); return; }
                if (Math.Abs(pt.Position.X - nativeStart.X) < 5 && Math.Abs(pt.Position.Y - nativeStart.Y) < 5) return;
                nativePointer = null;
                BeginShelfDrag();
                Motion(1.03f, -2f);
                previewHost.ReleasePointerCapture(e.Pointer);
                if (!DispatcherQueue.TryEnqueue(() =>
                {
                    DataPackageOperation result = DataPackageOperation.None;
                    try
                    {
                        if (_closed || (GetAsyncKeyState(0x01) & 0x8000) == 0) return;
                        if (!ShelfFileExists(capturedPath)) { ReportMissingShelfFile(capturedPath); return; }
                        bool move = !isScreenshot && (GetAsyncKeyState(0x10) & 0x8000) != 0;
                        result = ShellFileDrag.Start(capturedPath, move);
                    }
                    catch (Exception ex)
                    {
                        Win32InteropHelper.Log($"Native shelf drag failed: {ex.Message}");
                        SetDropStatusText("Windows drag unavailable — drag the filename instead");
                    }
                    finally { Motion(1f, 0f); FinishShelfDrag(capturedPath, isScreenshot, result); }
                }))
                { Motion(1f, 0f); FinishShelfDrag(capturedPath, isScreenshot, DataPackageOperation.None); }
            };
            previewHost.PointerReleased += (_, e) =>
            {
                if (nativePointer != e.Pointer.PointerId) return;
                nativePointer = null;
                previewHost.ReleasePointerCapture(e.Pointer);
                Motion(1f, 0f);
                e.Handled = true;
            };
            previewHost.PointerCaptureLost += (_, _) =>
            {
                nativePointer = null;
                if (!_shelfDragActive) Motion(1f, 0f);
            };
            previewHost.PointerCanceled += (_, _) => { nativePointer = null; if (!_shelfDragActive) Motion(1f, 0f); };

            bool winUiOwnsDrag = false;
            nameDragHost.PointerPressed += (_, _) => { if (!_shelfDragActive) Motion(.97f, 0f); };
            nameDragHost.PointerReleased += (_, _) => { if (!_shelfDragActive) Motion(1f, 0f); };
            nameDragHost.PointerCaptureLost += (_, _) => { if (!_shelfDragActive) Motion(1f, 0f); };
            nameDragHost.DragStarting += async (_, args) =>
            {
                if (_shelfDragActive || nativePointer.HasValue) { args.Cancel = true; return; }
                if (!ShelfFileExists(capturedPath)) { args.Cancel = true; ReportMissingShelfFile(capturedPath); return; }
                BeginShelfDrag();
                winUiOwnsDrag = true;
                Motion(1.03f, -2f);
                var deferral = args.GetDeferral();
                try
                {
                    IStorageItem item = Directory.Exists(capturedPath)
                        ? await StorageFolder.GetFolderFromPathAsync(capturedPath)
                        : await StorageFile.GetFileFromPathAsync(capturedPath);
                    args.Data.SetStorageItems(new[] { item }, readOnly: isScreenshot);
                    args.AllowedOperations = isScreenshot ? DataPackageOperation.Copy : DataPackageOperation.Copy | DataPackageOperation.Move;
                    args.Data.RequestedOperation = DataPackageOperation.Copy;
                    try { args.DragUI.SetContentFromDataPackage(); } catch { }
                }
                catch
                {
                    args.Cancel = true;
                    winUiOwnsDrag = false;
                    ReportMissingShelfFile(capturedPath);
                    Motion(1f, 0f);
                    FinishShelfDrag(capturedPath, isScreenshot, DataPackageOperation.None);
                }
                finally { deferral.Complete(); }
            };
            nameDragHost.DropCompleted += (_, args) =>
            {
                if (!winUiOwnsDrag) return;
                winUiOwnsDrag = false;
                Motion(1f, 0f);
                if (_shelfDragActive) FinishShelfDrag(capturedPath, isScreenshot, args.DropResult);
            };
            DropShelfPanel.Children.Add(cardBorder);
        }
    }

    private void DisposeShelfChrome()
    {
        foreach (var chrome in _shelfChrome) chrome.Dispose();
        _shelfChrome.Clear();
    }

    private static bool ShelfFileExists(string path) => File.Exists(path) || Directory.Exists(path);

    private void ReportMissingShelfFile(string path) =>
        SetDropStatusText($"File missing: {System.IO.Path.GetFileName(path)}");

    private void BeginShelfDrag()
    {
        _shelfDragActive = true;
        _collapseDelayTimer.Stop();
        SetDropStatusText("Drag to an app • Esc to cancel");
    }

    private void FinishShelfDrag(string path, bool screenshot, DataPackageOperation result)
    {
        _shelfDragActive = false;
        if (_closed) return;
        bool copied = (result & DataPackageOperation.Copy) != 0;
        bool moved = (result & DataPackageOperation.Move) != 0;
        if (moved && !ShelfFileExists(path))
        {
            _queuedDropFiles.Remove(path);
            _shelfRenderPending = true;
        }
        if (copied || moved)
        {
            SetDropStatusText("File dropped");
            _caughtFilePeekTimer.Stop();
            _postDragCollapseTimer.Stop();
            _postDragCollapseTimer.Start();
        }
        else if (DropStatusSubtitle?.Text == "Drag to an app • Esc to cancel") SetDropStatusText("Drag cancelled");
        if (screenshot && copied && File.Exists(path))
        {
            App.RecentFileCatcher.TrackScreenshot(path);
            if (App.RecentFileCatcher.AutoDeleteUsedScreenshots)
            {
                // Keep the original delay for asynchronous browser/chat uploads. A cancelled or
                // self-drop never enters this path, and a move never tries to delete the source.
                var screenshotInfo = new FileInfo(path);
                long originalSize;
                DateTime originalWrite;
                try { originalSize = screenshotInfo.Length; originalWrite = screenshotInfo.LastWriteTimeUtc; }
                catch { originalSize = -1; originalWrite = default; }
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2500);
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_closed || _shelfDragActive || !App.RecentFileCatcher.AutoDeleteUsedScreenshots) return;
                        try
                        {
                            var current = new FileInfo(path);
                            if (!current.Exists || current.Length != originalSize || current.LastWriteTimeUtc != originalWrite) return;
                        }
                        catch { return; }
                        if (App.RecentFileCatcher.QuickDeleteScreenshot(path, out string msg))
                        {
                            _queuedDropFiles.Remove(path);
                            RenderDropShelf();
                            ShowTransientToast("Auto-Deleted Screenshot", msg, string.Empty);
                        }
                    });
                });
            }
            else ShowTransientToast("Screenshot Used", System.IO.Path.GetFileName(path), "Click Trash in Drop or run Quick-Delete");
        }
        if (_shelfRenderPending) RenderDropShelf();
        if (!_openedExternally && !IsInteractingWithExpandedNotch()) _collapseDelayTimer.Start();
    }

    private void RenderDropPeerAvatars(NekoSnapshot s)
    {
        if (DropPeerAvatarsPanel is null) return;
        DropPeerAvatarsPanel.Children.Clear();

        if (s.Devices.Count == 0)
        {
            var emptyCircle = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(20),
                Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(34, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new FontIcon
                {
                    Glyph = "\uE701",
                    FontSize = 15,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 180, 190, 204)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };

            var stack = new StackPanel { Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(emptyCircle);
            stack.Children.Add(new TextBlock
            {
                Text = s.Connected ? "No devices" : "Nearby",
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 136, 146, 164)),
                HorizontalAlignment = HorizontalAlignment.Center
            });

            var tap = new Button
            {
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2),
                Content = stack
            };
            tap.Click += DropRefresh_Click;
            DropPeerAvatarsPanel.Children.Add(tap);
            return;
        }

        int count = Math.Min(s.Devices.Count, 3);
        for (int i = 0; i < count; i++)
        {
            var peer = s.Devices[i];
            string glyph = peer.Name.Contains("Mac", StringComparison.OrdinalIgnoreCase)
                ? "\uE7F8"
                : "\uE8EA";

            var avatarCircle = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(20),
                Background = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new FontIcon
                {
                    Glyph = glyph,
                    FontSize = 15,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 236, 241, 248)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };

            var stack = new StackPanel { Spacing = 5, Width = 58, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(avatarCircle);
            stack.Children.Add(new TextBlock
            {
                Text = peer.Name,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 203, 213, 225)),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var peerBtn = new Button
            {
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Content = stack
            };
            var captured = peer;
            peerBtn.Click += async (_, _) => await SendQueuedFilesToPeerAsync(captured.Id);
            DropPeerAvatarsPanel.Children.Add(peerBtn);
        }
    }

    private void RenderDropRadar(NekoSnapshot s)
    {
        if (RadarCanvas is null) return;
        RadarCanvas.Children.Clear();

        double cx = 110.0;
        double cy = 56.0;

        // 4 ultra-delicate borderless white-hairline concentric rings (zero crosshairs, zero boxes)
        (double rad, byte alpha)[] rings =
        [
            (15.0, 56),
            (28.0, 36),
            (42.0, 22),
            (55.0, 12)
        ];

        foreach (var (rad, alpha) in rings)
        {
            var ring = new Ellipse
            {
                Width = rad * 2,
                Height = rad * 2,
                Stroke = new SolidColorBrush(Color.FromArgb(alpha, 255, 255, 255)),
                StrokeThickness = 1
            };
            Canvas.SetLeft(ring, cx - rad);
            Canvas.SetTop(ring, cy - rad);
            RadarCanvas.Children.Add(ring);
        }

        // Soft white glowing center dot
        var halo = new Ellipse
        {
            Width = 18,
            Height = 18,
            Fill = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255))
        };
        Canvas.SetLeft(halo, cx - 9);
        Canvas.SetTop(halo, cy - 9);
        RadarCanvas.Children.Add(halo);

        var centerDot = new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250))
        };
        Canvas.SetLeft(centerDot, cx - 4);
        Canvas.SetTop(centerDot, cy - 4);
        RadarCanvas.Children.Add(centerDot);

        int count = Math.Min(s.Devices.Count, 4);
        for (int i = 0; i < count; i++)
        {
            var peer = s.Devices[i];
            double angle = Math.PI * (0.18 + 0.64 * ((i + 0.5) / Math.Max(1, count)));
            double dist = 38.0 + (i % 2) * 14.0;
            double px = cx + dist * Math.Cos(angle - Math.PI * 0.5);
            double py = cy - dist * Math.Sin(angle);

            var pillContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            pillContent.Children.Add(new FontIcon
            {
                Glyph = peer.Name.Contains("Mac", StringComparison.OrdinalIgnoreCase) ? "\uE7F8" : "\uE8EA",
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 203, 213, 225))
            });
            pillContent.Children.Add(new TextBlock
            {
                Text = peer.Name,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 241, 245, 249)),
                MaxWidth = 82,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var pBtn = new Button
            {
                Content = pillContent,
                Padding = new Thickness(8, 3, 9, 3),
                CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(Color.FromArgb(228, 26, 30, 38)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(44, 255, 255, 255)),
                BorderThickness = new Thickness(1)
            };
            var captured = peer;
            pBtn.Click += async (_, _) => await SendQueuedFilesToPeerAsync(captured.Id);
            Canvas.SetLeft(pBtn, Math.Clamp(px - 36, 4, 130));
            Canvas.SetTop(pBtn, Math.Clamp(py - 12, 4, 84));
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
            if (!await App.NekoDrop.SendFilesAsync(peerId, _queuedDropFiles.ToArray()))
                ShowTransientToast("NekoDrop", "Send failed", "Files retained. Check the companion and try again.");
        }
    }

    private void ApplyDragHighlight(bool active)
    {
        if (NotchOutlinePath is null) return;
        if (active)
        {
            NotchOutlinePath.Stroke = new SolidColorBrush(Color.FromArgb(204, 240, 246, 255));
            NotchOutlinePath.StrokeThickness = 1.5;
            if (NotchHost is not null)
            {
                var center = new Vector3((float)Math.Max(1.0, NotchHost.ActualWidth * 0.5), 0f, 0f);
                MotionKit.AnimateSpringScale(NotchHost, new Vector3(1.025f, 1.025f, 1f), center, useIslandExpand: true);
            }
        }
        else
        {
            if (NotchHost is not null)
            {
                var center = new Vector3((float)Math.Max(1.0, NotchHost.ActualWidth * 0.5), 0f, 0f);
                MotionKit.AnimateSpringScale(NotchHost, Vector3.One, center);
            }
            NotchOutlinePath.StrokeThickness = 0.75;
            ApplyNotchSurfaceVisual();
        }
    }

    private void DropZone_DragOver(object sender, DragEventArgs e)
    {
        if (_shelfDragActive) { e.AcceptedOperation = DataPackageOperation.None; e.Handled = true; return; }
        _isOsDragOver = true;
        e.AcceptedOperation = DataPackageOperation.Copy;
        ApplyDragHighlight(true);
        if (!_isExpanded || (_activeTab != ShellIntuitionEngine.TabDrop && _activeTab != ShellIntuitionEngine.TabShelf))
        {
            OpenExpandedTab(ShellIntuitionEngine.TabDrop, openedExternally: false, toggleIfAlreadyOpen: false);
        }
    }

    private void HoldOnShelf_DragOver(object sender, DragEventArgs e)
    {
        if (_shelfDragActive) { e.AcceptedOperation = DataPackageOperation.None; e.Handled = true; return; }
        _isOsDragOver = true;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.Handled = true;
    }

    private async void HoldOnShelf_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        _isOsDragOver = false;
        ApplyDragHighlight(false);
        if (_shelfDragActive) { e.AcceptedOperation = DataPackageOperation.None; return; }
        bool changed = await IngestDroppedItemsAsync(e.DataView);
        if (changed)
        {
            _lastCaughtFileUtc = DateTimeOffset.UtcNow;
            UpdateDropQueueEarBadge();
            OpenExpandedTab(ShellIntuitionEngine.TabShelf, openedExternally: true, toggleIfAlreadyOpen: false);
            RenderDropShelf();
        }
    }

    private void HoldOnShelf_Click(object sender, RoutedEventArgs e)
    {
        OpenExpandedTab(ShellIntuitionEngine.TabShelf, openedExternally: true, toggleIfAlreadyOpen: false);
    }

    private void ShelfToDrop_Click(object sender, RoutedEventArgs e)
    {
        OpenExpandedTab(ShellIntuitionEngine.TabDrop, openedExternally: true, toggleIfAlreadyOpen: false);
    }

    private void DropZone_DragLeave(object sender, DragEventArgs e)
    {
        _isOsDragOver = false;
        ApplyDragHighlight(false);
    }

    private async Task<bool> IngestDroppedItemsAsync(DataPackageView dataView)
    {
        bool changed = false;
        if (dataView.Contains(StandardDataFormats.StorageItems))
        {
            var items = await dataView.GetStorageItemsAsync();
            foreach (var item in items)
            {
                if ((item is StorageFile or StorageFolder) && !string.IsNullOrWhiteSpace(item.Path) && !_queuedDropFiles.Contains(item.Path))
                {
                    _queuedDropFiles.Add(item.Path);
                    changed = true;
                }
            }
        }
        else if (dataView.Contains(StandardDataFormats.Bitmap))
        {
            try
            {
                var bmpRef = await dataView.GetBitmapAsync();
                using var src = await bmpRef.OpenReadAsync();
                if (src.Size > 0 && src.Size <= 10 * 1024 * 1024)
                {
                    string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NectarDropShelf");
                    Directory.CreateDirectory(tempDir);
                    string outPath = System.IO.Path.Combine(tempDir, $"drop-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
                    using var dst = File.Create(outPath);
                    using var netSrc = src.AsStreamForRead();
                    await netSrc.CopyToAsync(dst);
                    _queuedDropFiles.Add(outPath);
                    changed = true;
                }
            }
            catch { }
        }
        else if (dataView.Contains(StandardDataFormats.WebLink))
        {
            try
            {
                var uri = await dataView.GetWebLinkAsync();
                if (uri is not null && !_queuedDropFiles.Contains(uri.ToString()))
                {
                    _queuedDropFiles.Add(uri.ToString());
                    changed = true;
                }
            }
            catch { }
        }
        return changed;
    }

    private async void DropZone_Drop(object sender, DragEventArgs e)
    {
        _isOsDragOver = false;
        ApplyDragHighlight(false);
        if (_shelfDragActive) { e.AcceptedOperation = DataPackageOperation.None; e.Handled = true; return; }
        bool changed = await IngestDroppedItemsAsync(e.DataView);
        if (changed)
        {
            _lastCaughtFileUtc = DateTimeOffset.UtcNow;
            UpdateDropQueueEarBadge();
            UpdateDropSendControls();
            if (_activeTab == ShellIntuitionEngine.TabShelf)
            {
                RenderDropShelf();
            }
            else
            {
                ApplyNekoDrop(App.NekoDrop.Current);
            }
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
    private void DropPaste_Click(object sender, RoutedEventArgs e) => _ = PasteToDropShelfAsync();

    private async void DropSend_Click(object sender, RoutedEventArgs e)
    {
        if (_queuedDropFiles.Count == 0) return;
        SetDropStatusText($"Sending {_queuedDropFiles.Count} item(s)...");
        var (ok, status) = await App.NekoDrop.SendStagedFilesAsync(_queuedDropFiles.ToList());
        SetDropStatusText(status);
        if (ok && DropSendBtn is not null)
        {
            ToolTipService.SetToolTip(DropSendBtn, status);
        }
    }

    private async Task PasteToDropShelfAsync()
    {
        try
        {
            var data = Clipboard.GetContent();
            if (data is null) return;

            int added = 0;
            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NectarDrop");

            if (data.Contains(StandardDataFormats.StorageItems))
            {
                var items = await data.GetStorageItemsAsync();
                foreach (var item in items)
                {
                    if (!string.IsNullOrWhiteSpace(item.Path) && !_queuedDropFiles.Contains(item.Path))
                    {
                        _queuedDropFiles.Add(item.Path);
                        added++;
                    }
                }
            }
            else if (data.Contains(StandardDataFormats.Bitmap))
            {
                Directory.CreateDirectory(tempDir);
                var bmpRef = await data.GetBitmapAsync();
                using var stream = await bmpRef.OpenReadAsync();
                var decoder = await global::Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
                var pixels = await decoder.GetPixelDataAsync();
                string pngPath = System.IO.Path.Combine(tempDir, $"clip_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
                using (var fs = File.Create(pngPath))
                using (var ras = fs.AsRandomAccessStream())
                {
                    var encoder = await global::Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                        global::Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, ras);
                    encoder.SetPixelData(
                        decoder.BitmapPixelFormat,
                        decoder.BitmapAlphaMode,
                        decoder.PixelWidth,
                        decoder.PixelHeight,
                        decoder.DpiX,
                        decoder.DpiY,
                        pixels.DetachPixelData());
                    await encoder.FlushAsync();
                }
                _queuedDropFiles.Add(pngPath);
                added++;
            }
            else if (data.Contains(StandardDataFormats.WebLink))
            {
                Directory.CreateDirectory(tempDir);
                var uri = await data.GetWebLinkAsync();
                string urlPath = System.IO.Path.Combine(tempDir, $"link_{DateTime.Now:yyyyMMdd_HHmmss_fff}.url");
                await File.WriteAllTextAsync(urlPath, $"[InternetShortcut]{Environment.NewLine}URL={uri}{Environment.NewLine}");
                _queuedDropFiles.Add(urlPath);
                added++;
            }
            else if (data.Contains(StandardDataFormats.Text))
            {
                string txt = (await data.GetTextAsync()) ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(txt))
                {
                    Directory.CreateDirectory(tempDir);
                    bool isUrl = Uri.TryCreate(txt.Trim(), UriKind.Absolute, out var u) &&
                                 (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
                    string outPath = isUrl
                        ? System.IO.Path.Combine(tempDir, $"link_{DateTime.Now:yyyyMMdd_HHmmss_fff}.url")
                        : System.IO.Path.Combine(tempDir, $"note_{DateTime.Now:yyyyMMdd_HHmmss_fff}.txt");
                    string payload = isUrl ? $"[InternetShortcut]{Environment.NewLine}URL={txt.Trim()}{Environment.NewLine}" : txt;
                    await File.WriteAllTextAsync(outPath, payload);
                    _queuedDropFiles.Add(outPath);
                    added++;
                }
            }

            if (added > 0)
            {
                RenderDropShelf();
                SetDropStatusText($"Staged {added} pasted item(s)");
            }
            else
            {
                SetDropStatusText("Clipboard has no file, image, or text");
            }
        }
        catch (Exception ex)
        {
            SetDropStatusText("Could not paste clipboard item");
            Win32InteropHelper.Log($"PasteToDropShelfAsync error: {ex.Message}");
        }
    }

    // === GLASS PRESETS & GAMING MODE ===
    private void OnPresetChanged(object? sender, GlassPresetSpec spec)
    {
        DispatcherQueue.TryEnqueue(() => ApplyGlassPreset(spec));
    }

    private void ApplyGlassPreset(GlassPresetSpec spec)
    {
        ApplyNotchSurfaceVisual();
        if (_acrylicController is not null)
        {
            DisplayMotionHelper.ApplyLiquidGlassMaterial(
                _acrylicController,
                _backdropConfig,
                spec,
                useDockSurface: false,
                lightweightMode: App.GamingMode.IsActive || App.StreamingMode.IsActive);
        }
    }

    private void ApplyNotchSurfaceVisual()
    {
        if (NotchOutlinePath is null) return;
        var spec = App.Settings.CurrentPreset;
        bool isLight = DisplayMotionHelper.ResolveEffectiveTheme(spec) == ElementTheme.Light;
        bool lightweight = App.GamingMode.IsActive || App.StreamingMode.IsActive;
        _glassChrome?.UpdateState(isLight, lightweight);

        if (!_isExpanded && !_showingBanner && !_showingHud)
        {
            NotchOutlinePath.Fill = MatteIdleFillBrush;
            NotchOutlinePath.Stroke = _hoverPeekActive
                ? GlassChromeHelper.CreateSpecularRimBrush(isLight)
                : MatteIdleStrokeBrush;
            NotchOutlinePath.StrokeThickness = _hoverPeekActive ? 1.0 : 0.75;
        }
        else
        {
            NotchOutlinePath.Fill = new SolidColorBrush(spec.NotchSurfaceFill);
            NotchOutlinePath.Stroke = GlassChromeHelper.CreateSpecularRimBrush(isLight);
            NotchOutlinePath.StrokeThickness = 1.0;
        }
    }

    private void OnGamingModeChanged(object? sender, bool active)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateGamingModeVisual();
            if (_phoneBadgeVisible) UpdatePhoneContinuity();
            ApplyGlassPreset(App.Settings.CurrentPreset);
            if (active)
            {
                _hoverExpandTimer.Stop();
                _sideEdges.Reset();
                _topEdgeEnterTick = 0;
                if (_edgePollTimer.IsEnabled) _edgePollTimer.Stop();
                _pendingBlueBubblesBanners.Clear();
                _overflowBlueBubblesCount = 0;
                DismissEphemeralOverlays();
                if (_mediaTickTimer.IsEnabled) _mediaTickTimer.Stop();
            }
            else
            {
                if (!_edgePollTimer.IsEnabled) _edgePollTimer.Start();
                UpdateMediaTimer();
            }
            UpdateRetractedState();
        });
    }

    private void UpdateGamingModeVisual()
    {
        if (CtrlGamingBtn is null) return;
        CtrlGamingBtn.Background = SquircleBrush(App.GamingMode.IsActive);
    }

    private void CtrlGaming_Click(object sender, RoutedEventArgs e)
    {
        App.GamingMode.ManualOverride = !App.GamingMode.ManualOverride;
        App.Settings.SaveToDisk();
        UpdateGamingModeVisual();
        PopulateControlsWave2Strip();
    }

    // === POWER QUICK ACTIONS (1-click inline confirmation guard for Restart/Shutdown) ===
    private void PowerLock_Click(object sender, RoutedEventArgs e) => _ = Win32InteropHelper.LockWorkStation();
    private void PowerSleep_Click(object sender, RoutedEventArgs e) => _ = Win32InteropHelper.SetSuspendState(false, false, false);

    private void PowerRestart_Click(object sender, RoutedEventArgs e)
    {
        var now = DateTimeOffset.UtcNow;
        if (now <= _restartConfirmUntil)
        {
            _restartConfirmUntil = DateTimeOffset.MinValue;
            if (PowerRestartItem is not null) PowerRestartItem.Text = "Restart";
            try { Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 0") { CreateNoWindow = true, UseShellExecute = false }); } catch { }
        }
        else
        {
            _restartConfirmUntil = now.AddSeconds(6);
            if (PowerRestartItem is not null) PowerRestartItem.Text = "Click again to Restart";
        }
    }

    private void PowerShutdown_Click(object sender, RoutedEventArgs e)
    {
        var now = DateTimeOffset.UtcNow;
        if (now <= _shutdownConfirmUntil)
        {
            _shutdownConfirmUntil = DateTimeOffset.MinValue;
            if (PowerShutdownItem is not null) PowerShutdownItem.Text = "Shut down";
            try { Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false }); } catch { }
        }
        else
        {
            _shutdownConfirmUntil = now.AddSeconds(6);
            if (PowerShutdownItem is not null) PowerShutdownItem.Text = "Click again to Shut down";
        }
    }

    // === EPHEMERAL HARDWARE HUD & LIVE TOAST BANNER ===
    private void OnHardwareHudEvent(object? sender, HudEvent ev)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isExpanded || App.GamingMode.IsActive) return;
            EnsureNotchVisible();
            _showingBanner = false;
            _bannerDismissTimer.Stop();
            NotificationBannerView.Visibility = Visibility.Collapsed;

            _showingHud = true;
            bool isLockKey = ev.Title is "Caps Lock" or "Num Lock";
            bool isOn = ev.Subtitle.Equals("ON", StringComparison.OrdinalIgnoreCase);

            if (isLockKey)
            {
                _hudTargetWidthDip = 192.0;
                HudKeycapBadge.Visibility = Visibility.Visible;
                HudIconBadge.Visibility = Visibility.Collapsed;
                HudKeycapGlyph.Text = ev.Title == "Caps Lock" ? "\u21EA" : "#";

                if (isOn)
                {
                    HudKeycapBadge.Background = new SolidColorBrush(Color.FromArgb(40, 245, 158, 11));
                    HudKeycapBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(204, 245, 158, 11));
                    HudKeycapGlyph.Foreground = new SolidColorBrush(Color.FromArgb(255, 252, 211, 77));
                    HudStatusPill.Background = new SolidColorBrush(Color.FromArgb(255, 245, 158, 11));
                    HudSubtitleText.Foreground = DarkInkBrush;
                }
                else
                {
                    HudKeycapBadge.Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255));
                    HudKeycapBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255));
                    HudKeycapGlyph.Foreground = new SolidColorBrush(Color.FromArgb(255, 148, 163, 184));
                    HudStatusPill.Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));
                    HudSubtitleText.Foreground = new SolidColorBrush(Color.FromArgb(255, 148, 163, 184));
                }
            }
            else
            {
                _hudTargetWidthDip = Math.Clamp(136.0 + ev.Title.Length * 6.5 + ev.Subtitle.Length * 5.5, 196.0, 260.0);
                HudKeycapBadge.Visibility = Visibility.Collapsed;
                HudIconBadge.Visibility = Visibility.Visible;
                HudGlyph.Glyph = ev.Glyph;
                HudGlyph.Foreground = new SolidColorBrush(ev.AccentColor);

                bool isConnected = !ev.Subtitle.Contains("Disconnected", StringComparison.OrdinalIgnoreCase);
                bool hasPct = ev.Subtitle.Contains('%');
                Color pillBg = hasPct
                    ? Color.FromArgb(255, 52, 211, 153)
                    : (isConnected ? Color.FromArgb(220, 226, 232, 240) : Color.FromArgb(30, 255, 255, 255));
                HudStatusPill.Background = new SolidColorBrush(pillBg);
                HudSubtitleText.Foreground = isConnected ? DarkInkBrush : new SolidColorBrush(Color.FromArgb(255, 148, 163, 184));
            }

            HudTitleText.Text = ev.Title;
            HudSubtitleText.Text = ev.Subtitle;

            CollapsedView.Visibility = Visibility.Collapsed;
            HardwareHudView.Visibility = Visibility.Visible;
            ApplyNotchSurfaceVisual();
            ResizeAndPositionIsland();

            _hudDismissTimer.Stop();
            _hudDismissTimer.Start();
        });
    }

    private static string ShortGlassLabel(GlassPresetId id) => id switch
    {
        GlassPresetId.DeepObsidian => "Obsidian",
        GlassPresetId.FrostedGlass => "Frosted",
        GlassPresetId.Daylight => "Daylight",
        _ => "Frosted"
    };

    private void CtrlQuickMore_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };

        // Fan Profile submenu
        var fanProfiles = App.Telemetry.FanProfiles.Count > 0
            ? App.Telemetry.FanProfiles
            : new[] { "Quiet", "Balanced", "Performance" };
        if (_fanCycleIndex >= fanProfiles.Count) _fanCycleIndex = 0;
        var fanSub = new MenuFlyoutSubItem { Text = $"Fan: {fanProfiles[_fanCycleIndex]}", Icon = new FontIcon { Glyph = "\uE9CA" } };
        for (int i = 0; i < fanProfiles.Count; i++)
        {
            int idx = i;
            string mode = fanProfiles[i];
            var item = new ToggleMenuFlyoutItem { Text = mode, IsChecked = idx == _fanCycleIndex };
            item.Click += async (_, _) =>
            {
                _fanCycleIndex = idx;
                await App.Telemetry.ApplyFanProfileAsync(mode);
            };
            fanSub.Items.Add(item);
        }
        flyout.Items.Add(fanSub);

        // Keep Awake (Caffeine) submenu
        string awakeStatus = App.KeepAwake.IsActive
            ? (App.KeepAwake.ActiveDuration == KeepAwakeDuration.Indefinite
                ? "On"
                : $"{(int)App.KeepAwake.ActiveDuration}m")
            : "Off";
        var awakeSub = new MenuFlyoutSubItem
        {
            Text = $"Keep Awake: {awakeStatus}",
            Icon = new FontIcon { Glyph = "\uE706" }
        };
        (string Label, KeepAwakeDuration Duration)[] awakeOptions =
        [
            ("Off", KeepAwakeDuration.Off),
            ("Indefinite", KeepAwakeDuration.Indefinite),
            ("30 minutes", KeepAwakeDuration.Minutes30),
            ("1 hour", KeepAwakeDuration.Hours1),
            ("2 hours", KeepAwakeDuration.Hours2),
            ("4 hours", KeepAwakeDuration.Hours4)
        ];
        foreach (var (label, dur) in awakeOptions)
        {
            var capturedDur = dur;
            var item = new ToggleMenuFlyoutItem
            {
                Text = label,
                IsChecked = App.KeepAwake.ActiveDuration == capturedDur
            };
            item.Click += (_, _) =>
            {
                if (capturedDur == KeepAwakeDuration.Off) App.KeepAwake.Disable();
                else App.KeepAwake.Enable(capturedDur);
            };
            awakeSub.Items.Add(item);
        }
        flyout.Items.Add(awakeSub);

        // Glass Material submenu
        var glassSub = new MenuFlyoutSubItem { Text = $"Glass: {ShortGlassLabel(App.Settings.ActivePresetId)}", Icon = new FontIcon { Glyph = "\uE790" } };
        foreach (var preset in new[] { GlassPresetId.DeepObsidian, GlassPresetId.FrostedGlass, GlassPresetId.Daylight })
        {
            var p = preset;
            var item = new ToggleMenuFlyoutItem { Text = ShortGlassLabel(p), IsChecked = App.Settings.ActivePresetId == p };
            item.Click += (_, _) => App.Settings.SelectPreset(p);
            glassSub.Items.Add(item);
        }
        flyout.Items.Add(glassSub);

        // SignalRGB Preset submenu routed through centralized priority coordinator
        var rgbPresets = App.SignalRgb.Presets;
        if (rgbPresets.Count > 0)
        {
            if (_signalRgbCycleIndex >= rgbPresets.Count) _signalRgbCycleIndex = 0;
            string rgbLabel = App.SignalRgb.HasManualOverride
                ? $"RGB: {rgbPresets[_signalRgbCycleIndex].Name} (Manual)"
                : $"RGB: {App.SignalRgb.CurrentMode}";
            var rgbSub = new MenuFlyoutSubItem { Text = rgbLabel, Icon = new FontIcon { Glyph = "\uE706" } };
            var autoItem = new ToggleMenuFlyoutItem { Text = "Auto (Priority Coordinator)", IsChecked = !App.SignalRgb.HasManualOverride };
            autoItem.Click += (_, _) => App.SignalRgb.ClearManualOverride();
            rgbSub.Items.Add(autoItem);
            rgbSub.Items.Add(new MenuFlyoutSeparator());
            for (int i = 0; i < rgbPresets.Count; i++)
            {
                int idx = i;
                var preset = rgbPresets[i];
                var item = new ToggleMenuFlyoutItem { Text = preset.Name, IsChecked = App.SignalRgb.HasManualOverride && idx == _signalRgbCycleIndex };
                item.Click += (_, _) =>
                {
                    _signalRgbCycleIndex = idx;
                    App.SignalRgb.SelectManualPreset(preset);
                };
                rgbSub.Items.Add(item);
            }
            flyout.Items.Add(rgbSub);
        }
        else
        {
            var snapItem = new MenuFlyoutItem { Text = "Windows Snap Settings", Icon = new FontIcon { Glyph = "\uE740" } };
            snapItem.Click += (_, _) => _ = Launcher.LaunchUriAsync(new Uri("ms-settings:multitasking"));
            flyout.Items.Add(snapItem);
        }

        bool anyCtrlApp = App.Integrations.IsEnabled("obs") ||
                          App.Integrations.IsEnabled("premiere_pro") ||
                          App.Integrations.IsEnabled("godot") ||
                          App.Integrations.IsEnabled("slack");
        if (anyCtrlApp)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            if (App.Integrations.IsEnabled("obs"))
            {
                var obsItem = new MenuFlyoutItem { Text = "OBS · Save Replay Buffer", Icon = new FontIcon { Glyph = "\uE714" } };
                obsItem.Click += async (_, _) =>
                {
                    var (_, msg) = await App.Integrations.SaveObsReplayBufferAsync();
                    ShowTransientToast("OBS Studio", msg, string.Empty);
                };
                flyout.Items.Add(obsItem);
            }
            if (App.Integrations.IsEnabled("premiere_pro"))
            {
                var prItem = new MenuFlyoutItem { Text = "Premiere · Add Timeline Marker", Icon = new FontIcon { Glyph = "\uE718" } };
                prItem.Click += async (_, _) =>
                {
                    var (_, msg) = await App.Integrations.AddPremiereTimelineMarkerAsync();
                    ShowTransientToast("Premiere Pro", msg, string.Empty);
                };
                flyout.Items.Add(prItem);
            }
            if (App.Integrations.IsEnabled("godot"))
            {
                var gdItem = new MenuFlyoutItem { Text = "Godot · Run Current Scene", Icon = new FontIcon { Glyph = "\uE768" } };
                gdItem.Click += async (_, _) =>
                {
                    var (_, msg) = await App.Integrations.RunGodotCurrentSceneAsync();
                    ShowTransientToast("Godot", msg, string.Empty);
                };
                flyout.Items.Add(gdItem);
            }
            if (App.Integrations.IsEnabled("slack"))
            {
                var slItem = new MenuFlyoutItem { Text = "Slack · Clear Focus Status", Icon = new FontIcon { Glyph = "\uE8BD" } };
                slItem.Click += async (_, _) =>
                {
                    await App.Integrations.ClearSlackFocusStatusAsync();
                    ShowTransientToast("Slack", "Cleared focus status", string.Empty);
                };
                flyout.Items.Add(slItem);
            }
        }

        flyout.ShowAt(CtrlQuickMoreBtn);
    }

    private void PopulateControlsWave2Strip()
    {
        // Replaced by on-demand CtrlQuickMore_Click flyout for a calmer 3-row Controls tab.
    }

    private void OnControlsWave2DataChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(PopulateControlsWave2Strip);
    }

    private void OnKeepAwakeStateChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(ApplyKeepAwakeIndicator);
    }

    private void ApplyKeepAwakeIndicator()
    {
        if (KeepAwakeCollapsedDot is null) return;
        bool active = App.KeepAwake.IsActive;
        bool wasVisible = KeepAwakeCollapsedDot.Visibility == Visibility.Visible;
        KeepAwakeCollapsedDot.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (active)
        {
            string tip = App.KeepAwake.ExpiresAt.HasValue
                ? $"Keep Awake active until {App.Settings.FormatTime(App.KeepAwake.ExpiresAt.Value.LocalDateTime)}"
                : "Keep Awake active (Indefinite)";
            ToolTipService.SetToolTip(KeepAwakeCollapsedDot, tip);
        }
        if (active != wasVisible && !_isExpanded && !_showingBanner && !_showingHud)
        {
            ResizeAndPositionIsland();
        }
    }

    private readonly Queue<BlueBubblesMessage> _pendingBlueBubblesBanners = new();
    private int _overflowBlueBubblesCount;

    private void OnBlueBubblesMessageArrived(object? sender, BlueBubblesMessage msg)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isExpanded || App.GamingMode.IsActive) return;
            if (_dndEnabled && string.IsNullOrEmpty(OtpCodeExtractor.TryExtract($"{msg.SenderName} {msg.Text}"))) return;
            if (_showingBanner)
            {
                if (_pendingBlueBubblesBanners.Count < 3)
                {
                    _pendingBlueBubblesBanners.Enqueue(msg);
                }
                else
                {
                    _overflowBlueBubblesCount++;
                }
                return;
            }
            ShowBlueBubblesBanner(msg);
        });
    }

    private void ShowBlueBubblesBanner(BlueBubblesMessage msg)
    {
        EnsureNotchVisible();
        _showingHud = false;
        _hudDismissTimer.Stop();
        HardwareHudView.Visibility = Visibility.Collapsed;

        _activeBannerToast = null;
        _activeBlueBubblesMessage = msg;
        _showingBanner = true;

        BannerAppNameText.Text = "iMessage · BlueBubbles";
        BannerTitleText.Text = msg.SenderName;
        BannerBodyText.Text = msg.Text;
        BannerBodyText.Visibility = string.IsNullOrWhiteSpace(msg.Text) ? Visibility.Collapsed : Visibility.Visible;
        UpdateBannerOtpPill($"{msg.SenderName} {msg.Text}");
        if (BannerQuickReplyRow is not null) BannerQuickReplyRow.Visibility = Visibility.Visible;
        if (BannerReplyBox is not null) BannerReplyBox.Text = string.Empty;

        CollapsedView.Visibility = Visibility.Collapsed;
        NotificationBannerView.Visibility = Visibility.Visible;
        ApplyNotchSurfaceVisual();
        ResizeAndPositionIsland();

        _bannerDismissTimer.Stop();
        _bannerDismissTimer.Interval = TimeSpan.FromMilliseconds(10000);
        if (!_isPointerInside) _bannerDismissTimer.Start();
    }

    private void BannerReplyBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            BannerReplySend_Click(sender, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private bool _bannerReplyInFlight;

    private async void BannerReplySend_Click(object sender, RoutedEventArgs e)
    {
        if (_bannerReplyInFlight) return;
        var msg = _activeBlueBubblesMessage;
        string text = BannerReplyBox?.Text?.Trim() ?? string.Empty;
        if (msg is null || string.IsNullOrWhiteSpace(text)) return;

        _bannerReplyInFlight = true;
        _bannerDismissTimer.Stop();
        if (BannerReplyBox is not null) BannerReplyBox.IsEnabled = false;
        try
        {
            var (ok, err) = await App.BlueBubbles.SendQuickReplyAsync(msg.ChatGuid, text);
            if (ok)
            {
                App.BlueBubbles.ClearUnreadForChat(msg.ChatGuid);
                DismissEphemeralOverlays();
            }
            else
            {
                BannerBodyText.Text = $"Reply failed: {err}";
                BannerBodyText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _bannerReplyInFlight = false;
            if (BannerReplyBox is not null) BannerReplyBox.IsEnabled = true;
            if (_showingBanner && !_isPointerInside) _bannerDismissTimer.Start();
        }
    }

    private readonly Dictionary<string,DateTimeOffset> snoozed=new(StringComparer.OrdinalIgnoreCase);
    private static string SenderKey(ToastItem t)=>string.IsNullOrWhiteSpace(t.AppUserModelId)?t.AppName:t.AppUserModelId;
    private bool Muted(ToastItem toast)=>snoozed.TryGetValue(SenderKey(toast),out var until)&&until>DateTimeOffset.Now;
    private void OnNewToastArrived(object? sender, ToastItem toast)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (Muted(toast) || _isExpanded || App.GamingMode.IsActive) return;
            EnsureNotchVisible();
            _showingHud = false;
            _hudDismissTimer.Stop();
            HardwareHudView.Visibility = Visibility.Collapsed;

            _activeBlueBubblesMessage = null;
            if (BannerQuickReplyRow is not null) BannerQuickReplyRow.Visibility = Visibility.Collapsed;
            _activeBannerToast = toast;
            _showingBanner = true;
            BannerAppNameText.Text = toast.AppName;
            BannerTitleText.Text = toast.Title;
            BannerBodyText.Text = toast.Body;
            BannerBodyText.Visibility = string.IsNullOrWhiteSpace(toast.Body) ? Visibility.Collapsed : Visibility.Visible;
            UpdateBannerOtpPill($"{toast.Title} {toast.Body}");

            CollapsedView.Visibility = Visibility.Collapsed;
            NotificationBannerView.Visibility = Visibility.Visible;
            ApplyNotchSurfaceVisual();
            ResizeAndPositionIsland();

            _bannerDismissTimer.Stop();
            _bannerDismissTimer.Interval = TimeSpan.FromMilliseconds(4000);
            if (!_isPointerInside) _bannerDismissTimer.Start();
        });
    }

    private void UpdateBannerOtpPill(string text)
    {
        _activeBannerOtp = NotificationService.TryExtractOtpCode(text);
        if (BannerOtpBtn is null || BannerOtpText is null) return;
        if (!string.IsNullOrEmpty(_activeBannerOtp))
        {
            BannerOtpText.Text = $"Copy {_activeBannerOtp}";
            BannerOtpBtn.Visibility = Visibility.Visible;
        }
        else
        {
            BannerOtpBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void BannerOtpCopy_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_activeBannerOtp)) return;
        CopyTextToClipboard(_activeBannerOtp);
        if (BannerOtpText is not null) BannerOtpText.Text = "Copied";
        _bannerDismissTimer.Stop();
        _bannerDismissTimer.Interval = TimeSpan.FromMilliseconds(850);
        _bannerDismissTimer.Start();
    }

    private static void CopyTextToClipboard(string text)
    {
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(text);
            Clipboard.SetContent(pkg);
        }
        catch { }
    }

    private (int AnchorX, int AnchorY) GetNotchBottomCenterScreenPoint()
    {
        try
        {
            var mon = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            int centerX = (mon.rcMonitor.Left + mon.rcMonitor.Right) / 2;
            double visibleH = _isExpanded ? GetExpandedHeightForTab(_activeTab) : 34.0;
            int bottomY = mon.rcMonitor.Top + (int)Math.Round(visibleH * scale);
            return (centerX, bottomY);
        }
        catch
        {
            return (960, 44);
        }
    }

    private void PhoneConfigFlyout_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement anchor && PhonePathFlyout is not null)
        {
            PhonePathFlyout.ShowAt(anchor);
        }
    }

    private async Task RefreshPhoneViewAsync()
    {
        UpdateSideStoreBadge();
        try
        {
            if (PhoneLockClockText is not null)
            {
                PhoneLockClockText.Text = DateTime.Now.ToString(App.Settings.Use24HourClock ? "HH:mm" : "h:mm");
            }

            if (PhoneCustomPathBox is not null && PhoneCustomPathBox.FocusState == FocusState.Unfocused)
            {
                PhoneCustomPathBox.Text = App.IPhoneLink.CustomPath;
            }

            var snap = await App.IPhoneLink.ProbePhoneStateAsync();
            if (_closed) return;
            if (App.IPhoneLink.IsTransitioning) { UpdatePhoneContinuity(); return; }

            var dotColor = snap.IsRunning
                ? Color.FromArgb(255, 52, 211, 153)
                : (snap.IsPairedOrDetected || snap.ExecutableFound
                    ? Color.FromArgb(255, 148, 163, 184)
                    : Color.FromArgb(255, 110, 119, 135));

            string subtitle;
            if (!snap.ExecutableFound)
            {
                subtitle = "iPhone Link not installed";
            }
            else if (snap.BatteryPercent is int bat)
            {
                subtitle = $"{snap.Transport} · {bat}% · {(snap.IsRunning ? "Mirroring" : "Ready")}";
            }
            else
            {
                subtitle = $"{snap.Transport} · {(snap.IsRunning ? "Mirroring" : "Ready")}";
            }

            string ctaLockscreen = !snap.ExecutableFound
                ? "Locate App…"
                : (snap.IsRunning ? "Focus / Hide" : "Start Mirroring");
            string ctaCompact = !snap.ExecutableFound
                ? "Locate…"
                : (snap.IsRunning ? "Focus" : "Mirror");

            if (PhoneDeviceTitleText is not null) PhoneDeviceTitleText.Text = snap.DeviceName;
            if (PhoneCompactTitleText is not null) PhoneCompactTitleText.Text = snap.DeviceName;
            if (PhoneStatusDot is not null)
            {
                PhoneStatusDot.Visibility = snap.ExecutableFound ? Visibility.Visible : Visibility.Collapsed;
                PhoneStatusDot.Fill = new SolidColorBrush(dotColor);
            }
            if (PhoneCompactStatusDot is not null) PhoneCompactStatusDot.Fill = new SolidColorBrush(dotColor);
            if (PhoneStatusDetailText is not null) PhoneStatusDetailText.Text = subtitle;
            if (PhoneCompactSubtitleText is not null) PhoneCompactSubtitleText.Text = subtitle;
            if (PhoneStartMirrorText is not null) PhoneStartMirrorText.Text = ctaLockscreen;
            if (PhoneCompactMirrorText is not null) PhoneCompactMirrorText.Text = ctaCompact;

            if (PhoneResolvedPathText is not null)
            {
                PhoneResolvedPathText.Text = snap.ExecutableFound && !string.IsNullOrEmpty(snap.ExecutablePath)
                    ? $"Executable: {snap.ExecutablePath}"
                    : "Not found — click Browse to locate iPhone Link.exe or iphone-link-v4.exe";
            }
        }
        catch { }
    }

    private void OnAdaptiveStateChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RefreshAdaptiveStatusUi);
    }

    private void RefreshAdaptiveStatusUi()
    {
        try
        {
            var pending = App.Adaptive.PendingSuggestion;
            bool hasPending = pending is not null && App.Adaptive.Enabled && !App.GamingMode.IsActive;

            if (AdaptiveCollapsedDot is not null)
            {
                AdaptiveCollapsedDot.Visibility = hasPending ? Visibility.Visible : Visibility.Collapsed;
            }

            if (AdaptiveSuggestionBar is not null)
            {
                bool wasVis = AdaptiveSuggestionBar.Visibility == Visibility.Visible;
                AdaptiveSuggestionBar.Visibility = hasPending ? Visibility.Visible : Visibility.Collapsed;
                if (wasVis != hasPending && _isExpanded && _activeTab == 0)
                {
                    ResizeAndPositionIsland();
                }
            }

            if (AdaptiveApplyBtn is not null)
            {
                AdaptiveApplyBtn.Visibility = hasPending ? Visibility.Visible : Visibility.Collapsed;
            }

            if (AdaptiveDismissBtn is not null)
            {
                AdaptiveDismissBtn.Visibility = hasPending ? Visibility.Visible : Visibility.Collapsed;
            }

            if (AdaptivePillDot is not null)
            {
                AdaptivePillDot.Fill = new SolidColorBrush(hasPending
                    ? Color.FromArgb(220, 226, 232, 240)
                    : Color.FromArgb(255, 110, 119, 135));
            }

            if (AdaptiveSuggestionText is not null)
            {
                if (hasPending && pending is not null)
                {
                    string summary = App.Adaptive.FormatPresetSummary(pending.Activity);
                    AdaptiveSuggestionText.Text = $"{pending.Activity} · {summary}";
                }
                else
                {
                    uint samples = App.Adaptive.TotalSamples;
                    string last = App.Adaptive.LastConfirmedActivity is AdaptiveActivity act
                        ? $"{act} · "
                        : string.Empty;
                    AdaptiveSuggestionText.Text = samples < 16
                        ? $"{last}Adaptive {samples}/16"
                        : $"{last}Adaptive ({samples})";
                }
            }
        }
        catch { }
    }

    private async void AdaptiveApply_Click(object sender, RoutedEventArgs e)
    {
        await App.Adaptive.AcceptPendingSuggestionAsync();
        RefreshAdaptiveStatusUi();
    }

    private void AdaptiveDismiss_Click(object sender, RoutedEventArgs e)
    {
        App.Adaptive.DismissPendingSuggestion();
        RefreshAdaptiveStatusUi();
    }

    private void AdaptivePickActivity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        var flyout = new MenuFlyout();
        AdaptiveActivity? preselected = App.Adaptive.GetUiPreselectedNextActivity();
        foreach (AdaptiveActivity act in Enum.GetValues<AdaptiveActivity>())
        {
            string label = preselected == act ? $"★ {act}" : act.ToString();
            string presetHint = App.Adaptive.FormatPresetSummary(act);
            var item = new MenuFlyoutItem
            {
                Text = presetHint == "No preset mapped" ? label : $"{label} ({presetHint})"
            };
            AdaptiveActivity captured = act;
            item.Click += async (_, _) =>
            {
                await App.Adaptive.ConfirmManualActivityAsync(captured, applyMappedPresets: true);
                RefreshAdaptiveStatusUi();
            };
            flyout.Items.Add(item);
        }
        flyout.ShowAt(anchor);
    }

    private void PhoneRefresh_Click(object sender, RoutedEventArgs e) => _ = RefreshPhoneViewAsync();

    private void PhoneCustomPathBox_LostFocus(object sender, RoutedEventArgs e)
    {
        CommitPhoneCustomPath();
    }

    private void PhoneCustomPathBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == global::Windows.System.VirtualKey.Enter)
        {
            CommitPhoneCustomPath();
            e.Handled = true;
        }
    }

    private void CommitPhoneCustomPath()
    {
        if (PhoneCustomPathBox is null) return;
        string entered = (PhoneCustomPathBox.Text ?? string.Empty).Trim().Trim('"');
        if (!string.Equals(App.IPhoneLink.CustomPath, entered, StringComparison.Ordinal))
        {
            App.IPhoneLink.CustomPath = entered;
            _ = RefreshPhoneViewAsync();
        }
    }

    private async void PhoneBrowseExe_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, _hwnd);
            picker.FileTypeFilter.Add(".exe");
            var file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                App.IPhoneLink.CustomPath = file.Path;
                if (PhoneCustomPathBox is not null) PhoneCustomPathBox.Text = file.Path;
                    await RefreshPhoneViewAsync();
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"PhoneBrowseExe_Click error: {ex.Message}");
        }
    }

    private void PhoneStartMirror_Click(object sender, RoutedEventArgs e)
    {
        if (!App.IPhoneLink.IsTransitioning && !App.IPhoneLink.IsMirroringVisible && App.IPhoneLink.FindExecutable() is null)
        {
            PhoneBrowseExe_Click(sender, e);
            return;
        }
        _ = LaunchIPhoneMirroringAsync(sender as FrameworkElement);
    }

    private void IPhoneLinkLaunch_Click(object sender, RoutedEventArgs e) => _ = LaunchIPhoneMirroringAsync(sender as FrameworkElement);

    private void SideStoreRefresh_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.MarkSideStoreRefreshedNow();
        UpdateSideStoreBadge();
        ShowTransientToast("SideStore", "7-day refresh countdown reset", "iPhone Companion");
    }

    private void UpdateSideStoreBadge()
    {
        if (SideStoreRefreshText is null || SideStoreRefreshBtn is null) return;
        var st = SideStoreRefreshEngine.Evaluate(App.Settings.SideStoreLastRefreshUtc, DateTimeOffset.UtcNow);
        SideStoreRefreshText.Text = st.BadgeLabel;
        SideStoreRefreshText.Foreground = new SolidColorBrush(st.IsDueSoon
            ? Color.FromArgb(255, 251, 191, 36)
            : Color.FromArgb(220, 203, 213, 225));
        ToolTipService.SetToolTip(SideStoreRefreshBtn, st.Tooltip);
    }

    private PhoneRect? ScreenRectFor(FrameworkElement? element)
    {
        if (element is null || element.ActualWidth <= 0 || element.ActualHeight <= 0 ||
            !Win32InteropHelper.GetWindowRect(_hwnd, out var window)) return null;
        try
        {
            var point = element.TransformToVisual(RootGrid).TransformPoint(new global::Windows.Foundation.Point(0, 0));
            double dpi = Win32InteropHelper.GetScaleFactor(_hwnd);
            return new PhoneRect(window.Left + (int)Math.Round(point.X * dpi),
                window.Top + (int)Math.Round(point.Y * dpi), (int)Math.Round(element.ActualWidth * dpi),
                (int)Math.Round(element.ActualHeight * dpi));
        }
        catch { return null; }
    }

    private bool IsCursorOnPhoneBadge() => !_isExpanded && _phoneBadgeVisible &&
        ScreenRectFor(PhoneContinuityBadge) is { } badge && Win32InteropHelper.GetCursorPos(out var pt) &&
        pt.X >= badge.Left && pt.X < badge.Right && pt.Y >= badge.Top && pt.Y < badge.Bottom;

    private void OnPhoneTransitionChanged() => DispatcherQueue.TryEnqueue(UpdatePhoneContinuity);

    private void UpdatePhoneContinuity()
    {
        if (_closed) return;
        bool connecting = App.IPhoneLink.IsConnecting;
        bool transitioning = App.IPhoneLink.IsTransitioning;
        bool visible = transitioning || App.IPhoneLink.IsMirroringVisible;
        bool sweep = connecting && !App.GamingMode.IsActive && !DisplayMotionHelper.IsReducedMotionEnabled();
        if (_phoneSweepActive != sweep)
        {
            _phoneSweepActive = sweep;
            MotionKit.SweepAcross(PhoneSpecularSweep, sweep);
        }
        PhoneContinuityText.Text = connecting ? "Connecting…" : transitioning ? "Closing…" : "Mirroring";
        if (visible != _phoneBadgeVisible)
        {
            _phoneBadgeVisible = visible;
            PhoneContinuityBadge.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (!_isExpanded) { UpdateRetractedState(); ResizeAndPositionIsland(); }
        }
        if (transitioning)
        {
            string state = connecting ? "Cancel" : "Reopen";
            PhoneStartMirrorText.Text = state;
            PhoneCompactMirrorText.Text = state;
            PhoneStatusDetailText.Text = connecting ? "Connecting to iPhone…" : "Closing mirroring…";
            PhoneCompactSubtitleText.Text = PhoneStatusDetailText.Text;
        }
    }

    private void PhoneContinuityBadge_Click(object sender, RoutedEventArgs e)
    {
        _hoverExpandTimer.Stop();
        _ = LaunchIPhoneMirroringAsync(PhoneContinuityBadge);
    }

    private async Task LaunchIPhoneMirroringAsync(FrameworkElement? trigger)
    {
        int revision = ++_phoneUiRevision;
        // Prefer the Phone pill when launched from the expanded Phone tab; a collapsed
        // continuity badge and other status actions use their own actual screen bounds.
        var origin = _isExpanded && _activeTab == 8 ? TabBtnPhone : trigger;
        var task = App.IPhoneLink.LaunchOrConnectAsync(_hwnd, ScreenRectFor(origin));
        UpdatePhoneContinuity();
        var (ok, status) = await task;
        if (_closed || revision != _phoneUiRevision) return;
        UpdatePhoneContinuity();
        if (StatusIPhoneBtn is not null) ToolTipService.SetToolTip(StatusIPhoneBtn, status);
        if (StatusIPhoneText is not null) StatusIPhoneText.Text = ok ? "iPhone" : "Unavailable";
        if (!ok) OpenExpandedTab(8);
        await RefreshPhoneViewAsync();
        if (_closed || revision != _phoneUiRevision) return;
        PhoneStatusDetailText.Text = status;
        PhoneCompactSubtitleText.Text = status;
    }

    private void NotifBannerOpen_Click(object sender, RoutedEventArgs e)
    {
        var bb = _activeBlueBubblesMessage;
        var toast = _activeBannerToast;
        var action = _activeBannerAction;
        int? targetTab = _activeBannerTargetTab;
        DismissEphemeralOverlays();
        if (bb is not null) _ = NotificationService.TryActivateBlueBubbles(bb.ChatGuid, bb.MessageGuid);
        else if (toast is not null) App.Notifications.ActivateToast(toast);
        else if (action is not null) action();
        else if (targetTab.HasValue) OpenExpandedTab(targetTab.Value, openedExternally: true, toggleIfAlreadyOpen: false);
    }

    private void NotifBannerDismiss_Click(object sender, RoutedEventArgs e)
    {
        var toast = _activeBannerToast;
        DismissEphemeralOverlays();
        if (toast is not null) App.Notifications.Dismiss(toast.Id);
    }

    private void DismissEphemeralOverlays()
    {
        if (!_showingHud && !_showingBanner) return;
        _showingHud = false;
        _showingBanner = false;
        _activeBannerToast = null;
        _activeBlueBubblesMessage = null;
        _activeBannerOtp = null;
        if (BannerOtpBtn is not null) BannerOtpBtn.Visibility = Visibility.Collapsed;
        if (BannerQuickReplyRow is not null) BannerQuickReplyRow.Visibility = Visibility.Collapsed;
        _hudDismissTimer.Stop();
        _bannerDismissTimer.Stop();
        HardwareHudView.Visibility = Visibility.Collapsed;
        NotificationBannerView.Visibility = Visibility.Collapsed;
        if (!_isExpanded && !App.GamingMode.IsActive && _pendingBlueBubblesBanners.Count > 0)
        {
            ShowBlueBubblesBanner(_pendingBlueBubblesBanners.Dequeue());
            return;
        }
        if (!_isExpanded && !App.GamingMode.IsActive && _overflowBlueBubblesCount > 0)
        {
            int extra = _overflowBlueBubblesCount;
            _overflowBlueBubblesCount = 0;
            ShowTransientToast("iMessage · BlueBubbles", $"+{extra} more messages", "Open Alerts tab to view backlog");
            return;
        }
        if (!_isExpanded)
        {
            CollapsedView.Visibility = Visibility.Visible;
            ApplyNotchSurfaceVisual();
            ResizeAndPositionIsland();
            UpdateRetractedState();
        }
    }

    // === TAB 6: LIVE NOTIFICATIONS INBOX ===
    private void OnNotificationsChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RefreshAlertsView);
    }

    private void OnSuppressToastsChanged(object? sender, bool suppressed)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (AlertsSuppressText is not null)
            {
                AlertsSuppressText.Text = suppressed ? "Native Toasts: Suppressed" : "Native Toasts: Shown";
            }
        });
    }

    private void OnBlueBubblesMessagesChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RefreshAlertsView);
    }

    private void RefreshAlertsView()
    {
        if (AlertsListPanel is null || AlertsPermissionPanel is null) return;

        bool allowed = App.Notifications.IsSupported;
        var items = App.Notifications.Items;
        var bbIncoming = App.BlueBubbles.RecentMessages
            .Where(m => !m.IsFromMe && (!string.IsNullOrWhiteSpace(m.Text) || m.HasAttachments))
            .Take(25)
            .ToList();

        if (_isExpanded && _activeTab == (int)IslandTab.Alerts)
        {
            foreach (var it in items) _seenAlertIds.Add(it.Id.ToString());
            foreach (var chatGuid in bbIncoming.Select(b => b.ChatGuid).Where(g => !string.IsNullOrWhiteSpace(g)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                App.BlueBubbles.ClearUnreadForChat(chatGuid);
            }
        }
        bool hasUnseenWin = allowed && items.Any(it => !_seenAlertIds.Contains(it.Id.ToString()));
        bool hasUnseenBb = App.BlueBubbles.UnreadCount > 0;
        AlertsUnreadDot.Visibility = (hasUnseenWin || hasUnseenBb) ? Visibility.Visible : Visibility.Collapsed;
        int totalVisible = (allowed ? items.Count : 0) + bbIncoming.Count;
        AlertsHeaderText.Text = totalVisible > 0 ? $"Notifications ({totalVisible})" : "Notifications";
        AlertsSuppressText.Text = App.Notifications.SuppressNativeToasts ? "Native Toasts: Suppressed" : "Native Toasts: Shown";

        // Performance: skip rebuilding hidden Alerts UI tree when collapsed or on another tab
        if (!_isExpanded || _activeTab != (int)IslandTab.Alerts)
        {
            return;
        }

        var intAlerts = App.Integrations.ActiveAlerts;
        if (!allowed && bbIncoming.Count == 0 && intAlerts.Count == 0)
        {
            AlertsPermissionStatusText.Text = App.Notifications.StatusMessage;
            AlertsPermissionPanel.Visibility = Visibility.Visible;
            AlertsScrollViewer.Visibility = Visibility.Collapsed;
            return;
        }

        AlertsPermissionPanel.Visibility = Visibility.Collapsed;
        AlertsScrollViewer.Visibility = Visibility.Visible;
        AlertsListPanel.Children.Clear();

        foreach (var intAlert in intAlerts)
        {
            var capturedAlert = intAlert;
            var aRow = new Grid { ColumnSpacing = 8, Padding = new Thickness(10, 7, 8, 7) };
            aRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            aRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var textStack = new StackPanel { Spacing = 1 };
            textStack.Children.Add(new TextBlock
            {
                Text = $"{capturedAlert.SourceName} · {App.Settings.FormatTime(capturedAlert.Timestamp.LocalDateTime)}",
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 9.5,
                Foreground = new SolidColorBrush(capturedAlert.IsUrgent ? Color.FromArgb(255, 251, 191, 36) : Color.FromArgb(255, 148, 163, 184))
            });
            textStack.Children.Add(new TextBlock
            {
                Text = capturedAlert.Title,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });
            textStack.Children.Add(new TextBlock
            {
                Text = capturedAlert.Body,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 160, 170, 186)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });
            Grid.SetColumn(textStack, 0);
            aRow.Children.Add(textStack);
            if (!string.IsNullOrWhiteSpace(capturedAlert.ActionPayload))
            {
                var actBtn = new Button
                {
                    Content = capturedAlert.ActionLabel ?? "Open",
                    Height = 24,
                    Padding = new Thickness(8, 0, 8, 0),
                    CornerRadius = new CornerRadius(7),
                    Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250)),
                    BorderThickness = new Thickness(0),
                    FontSize = 10,
                    VerticalAlignment = VerticalAlignment.Center
                };
                actBtn.Click += async (_, _) =>
                {
                    var (_, msg) = await App.Integrations.ExecuteIntegrationActionAsync(capturedAlert.ActionPayload);
                    if (!string.IsNullOrEmpty(msg)) ShowTransientToast(capturedAlert.SourceName, msg, string.Empty);
                };
                Grid.SetColumn(actBtn, 1);
                aRow.Children.Add(actBtn);
            }
            AlertsListPanel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = aRow
            });
        }

        foreach (var bb in bbIncoming)
        {
            var capturedBb = bb;
            var bbRow = new Grid { ColumnSpacing = 8, Padding = new Thickness(10, 7, 8, 7) };
            bbRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bbRow.Children.Add(new StackPanel
            {
                Spacing = 1,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"iMessage · {App.Settings.FormatTime(capturedBb.DateCreated.LocalDateTime)}",
                        FontFamily = new FontFamily("Segoe UI Variable"),
                        FontSize = 9.5,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 134, 239, 172))
                    },
                    new TextBlock
                    {
                        Text = capturedBb.SenderName,
                        FontFamily = new FontFamily("Segoe UI Variable"),
                        FontSize = 11.5,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250)),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 1
                    },
                    new TextBlock
                    {
                        Text = capturedBb.Text,
                        FontFamily = new FontFamily("Segoe UI Variable"),
                        FontSize = 10.5,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 160, 170, 186)),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 1
                    }
                }
            });
            AlertsListPanel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = bbRow
            });
        }

        if (items.Count == 0 && bbIncoming.Count == 0)
        {
            AlertsListPanel.Children.Add(new TextBlock
            {
                Text = "All caught up — new Windows notifications will appear here.",
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 138, 148, 166)),
                Margin = new Thickness(4, 14, 4, 0)
            });
            return;
        }

        foreach (var item in items)
        {
            var captured = item;
            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(10, 7, 8, 7) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var openBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Content = new StackPanel
                {
                    Spacing = 1,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"{captured.AppName} · {App.Settings.FormatTime(captured.CreationTime.LocalDateTime)}",
                            FontFamily = new FontFamily("Segoe UI Variable"),
                            FontSize = 9.5,
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 147, 197, 253))
                        },
                        new TextBlock
                        {
                            Text = captured.Title,
                            FontFamily = new FontFamily("Segoe UI Variable"),
                            FontSize = 11.5,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250)),
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            MaxLines = 1
                        },
                        new TextBlock
                        {
                            Text = captured.Body,
                            FontFamily = new FontFamily("Segoe UI Variable"),
                            FontSize = 10.5,
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 160, 170, 186)),
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            MaxLines = 1,
                            Visibility = string.IsNullOrWhiteSpace(captured.Body) ? Visibility.Collapsed : Visibility.Visible
                        }
                    }
                }
            };
            openBtn.Click += (_, _) => App.Notifications.ActivateToast(captured);
            Grid.SetColumn(openBtn, 0);

            var rightActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };

            string? otpCode = NotificationService.TryExtractOtpCode($"{captured.Title} {captured.Body}");
            if (!string.IsNullOrEmpty(otpCode))
            {
                var otpLabel = new TextBlock
                {
                    Text = $"Copy {otpCode}",
                    FontFamily = new FontFamily("Segoe UI Variable"),
                    FontSize = 10,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 219, 234, 254))
                };
                var otpBtn = new Button
                {
                    Height = 22,
                    Padding = new Thickness(8, 0, 8, 0),
                    CornerRadius = new CornerRadius(11),
                    Background = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
                    BorderThickness = new Thickness(1),
                    Content = otpLabel
                };
                otpBtn.Click += (_, _) =>
                {
                    CopyTextToClipboard(otpCode);
                    otpLabel.Text = "Copied";
                };
                rightActions.Children.Add(otpBtn);
            }

            var dismissBtn = new Button
            {
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Content = new FontIcon { Glyph = "\uE711", FontSize = 9, Foreground = new SolidColorBrush(Color.FromArgb(255, 190, 200, 214)) }
            };
            dismissBtn.Click += (_, _) => App.Notifications.Dismiss(captured.Id);
            var mute=new MenuFlyout();
            foreach(var choice in new[]{"Snooze for one hour","Snooze until midnight","Resume alerts"})
            {
                var action=new MenuFlyoutItem{Text=choice};
                action.Click+=(_,_)=>{
                    var key=SenderKey(captured);
                    if(choice=="Resume alerts")snoozed.Remove(key);
                    else snoozed[key]=choice=="Snooze for one hour"?DateTimeOffset.Now.AddHours(1):new DateTimeOffset(DateTime.Today.AddDays(1));
                    RefreshAlertsView();
                };
                mute.Items.Add(action);
            }
            var snooze=new Button{Content=Muted(captured)?"Zz":"…",Flyout=mute,Padding=new Thickness(5,2,5,2)};
            ToolTipService.SetToolTip(snooze,"Snooze Nectar banners from "+captured.AppName);
            rightActions.Children.Add(snooze);
            rightActions.Children.Add(dismissBtn);
            Grid.SetColumn(rightActions, 1);

            row.Children.Add(openBtn);
            row.Children.Add(rightActions);

            AlertsListPanel.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(13, 255, 255, 255)),
                CornerRadius = new CornerRadius(10),
                Child = row
            });
        }
    }

    private async void AlertsGrantAccess_Click(object sender, RoutedEventArgs e)
    {
        await App.Notifications.RequestAccessAsync();
        RefreshAlertsView();
    }

    private void AlertsOpenPrivacy_Click(object sender, RoutedEventArgs e) => NotificationService.OpenPrivacySettings();
    private void AlertsSuppressToggle_Click(object sender, RoutedEventArgs e)
    {
        App.Notifications.SetSuppressNativeToasts(!App.Notifications.SuppressNativeToasts);
        App.Settings.SaveToDisk();
    }
    private void AlertsClearAll_Click(object sender, RoutedEventArgs e) => App.Notifications.ClearAll();

    // === TAB 7: CALENDAR AGENDA (.ics) ===
    private void OnCalendarChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RefreshCalendarView);
    }

    private void RefreshStatusUpNext()
    {
        try
        {
            RefreshStatusUpNextCore();
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"IslandWindow.RefreshStatusUpNext error: {ex}");
        }
    }

    private void RefreshStatusUpNextCore()
    {
        if (StatusUpNextPanel is null) return;
        StatusUpNextPanel.Children.Clear();

        var now = DateTimeOffset.Now;
        var upcoming = App.Calendar.UpcomingEvents
            .Where(ev => ev.EndLocal >= now)
            .OrderBy(ev => ev.StartLocal)
            .Take(2)
            .ToList();

        if (upcoming.Count == 0)
        {
            var emptyBtn = new Button
            {
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Content = new TextBlock
                {
                    Text = "No upcoming events · Calendar →",
                    FontFamily = new FontFamily("Segoe UI Variable"),
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 148, 163, 184)),
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };
            emptyBtn.Click += (_, _) => OpenCalendarAgenda();
            StatusUpNextPanel.Children.Add(emptyBtn);
            return;
        }

        foreach (var ev in upcoming)
        {
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            double minsUntil = (ev.StartLocal - now).TotalMinutes;
            bool isLive = !ev.IsAllDay && ev.StartLocal <= now && ev.EndLocal >= now;
            bool isSoon = !ev.IsAllDay && minsUntil > 0 && minsUntil <= 15;
            string timeLabel = ev.IsAllDay
                ? "All day"
                : isLive
                    ? "Now"
                    : isSoon
                        ? $"in {Math.Max(1, (int)Math.Ceiling(minsUntil))}m"
                        : App.Settings.FormatTime(ev.StartLocal);

            var timeText = new TextBlock
            {
                Text = timeLabel,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 10.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(isLive
                    ? Color.FromArgb(255, 52, 211, 153)
                    : isSoon
                        ? Color.FromArgb(255, 251, 191, 36)
                        : Color.FromArgb(255, 147, 197, 253)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(timeText, 0);
            row.Children.Add(timeText);

            var titleText = new TextBlock
            {
                Text = ev.Summary,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 230, 236, 245)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(titleText, 1);
            row.Children.Add(titleText);

            if (!string.IsNullOrWhiteSpace(ev.JoinUrl))
            {
                string joinUrl = ev.JoinUrl;
                var joinBtn = new Button
                {
                    Content = "Join",
                    FontFamily = new FontFamily("Segoe UI Variable"),
                    FontSize = 10,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Padding = new Thickness(7, 2, 7, 2),
                    CornerRadius = new CornerRadius(6),
                    Background = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)),
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 191, 219, 254)),
                    BorderThickness = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                joinBtn.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo(joinUrl) { UseShellExecute = true }); } catch { }
                };
                Grid.SetColumn(joinBtn, 2);
                row.Children.Add(joinBtn);
            }

            StatusUpNextPanel.Children.Add(row);
        }
    }

    private void RefreshCalendarView()
    {
        try
        {
            RefreshCalendarViewCore();
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"IslandWindow.RefreshCalendarView error: {ex}");
        }
    }

    private void RefreshCalendarViewCore()
    {
        if (_isExpanded && _activeTab == 0) RefreshStatusUpNext();
        if (!_isExpanded || _activeTab != 7 || CalendarDayStripGrid is null || CalendarEventsListPanel is null) return;

        var today = DateTime.Today;
        CalendarMonthTitleText.Text = today.ToString("MMMM yyyy");

        // Build compact 7-day strip starting today
        CalendarDayStripGrid.Children.Clear();
        CalendarDayStripGrid.ColumnDefinitions.Clear();
        var events = App.Calendar.UpcomingEvents;

        for (int i = 0; i < 7; i++)
        {
            CalendarDayStripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var day = today.AddDays(i);
            bool isToday = i == 0;
            bool hasEvent = events.Any(ev => ev.StartLocal.Date == day);

            var pill = new Border
            {
                Background = new SolidColorBrush(isToday ? Color.FromArgb(38, 255, 255, 255) : Color.FromArgb(12, 255, 255, 255)),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(4, 4, 4, 4),
                Child = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Spacing = 1,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = day.ToString("ddd"),
                            FontFamily = new FontFamily("Segoe UI Variable"),
                            FontSize = 9.5,
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 148, 163, 184)),
                            HorizontalAlignment = HorizontalAlignment.Center
                        },
                        new TextBlock
                        {
                            Text = day.Day.ToString(),
                            FontFamily = new FontFamily("Segoe UI Variable"),
                            FontSize = 12,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250)),
                            HorizontalAlignment = HorizontalAlignment.Center
                        },
                        new Ellipse
                        {
                            Width = 4,
                            Height = 4,
                            Fill = new SolidColorBrush(hasEvent ? Color.FromArgb(220, 226, 232, 240) : Colors.Transparent),
                            HorizontalAlignment = HorizontalAlignment.Center
                        }
                    }
                }
            };
            Grid.SetColumn(pill, i);
            CalendarDayStripGrid.Children.Add(pill);
        }

        CalendarEventsListPanel.Children.Clear();
        if (events.Count == 0)
        {
            CalendarEventsListPanel.Children.Add(new TextBlock
            {
                Text = App.Calendar.StatusMessage,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 138, 148, 166)),
                Margin = new Thickness(4, 10, 4, 0)
            });
            return;
        }

        foreach (var ev in events.Take(10))
        {
            var captured = ev;
            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(10, 6, 8, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            string timeLabel = captured.IsAllDay
                ? $"{captured.StartLocal:ddd, MMM d} · All day"
                : $"{captured.StartLocal:ddd, MMM d} · {App.Settings.FormatTime(captured.StartLocal)}";

            var info = new StackPanel
            {
                Spacing = 1,
                Children =
                {
                    new TextBlock
                    {
                        Text = captured.Summary,
                        FontFamily = new FontFamily("Segoe UI Variable"),
                        FontSize = 11.5,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250)),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    },
                    new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(captured.Location) ? timeLabel : $"{timeLabel} · {captured.Location}",
                        FontFamily = new FontFamily("Segoe UI Variable"),
                        FontSize = 10,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 148, 163, 184)),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                }
            };
            Grid.SetColumn(info, 0);
            row.Children.Add(info);

            if (!string.IsNullOrWhiteSpace(captured.JoinUrl))
            {
                var joinBtn = new Button
                {
                    Height = 24,
                    Padding = new Thickness(10, 0, 10, 0),
                    CornerRadius = new CornerRadius(8),
                    Background = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)),
                    BorderThickness = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Content = new TextBlock
                    {
                        Text = "Join",
                        FontFamily = new FontFamily("Segoe UI Variable"),
                        FontSize = 10.5,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 147, 197, 253))
                    }
                };
                joinBtn.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo(captured.JoinUrl) { UseShellExecute = true }); } catch { }
                };
                Grid.SetColumn(joinBtn, 1);
                row.Children.Add(joinBtn);
            }

            CalendarEventsListPanel.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(13, 255, 255, 255)),
                CornerRadius = new CornerRadius(10),
                Child = row
            });
        }
    }

    private void CalendarRefresh_Click(object sender, RoutedEventArgs e) => _ = App.Calendar.RefreshAsync();

    private void OnIntegrationsStateChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            RefreshLiveIntegrationsStrip();
            RefreshDropIntegrationsRow();
            if (_isExpanded && _activeTab == 6)
            {
                RefreshAlertsView();
            }
        });
    }

    private void RefreshLiveIntegrationsStrip()
    {
        if (LiveIntegrationsStrip is null) return;
        var budgeted = IntegrationCatalog.BudgetNotchActivities(App.Integrations.LiveActivities, IntegrationCatalog.DefaultMaxVisibleNotchChips);
        LiveIntegrationsStrip.Children.Clear();
        if (budgeted.Visible.Count == 0)
        {
            LiveIntegrationsStrip.Visibility = Visibility.Collapsed;
            return;
        }

        LiveIntegrationsStrip.Visibility = Visibility.Visible;
        foreach (var act in budgeted.Visible)
        {
            var captured = act;
            var btn = new Button
            {
                Height = 24,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(captured.IsWarning ? Color.FromArgb(44, 251, 191, 36) : Color.FromArgb(20, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(captured.IsWarning ? Color.FromArgb(90, 251, 191, 36) : Color.FromArgb(28, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Content = new TextBlock
                {
                    Text = $"{captured.Title} · {captured.Detail}",
                    FontFamily = new FontFamily("Segoe UI Variable"),
                    FontSize = 10,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 236, 242, 250)),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 175
                }
            };
            if (!string.IsNullOrWhiteSpace(captured.ActionPayload))
            {
                ToolTipService.SetToolTip(btn, captured.ActionLabel ?? "Run action");
                btn.Click += async (_, _) =>
                {
                    var (_, msg) = await App.Integrations.ExecuteIntegrationActionAsync(captured.ActionPayload);
                    if (!string.IsNullOrEmpty(msg)) ShowTransientToast(captured.Title, msg, string.Empty);
                };
            }
            LiveIntegrationsStrip.Children.Add(btn);
        }

        if (budgeted.Overflow.Count > 0)
        {
            var moreBtn = new Button
            {
                Height = 24,
                Padding = new Thickness(7, 0, 7, 0),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
                BorderThickness = new Thickness(0),
                Content = new TextBlock
                {
                    Text = $"+{budgeted.Overflow.Count}",
                    FontFamily = new FontFamily("Segoe UI Variable"),
                    FontSize = 10,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 210, 220, 234))
                }
            };
            var overflowFlyout = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
            foreach (var ov in budgeted.Overflow)
            {
                var capOv = ov;
                var mi = new MenuFlyoutItem { Text = $"{capOv.Title} · {capOv.Detail}" };
                if (!string.IsNullOrWhiteSpace(capOv.ActionPayload))
                {
                    mi.Click += async (_, _) =>
                    {
                        var (_, msg) = await App.Integrations.ExecuteIntegrationActionAsync(capOv.ActionPayload);
                        if (!string.IsNullOrEmpty(msg)) ShowTransientToast(capOv.Title, msg, string.Empty);
                    };
                }
                overflowFlyout.Items.Add(mi);
            }
            moreBtn.Flyout = overflowFlyout;
            LiveIntegrationsStrip.Children.Add(moreBtn);
        }
    }

    private void RefreshDropIntegrationsRow()
    {
        if (DropIntegrationsRow is null || !_isExpanded || _activeTab != ShellIntuitionEngine.TabShelf) return;
        DropIntegrationsRow.Children.Clear();

        string? imagePath = _queuedDropFiles.FirstOrDefault(PhotoshopDropEngine.IsSupportedImageFile);
        string? textPayload = App.ClipboardHistory.Entries.FirstOrDefault()?.FullContent;
        bool hasImage = !string.IsNullOrEmpty(imagePath);
        bool hasText = !string.IsNullOrWhiteSpace(textPayload);

        var targets = IntegrationCatalog.GetContextualDropTargets(App.Integrations.GetConfigsSnapshot(), hasText, hasImage);
        if (targets.Count == 0)
        {
            DropIntegrationsRow.Visibility = Visibility.Collapsed;
            return;
        }

        DropIntegrationsRow.Visibility = Visibility.Visible;
        foreach (var target in targets)
        {
            var captured = target;
            var pill = new Button
            {
                Height = 24,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromArgb(22, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Content = new TextBlock
                {
                    Text = captured.DisplayName,
                    FontFamily = new FontFamily("Segoe UI Variable"),
                    FontSize = 10,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 226, 232, 240))
                }
            };

            pill.Click += async (_, _) =>
            {
                if (captured.Id == "whatsapp" && hasText)
                {
                    var contacts = WhatsAppDropEngine.ParseQuickContacts(App.Integrations.GetConfig("whatsapp").TargetPathOrId);
                    var fly = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };
                    var pickItem = new MenuFlyoutItem { Text = "Choose recipient in WhatsApp…" };
                    pickItem.Click += (_, _) =>
                    {
                        string uri = WhatsAppDropEngine.BuildPrepareMessageUri(textPayload!, null);
                        using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true });
                    };
                    fly.Items.Add(pickItem);
                    foreach (var c in contacts)
                    {
                        var capC = c;
                        var ci = new MenuFlyoutItem { Text = $"Prepare for {capC.Name}" };
                        ci.Click += (_, _) =>
                        {
                            string uri = WhatsAppDropEngine.BuildPrepareMessageUri(textPayload!, capC.PhoneDigits);
                            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true });
                        };
                        fly.Items.Add(ci);
                    }
                    fly.ShowAt(pill);
                }
                else if (captured.Id == "notion" && hasText)
                {
                    var (_, msg) = await App.Integrations.SendToNotionDatabaseAsync(textPayload!);
                    ShowTransientToast("Notion", msg, string.Empty);
                }
                else if (captured.Id == "chatgpt" && hasText)
                {
                    var prepared = ChatGptDropEngine.PrepareQuestion(textPayload!, App.Integrations.GetConfig("chatgpt").TargetPathOrId);
                    var previewBox = new TextBox
                    {
                        Text = prepared.PreviewText,
                        AcceptsReturn = true,
                        TextWrapping = TextWrapping.Wrap,
                        Width = 280,
                        MaxHeight = 110,
                        FontSize = 11
                    };
                    var sendBtn = new Button
                    {
                        Content = $"Share to ChatGPT ({prepared.CharacterCount} chars)",
                        CornerRadius = new CornerRadius(8),
                        HorizontalAlignment = HorizontalAlignment.Right
                    };
                    var fly = new Flyout
                    {
                        Content = new StackPanel
                        {
                            Spacing = 8,
                            Children =
                            {
                                new TextBlock { Text = "Preview question before sharing", FontSize = 11.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                                previewBox,
                                sendBtn
                            }
                        }
                    };
                    sendBtn.Click += (_, _) =>
                    {
                        var finalPrompt = ChatGptDropEngine.PrepareQuestion(previewBox.Text);
                        using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(finalPrompt.LaunchUrl) { UseShellExecute = true });
                        fly.Hide();
                    };
                    fly.ShowAt(pill);
                }
                else if (captured.Id == "photoshop" && hasImage)
                {
                    var (_, msg) = App.Integrations.RunPhotoshopActionOnImage(imagePath!);
                    ShowTransientToast("Photoshop", msg, string.Empty);
                }
            };
            DropIntegrationsRow.Children.Add(pill);
        }
    }
}
