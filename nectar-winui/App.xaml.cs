using Microsoft.UI.Xaml;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using Nectar.WinUI.Windows;

namespace Nectar.WinUI;

public partial class App : Application
{
    public static SettingsService Settings { get; } = new();
    public static TelemetryService Telemetry { get; } = new();
    public static BlueBubblesService BlueBubbles { get; } = new();
    public static SignalRgbService SignalRgb { get; } = new();
    public static IPhoneLinkService IPhoneLink { get; } = new();
    public static AdaptiveEngineService Adaptive { get; } = new();
    public static GamingModeService GamingMode { get; } = new();
    public static AccentService Accent { get; } = new();
    public static MediaService Media { get; } = new();
    public static LocalBuilderService LocalBuilder { get; } = new();
    public static TaskbarService Taskbar { get; } = new();
    public static WeatherService Weather { get; } = new();
    public static SystemControlService SystemControl { get; } = new();
    public static AudioMixerService AudioMixer { get; } = new();
    public static DockService Dock { get; } = new();
    public static NotificationService Notifications { get; } = new();
    public static HardwareHudService HardwareHud { get; } = new();
    public static CalendarService Calendar { get; } = new();
    public static NekoDropService NekoDrop { get; } = new();
    public static AltTabHookService AltTabHook { get; } = new();
    public static ClipboardHistoryService ClipboardHistory { get; } = new();
    public static RecycleBinService RecycleBin { get; } = new();
    public static PrivacyIndicatorService Privacy { get; } = new();
    public static ClipboardSyncService ClipboardSync { get; } = new();
    public static BluetoothBatteryService BluetoothBattery { get; } = new();
    public static KeepAwakeService KeepAwake { get; } = new();
    public static ScriptAndSnippetService ScriptsAndSnippets { get; } = new();
    public static AgentHookService AgentHook { get; } = new();
    public static UpdateService Updater { get; } = new();
    public static DiagnosticsService Diagnostics { get; } = new();
    public static FindMyService FindMy { get; } = new();
    public static StreamingModeService StreamingMode { get; } = new();
    public static IntegrationHubService Integrations { get; } = new();
    public static DisplayBrightnessService DisplayBrightness { get; } = new();

    private static Mutex? _singleInstanceMutex;
    private static int _ownsSingleInstance;

    private IslandWindow? _islandWindow;
    private DockWindow? _dockWindow;
    private AltTabWindow? _altTabWindow;
    private VolumeFlyoutWindow? _volumeFlyoutWindow;
    private SpotlightWindow? _spotlightWindow;
    private SettingsWindow? _settingsWindow;
    private FindMyWindow? _findMyWindow;
    private RadialRingWindow? _radialRingWindow;
    private SubZeroVeilWindow? _subZeroVeilWindow;
    private BrightnessFlyoutWindow? _brightnessFlyoutWindow;

