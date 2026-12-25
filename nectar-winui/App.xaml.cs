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

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetCursorPos(int X, int Y);

    private void StartSmokeControlWatcherIfEnabled()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string? workspace = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE");
        if (string.IsNullOrWhiteSpace(workspace)) return;
        string artifactsDir = Path.Combine(workspace, "smoke-artifacts");

        _ = Task.Run(async () =>
        {
            try
            {
                Directory.CreateDirectory(artifactsDir);
                await Task.Delay(1500);

                var mon = Win32InteropHelper.GetPrimaryMonitorInfo(IntPtr.Zero);
                int sx = mon.rcMonitor.Left;
                int sy = mon.rcMonitor.Top;
                int sw = Math.Max(640, mon.rcMonitor.Right - mon.rcMonitor.Left);
                int sh = Math.Max(480, mon.rcMonitor.Bottom - mon.rcMonitor.Top);

                async Task CaptureAsync(string fileName, int x, int y, int w, int h)
                {
                    try
                    {
                        string? tmp = await ScreenCaptureService.SaveRegionPngAsync(x, y, w, h);
                        if (!string.IsNullOrEmpty(tmp) && File.Exists(tmp))
                        {
                            File.Move(tmp, Path.Combine(artifactsDir, fileName), overwrite: true);
                        }
                    }
                    catch { }
                }

                void OnUi(Action action) => _islandWindow?.DispatcherQueue.TryEnqueue(() => { try { action(); } catch { } });

                // 1. Collapsed Notch with Izzy (widened 214 DIP pill)
                int notchW = Math.Min(380, sw);
                await CaptureAsync("ci-izzy-notch.png", sx + (sw - notchW) / 2, sy, notchW, 96);

                // 2. Revealed Dock
                OnUi(() => _dockWindow?.RevealForSearch());
                await Task.Delay(350);
                await CaptureAsync("ci-dock.png", sx, sy + sh - 150, sw, 150);

                // 3. Dock-Anchored Windows Key Search ("blu")
                OnUi(() => _spotlightWindow?.ShowPalette("blu"));
                await Task.Delay(450);
                await CaptureAsync("ci-search-dock.png", sx, sy, sw, sh);
                OnUi(() => _spotlightWindow?.HidePalette());
                await Task.Delay(150);

                // 4. Radial Quick-Action Ring centered on screen
                SetCursorPos(sx + sw / 2, sy + sh / 2);
                OnUi(() => _radialRingWindow?.ShowAtCursor(null, openedForDrag: false));
                await Task.Delay(400);
                await CaptureAsync("ci-radial-ring.png", sx, sy, sw, sh);
                OnUi(() => _radialRingWindow?.HideRing());
                await Task.Delay(150);

                // 5. Right-Edge Sub-Zero Dimmer & DDC/CI Brightness Flyout
                OnUi(() => _brightnessFlyoutWindow?.TogglePinned());
                await Task.Delay(350);
                await CaptureAsync("ci-brightness-flyout.png", sx, sy, sw, sh);
                OnUi(() => _brightnessFlyoutWindow?.TogglePinned());
                await Task.Delay(150);

                // 6. Nectar Settings Window
                OnUi(OpenSettings);
                await Task.Delay(500);
                await CaptureAsync("ci-settings.png", sx, sy, sw, sh);
                OnUi(() => { _settingsWindow?.Close(); _settingsWindow = null; });
            }
            catch { }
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