    public App()
    {
        InitializeComponent();

        // Always restore taskbar, uncloak/restore native toasts, and unhook global hooks on any exit or crash
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupGlobalHooks();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => CleanupGlobalHooks();
        Console.CancelKeyPress += (_, _) => CleanupGlobalHooks();
        UnhandledException += (_, e) =>
        {
            Win32InteropHelper.Log($"UnhandledException: {e.Exception}");
            CleanupGlobalHooks();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\Nectar.WinUI.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Exit();
            return;
        }
        _ownsSingleInstance = 1;
        KeepAwake.Initialize();

        Telemetry.RefreshDiscoveredFanProfiles();
        Settings.LoadFromDisk();
        Accent.RefreshFromWindows();
        Taskbar.Initialize(hideByDefault: Taskbar.HideTaskbar);
        _ = Media.InitializeAsync();
        _ = Weather.RefreshAsync();
        _ = Notifications.InitializeAsync();
        NekoDrop.StartPluginBridgeListener();
        _ = NekoDrop.RefreshSnapshotAsync();

        _islandWindow = new IslandWindow();
        _islandWindow.Activate();

        _dockWindow = new DockWindow();
        _dockWindow.Activate();

        _altTabWindow = new AltTabWindow();
        AltTabHook.Initialize(_altTabWindow, enabledByDefault: AltTabHook.IsEnabled);
        AltTabHook.NotchToggleHotkeyPressed += (_, _) => _islandWindow?.ToggleNotchFromHotkey();
        _spotlightWindow = new SpotlightWindow();
        AltTabHook.SpotlightHotkeyPressed += (_, _) => _spotlightWindow?.TogglePalette();
        HardwareHud.Initialize();
        Adaptive.Initialize();
        Privacy.Initialize();

        _volumeFlyoutWindow = new VolumeFlyoutWindow();
        _radialRingWindow = new RadialRingWindow();
        _subZeroVeilWindow = new SubZeroVeilWindow();
        _brightnessFlyoutWindow = new BrightnessFlyoutWindow();
        DisplayBrightness.InitializeFromHardware();
        ClipboardHistory.Initialize();
        ClipboardSync.RemoteClipboardApplied += (_, msg) => _islandWindow?.ShowTransientToast("Universal Clipboard", msg, "Synced via Mac");
        ClipboardSync.Initialize(_islandWindow.DispatcherQueue);
        Media.TrackChanged += (_, snap) => _islandWindow?.ShowTransientToast("Now Playing", snap.Title, snap.Artist);
        AgentHook.AgentEventReceived += (_, ev) => _islandWindow?.ShowTransientToast(ev.Agent, ev.Status, ev.Detail);
        AgentHook.Start();
        Integrations.AlertRaised += (_, alert) => _islandWindow?.ShowTransientToast(alert.SourceName, alert.Title, alert.Body);
        Updater.UpdateVerifiedReady += (_, rel) =>
        {
            _islandWindow?.ShowTransientToast("Nectar Update Verified", $"{rel.TagName} ready to install", "Open Settings to restart & install");
        };
        Updater.StartBackgroundChecks();
        void SyncActivity()
        {
            SignalRgb.ReconcileActivity(GamingMode.IsActualGamingActive, StreamingMode.IsActive);
        }
        GamingMode.GamingModeChanged += (_, _) => SyncActivity();
        StreamingMode.StreamingModeChanged += (_, active) =>
        {
            GamingMode.SetStreamingSuppression(active);
            SyncActivity();
        };
        GamingMode.SetStreamingSuppression(StreamingMode.IsActive);
        SyncActivity();
        StreamingMode.Initialize();
        StartSmokeControlWatcherIfEnabled();
    }

    private void StartSmokeControlWatcherIfEnabled()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("NECTAR_SMOKE_CONTROL"), "1", StringComparison.Ordinal))
        {
            return;
        }

        string cmdPath = Path.Combine(Path.GetTempPath(), "nectar_smoke_cmd.txt");
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(200);
                try
                {
                    if (!File.Exists(cmdPath)) continue;
                    string cmd = (File.ReadAllText(cmdPath) ?? string.Empty).Trim();
                    File.Delete(cmdPath);
                    if (string.IsNullOrEmpty(cmd)) continue;

                    _islandWindow?.DispatcherQueue.TryEnqueue(() =>
                    {
                        switch (cmd)
                        {
                            case "reveal_dock":
                                _dockWindow?.RevealForSearch();
                                break;
                            case "show_search":
                                _spotlightWindow?.ShowPalette("blu");
                                break;
                            case "hide_search":
                                _spotlightWindow?.HidePalette();
                                break;
                            case "show_ring":
                                _radialRingWindow?.ShowAtCursor(null, openedForDrag: false);
                                break;
                            case "hide_ring":
                                _radialRingWindow?.HideRing();
                                break;
                            case "show_brightness":
                                _brightnessFlyoutWindow?.TogglePinned();
                                break;
                            case "hide_brightness":
                                _brightnessFlyoutWindow?.TogglePinned();
                                break;
                            case "show_settings":
                                OpenSettings();
                                break;
                            case "hide_settings":
                                _settingsWindow?.Close();
                                _settingsWindow = null;
                                break;
                            case "hide_all":
                                _spotlightWindow?.HidePalette();
                                _radialRingWindow?.HideRing();
                                if (_settingsWindow is not null) { _settingsWindow.Close(); _settingsWindow = null; }
                                break;
                        }
                    });
                }
                catch { }
            }
        });
    }

    public void OpenIslandTab(int tabIndex) => _islandWindow?.OpenExpandedTab(tabIndex, openedExternally: true);
    public void OpenCalendarAgenda() => _islandWindow?.OpenCalendarAgenda(openedExternally: true);
    public void OpenAlertsInbox() => _islandWindow?.OpenAlertsInbox(openedExternally: true);
    public void ToggleVolumeFlyout() => _volumeFlyoutWindow?.TogglePinned();
    public void ToggleSpotlight() => _spotlightWindow?.TogglePalette();
    public void ShowSpotlight(string? initialQuery = null) => _spotlightWindow?.ShowPalette(initialQuery);
    public void RevealDockForSearch() => _dockWindow?.RevealForSearch();
    public int GetDockTopPx() => _dockWindow?.GetDockTopPx() ?? 0;
    public void ShowNotchToast(string title, string body) => _islandWindow?.ShowTransientToast("Nectar", title, body);
    public void StageDropFileInNotch(string filePath) => _islandWindow?.StageDropFileAndOpen(filePath);
    public void ShowRadialRingAtCursor(string? stagedFilePath = null) => _radialRingWindow?.ShowAtCursor(stagedFilePath, openedForDrag: false);
    public void SyncRadialRingEnabled() => _radialRingWindow?.SyncEnabledState();
    public void ToggleBrightnessFlyout() => _brightnessFlyoutWindow?.TogglePinned();
    public void SyncBrightnessEdgeSliderEnabled() => _brightnessFlyoutWindow?.SyncEnabledState();
    public void SyncIzzyPetVisibility() => _islandWindow?.SyncIzzyPetVisibility();
    public void PetIzzy() => _islandWindow?.PetIzzyFromCommand();

    public void LaunchGoogleLensOrDesktopApp()
    {
        var result = GoogleDesktopLensService.TryLaunchGoogleDesktopApp();
        if (result.LaunchedDesktopApp)
        {
            ShowNotchToast(result.Title, result.Detail);
        }
        else
        {
            LaunchScreenCapture(ScreenCaptureMode.GoogleLens);
        }
    }
    public void StepVolumeFromWheel(int deltaPercent) => _volumeFlyoutWindow?.StepMasterVolume(deltaPercent);

    public void LaunchScreenCapture(ScreenCaptureMode mode)
    {
        _spotlightWindow?.HidePalette();
        _islandWindow?.CollapseForCapture();
        var overlay = new CaptureOverlayWindow(
            mode,
            onSnipSaved: path => _islandWindow?.StageDropFileAndOpen(path),
            onCompletedMessage: msg => _islandWindow?.ShowTransientToast("Capture", msg, string.Empty));
        overlay.Activate();
    }

    public void OpenSettings()
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.BringToFront();
            return;
        }

        _settingsWindow = new SettingsWindow();
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Activate();
        _settingsWindow.BringToFront();
    }

    public void OpenFindMy()
    {
        if (_findMyWindow is not null)
        {
            _findMyWindow.BringToFront();
            return;
        }

        _findMyWindow = new FindMyWindow();
        _findMyWindow.Closed += (_, _) => _findMyWindow = null;
        _findMyWindow.Activate();
        _findMyWindow.BringToFront();
    }

    public static void CleanupGlobalHooks()
    {
        if (Interlocked.Exchange(ref _ownsSingleInstance, 0) == 0) return;
        static void Cleanup(Action dispose)
        {
            try { dispose(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        }
        Cleanup(Taskbar.Dispose);
        Cleanup(AltTabHook.Dispose);
        Cleanup(Notifications.Dispose);
        Cleanup(HardwareHud.Dispose);
        Cleanup(BlueBubbles.Dispose);
        Cleanup(Calendar.Dispose);
        Cleanup(Weather.Dispose);
        Cleanup(Dock.Dispose);
        Cleanup(NekoDrop.Dispose);
        Cleanup(ClipboardHistory.Dispose);
        Cleanup(Adaptive.Dispose);
        Cleanup(Privacy.Dispose);
        Cleanup(ClipboardSync.Dispose);
        Cleanup(IPhoneLink.Dispose);
        Cleanup(Media.Dispose);
        Cleanup(AgentHook.Dispose);
        Cleanup(KeepAwake.Dispose);
        Cleanup(Updater.Dispose);
        Cleanup(StreamingMode.Dispose);
        Cleanup(Integrations.Dispose);
        Cleanup(DisplayBrightness.Dispose);
        Cleanup(SignalRgb.Dispose);
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
    }
}
