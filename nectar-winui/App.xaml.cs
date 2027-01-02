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
    private static readonly Lazy<LyricsService> LazyLyrics = new(() => new LyricsService());
    public static LyricsService Lyrics => LazyLyrics.Value;
    public static GlobalMouseShakeService ShakeShelf { get; } = new();
    public static FocusDimmerService FocusDimmer { get; } = new();
    public static UsbDeviceService UsbDevices { get; } = new();
    public static DictationService Dictation { get; } = new();
    public static RecentFileCatcherService RecentFileCatcher { get; } = new();
    public static WakeAnchorService WakeAnchor { get; } = new();
    public static HeadphoneAutoMuteService HeadphoneAutoMute { get; } = new();
    private static readonly Lazy<FileLocksmithService> LazyFileLocksmith = new(() => new FileLocksmithService());
    public static FileLocksmithService FileLocksmith => LazyFileLocksmith.Value;
    private static readonly Lazy<LocalBuilderService> LazyLocalBuilder = new(() => new LocalBuilderService());
    public static LocalBuilderService LocalBuilder => LazyLocalBuilder.Value;
    public static TaskbarService Taskbar { get; } = new();
    public static WeatherService Weather { get; } = new();
    public static SystemControlService SystemControl { get; } = new();
    private static readonly Lazy<AudioMixerService> LazyAudioMixer = new(() => new AudioMixerService());
    public static AudioMixerService AudioMixer => LazyAudioMixer.Value;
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
    private static readonly Lazy<ScriptAndSnippetService> LazyScriptsAndSnippets = new(() => new ScriptAndSnippetService());
    public static ScriptAndSnippetService ScriptsAndSnippets => LazyScriptsAndSnippets.Value;
    public static AgentHookService AgentHook { get; } = new();
    public static UpdateService Updater { get; } = new();
    private static readonly Lazy<DiagnosticsService> LazyDiagnostics = new(() => new DiagnosticsService());
    public static DiagnosticsService Diagnostics => LazyDiagnostics.Value;
    private static readonly Lazy<FindMyService> LazyFindMy = new(() => new FindMyService());
    public static FindMyService FindMy => LazyFindMy.Value;
    public static StreamingModeService StreamingMode { get; } = new();
    public static IntegrationHubService Integrations { get; } = new();
    public static DisplayBrightnessService DisplayBrightness { get; } = new();

    private static Mutex? _singleInstanceMutex;
    private static int _ownsSingleInstance;
    private int _exitRequested;

    private IslandWindow? _islandWindow;
    private DockWindow? _dockWindow;
    private VolumeFlyoutWindow? _volumeFlyoutWindow;
    private SpotlightWindow? _spotlightWindow;
    private SettingsWindow? _settingsWindow;
    private FindMyWindow? _findMyWindow;
    private RadialRingWindow? _radialRingWindow;
    private SubZeroVeilWindow? _subZeroVeilWindow;
    private BrightnessFlyoutWindow? _brightnessFlyoutWindow;

    // Construct auxiliary WinUI windows only on first use, always on the UI queue.
    private VolumeFlyoutWindow VolumePanel => _volumeFlyoutWindow ??= new VolumeFlyoutWindow();
    private BrightnessFlyoutWindow LightPanel => _brightnessFlyoutWindow ??= new BrightnessFlyoutWindow();
    private SpotlightWindow SearchPanel => _spotlightWindow ??= new SpotlightWindow();
    private RadialRingWindow FileRing => _radialRingWindow ??= new RadialRingWindow();

    public App()
    {
        InitializeComponent();

        // Always restore taskbar, uncloak/restore native toasts, and unhook global hooks on any exit or crash
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupGlobalHooks();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => CleanupGlobalHooks();
        Console.CancelKeyPress += (_, _) => CleanupGlobalHooks();
        UnhandledException += (_, e) =>
        {
            // Log without tearing down live hooks or releasing the single-instance mutex;
            // fatal exits are still covered by AppDomain.UnhandledException and ProcessExit.
            Win32InteropHelper.Log($"UnhandledException: {e.Exception}");
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\Nectar.WinUI.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            DesktopTools.Forward();
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Exit();
            return;
        }
        _ownsSingleInstance = 1;
        KeepAwake.Initialize();

        if (!Settings.LoadFromDisk())
            _ = Task.Run(() => Telemetry.RefreshDiscoveredFanProfiles());
        Accent.RefreshFromWindows();
        Taskbar.Initialize(hideByDefault: Taskbar.HideTaskbar);
        _ = Media.InitializeAsync();
        _ = Notifications.InitializeAsync();
        NekoDrop.StartPluginBridgeListener();
        NekoDrop.StartDragFloatSuppression();
        _ = NekoDrop.RefreshSnapshotAsync();

        _islandWindow = new IslandWindow();
        _islandWindow.Activate();

        _dockWindow = new DockWindow();
        _dockWindow.Activate();
        _ = Task.Run(() => Weather.RefreshAsync());

        AltTabHook.Initialize(_islandWindow.DispatcherQueue, enabledByDefault: AltTabHook.IsEnabled);
        AltTabHook.NotchToggleHotkeyPressed += (_, _) => _islandWindow?.ToggleNotchFromHotkey();
        var ui = _islandWindow.DispatcherQueue;
        AltTabHook.SpotlightHotkeyPressed += (_, _) => ui.TryEnqueue(ToggleSpotlight);
        AltTabHook.HardwareVolumeKeyPressed += (_, vk) => ui.TryEnqueue(() => VolumePanel.HandleVolumeKey(vk));
        HardwareHud.Initialize();
        Adaptive.Initialize();
        Privacy.Initialize();

        DisplayBrightness.BrightnessChanged += (_, split) => ui.TryEnqueue(() =>
        {
            if (split.VeilAlphaByte > 0) _subZeroVeilWindow ??= new SubZeroVeilWindow();
            _subZeroVeilWindow?.ApplyAlpha(split.VeilAlphaByte);
        });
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
        ShakeShelf.IsEnabled = Settings.RadialRingEnabled;
        ShakeShelf.ShakeEnabled = false;
        ShakeShelf.MiddleDragTriggered += (_, e) => ui.TryEnqueue(() =>
            FileRing.ShowAtCursor(
                e.StagedPaths,
                openedForDrag: e.Kind == RadialTriggerKind.LeftDragMiddleClick,
                openedForMiddleDrag: e.Kind == RadialTriggerKind.ExplorerMiddleDrag));
        ShakeShelf.ShakeDetected += (_, _) => ui.TryEnqueue(() => FileRing.ShowAtCursor(openedForDrag: true));
        ShakeShelf.Start();
        UsbDevices.DriveArrived += (_, drv) => _islandWindow?.ShowTransientToast("USB Connected", drv.DisplayTitle, drv.CapacitySubtitle);
        UsbDevices.DriveRemoved += (_, drv) => _islandWindow?.ShowTransientToast("USB Removed", drv.DisplayTitle, "Disconnected");
        UsbDevices.Start();
        RecentFileCatcher.FileCaught += evt => _islandWindow?.StageCaughtFile(evt);
        ClipboardHistory.BitmapCaptured += bytes =>
        {
            if (!RecentFileCatcher.IsEnabled) return;
            if (!ShellIntuitionEngine.ShouldMaterializeClipboardBitmap(RecentFileCatcher.LastFileScreenshotCaughtUtc, DateTimeOffset.UtcNow))
                return;
            _ = Task.Run(async () =>
            {
                // Brief 160ms yield so any simultaneous disk-saved screenshot watcher fires first for dedup
                await Task.Delay(160);
                if (!RecentFileCatcher.IsEnabled) return;
                if (!ShellIntuitionEngine.ShouldMaterializeClipboardBitmap(RecentFileCatcher.LastFileScreenshotCaughtUtc, DateTimeOffset.UtcNow))
                    return;
                string? pngPath = await ClipboardHistoryService.MaterializeBitmapToTempPngAsync(bytes);
                if (!string.IsNullOrWhiteSpace(pngPath))
                {
                    RecentFileCatcher.EmitClipboardScreenshot(pngPath);
                }
            });
        };
        RecentFileCatcher.Start();
        WakeAnchor.WindowsRestored += (_, msg) => _islandWindow?.ShowTransientToast("Wake Anchor", msg, "Multi-monitor layout restored");
        WakeAnchor.Start();
        HeadphoneAutoMute.SpeakersAutoMuted += (_, msg) => _islandWindow?.ShowTransientToast("Auto-Mute", msg, "Fallback speakers muted");
        HeadphoneAutoMute.Start(SystemControl.GetMuted, SystemControl.SetMuted);
        ClipboardHistory.CleanCopyUrlScrubbed += (_, _) => _islandWindow?.ShowTransientToast("Clean Copy", "Stripped tracking params", "Clean URL copied to clipboard");

        void SyncActivity()
        {
            bool gaming = GamingMode.IsActualGamingActive;
            SignalRgb.ReconcileActivity(gaming, StreamingMode.IsActive);
            ShakeShelf.SetSuppressed(gaming);
            FocusDimmer.SetSuppressed(gaming);
            ui.TryEnqueue(() => _subZeroVeilWindow?.SyncGamingModeSuppression(gaming));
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
        DesktopTools.Start(_islandWindow.DispatcherQueue);
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" &&
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
        {
            ui.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                try
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Nectar\Hints");
                    if (key.GetValue("WelcomeV2") is 1) return;
                    DesktopTools.Open("Welcome");
                    key.SetValue("WelcomeV2", 1);
                }
                catch (Exception ex) { Win32InteropHelper.Log($"Welcome unavailable: {ex.Message}"); }
            });
        }
#if CI_SMOKE || DEBUG
        StartSmokeControlWatcherIfEnabled();
#endif
    }

    internal void MakeRoomForDesktopTools() => _islandWindow?.CollapseForCapture();
    public void OpenIslandTab(int tabIndex) => _islandWindow?.OpenExpandedTab(tabIndex, openedExternally: true);
    public void OpenCalendarAgenda() => _islandWindow?.OpenCalendarAgenda(openedExternally: true);
    public void OpenAlertsInbox() => _islandWindow?.OpenAlertsInbox(openedExternally: true);
    public void ToggleVolumeFlyout() => VolumePanel.TogglePinned();
    public void ToggleSpotlight() => SearchPanel.TogglePalette();
    public void ShowSpotlight(string? initialQuery = null) => SearchPanel.ShowPalette(initialQuery);
    public void RevealDockForSearch() => _dockWindow?.RevealForSearch();
    public int GetDockTopPx() => _dockWindow?.GetDockTopPx() ?? 0;
    public void ShowNotchToast(string title, string body) => _islandWindow?.ShowTransientToast("Nectar", title, body);
    public void StageDropFileInNotch(string filePath) => _islandWindow?.StageDropFileAndOpen(filePath);
    public void StageDropFilesInNotch(IReadOnlyList<string> filePaths) => _islandWindow?.StageDropFilesAndOpen(filePaths);
    private bool _choosingFiles;
    internal async void ShareFiles(IReadOnlyList<string>? paths = null, Window? owner = null)
    {
        if (_choosingFiles || _islandWindow is null) return;
        _choosingFiles = true;
        try { await WindowsShare.ShowAsync(owner ?? _islandWindow, paths); }
        catch (Exception) { ShowNotchToast("Couldn’t open Windows Share", "Check that the files are available and try again."); }
        finally { _choosingFiles = false; }
    }

    internal async Task<string?> ChooseRingFileAsync()
    {
        if (_choosingFiles || _islandWindow is null) return null;
        _choosingFiles = true;
        try { return await WindowsShare.PickOneAsync(_islandWindow); }
        catch (Exception) { ShowNotchToast("Couldn’t open the file picker", "Drag a file onto the ring instead."); return null; }
        finally { _choosingFiles = false; }
    }

    public void ShowRadialRingAtCursor(string? stagedFilePath = null) => FileRing.ShowAtCursor(stagedFilePath, openedForDrag: false);
    public void SyncRadialRingEnabled()
    {
        ShakeShelf.IsEnabled = Settings.RadialRingEnabled;
        _radialRingWindow?.SyncEnabledState();
    }

    internal bool SampleFlyouts(ScreenEdgeIntent.Side edge, Win32InteropHelper.POINT pt)
    {
        if (edge == ScreenEdgeIntent.Side.Volume) VolumePanel.ShowFromEdge();
        else if (edge == ScreenEdgeIntent.Side.Brightness) LightPanel.ShowFromEdge();
        return _volumeFlyoutWindow?.TrackPointer(pt) == true;
    }
    public void ToggleBrightnessFlyout() => LightPanel.TogglePinned();
    public void SyncBrightnessEdgeSliderEnabled() => _brightnessFlyoutWindow?.SyncEnabledState();
    public void SyncIzzyPetVisibility() => _islandWindow?.SyncIzzyPetVisibility();
    public void PetIzzy() => _islandWindow?.PetIzzyFromCommand();

    public void ToggleFocusDimmer()
    {
        bool on = FocusDimmer.Toggle();
        ShowNotchToast("Obsidian Spotlight", on ? "Focus Dimmer active" : "Focus Dimmer off");
    }

    public void EjectLatestUsbDrive()
    {
        var (ok, msg) = UsbDevices.EjectLatestRemovableDrive();
        ShowNotchToast(ok ? "USB Safe Eject" : "USB Eject", msg);
    }

    public void ToggleShakeShelf()
    {
        Settings.RadialRingEnabled = !Settings.RadialRingEnabled;
        SyncRadialRingEnabled();
        _settingsWindow?.RefreshRingToggle();
        ShowNotchToast("Shake to open file ring", Settings.RadialRingEnabled ? "On" : "Off · Open manually from Spotlight");
    }

    private VectorSnapDirection _lastVectorDir = VectorSnapDirection.Center;
    private int _vectorCycleIndex;
    private long _lastVectorSnapTick;

    public void SnapForegroundVector(VectorSnapDirection direction)
    {
        long now = Environment.TickCount64;
        if (direction == _lastVectorDir && now - _lastVectorSnapTick < 2500)
        {
            _vectorCycleIndex = (_vectorCycleIndex + 1) % 3;
        }
        else
        {
            _lastVectorDir = direction;
            _vectorCycleIndex = 0;
        }
        _lastVectorSnapTick = now;

        IntPtr fg = Win32InteropHelper.GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            WindowSnapService.ApplyVectorSnap(fg, direction, _vectorCycleIndex);
            ShowNotchToast("Vector Snap", VectorSnapEngine.GetDirectionLabel(direction, _vectorCycleIndex));
        }
    }

    public void ToggleDictation()
    {
        if (!Dictation.IsRecording)
        {
            if (Dictation.StartRecording())
            {
                ShowNotchToast("Island Dictation", "Listening... run Dictate again to transcribe");
            }
            else
            {
                ShowNotchToast("Island Dictation", "Microphone unavailable");
            }
            return;
        }

        _ = Task.Run(async () =>
        {
            var (ok, textOrErr) = await Dictation.StopAndTranscribeAsync();
            if (ok)
            {
                _islandWindow?.DispatcherQueue.TryEnqueue(() =>
                {
                    var pkg = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
                    pkg.SetText(textOrErr);
                    global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
                    ShowNotchToast("Dictation Copied", textOrErr.Length > 72 ? textOrErr[..69] + "..." : textOrErr);
                });
            }
            else
            {
                ShowNotchToast("Island Dictation", textOrErr);
            }
        });
    }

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
    public void StepVolumeFromWheel(int deltaPercent) => VolumePanel.StepMasterVolume(deltaPercent);

    public void ToggleDownloadCatcher()
    {
        bool enabled = RecentFileCatcher.ToggleEnabled();
        ShowNotchToast("Download & Screenshot Catcher", enabled ? "Watching Downloads & Screenshots" : "Paused");
    }

    public void ToggleAutoDeleteUsedScreenshots()
    {
        bool enabled = RecentFileCatcher.ToggleAutoDeleteUsedScreenshots();
        ShowNotchToast("Auto-Delete Screenshots", enabled ? "Enabled — screenshots recycle after drag-out" : "Disabled — use Trash button or Quick-Delete");
    }

    public void QuickDeleteLastScreenshot()
    {
        bool ok = RecentFileCatcher.QuickDeleteScreenshot(null, out string msg);
        ShowNotchToast(ok ? "Screenshot Recycled" : "Quick-Delete", msg);
    }

    public void RestoreWakeAnchor()
    {
        int restored = WakeAnchor.RestoreLatestForCurrentTopology(out string summary);
        ShowNotchToast("Wake Anchor", summary);
        if (restored == 0 && WakeAnchor.SnapshotCount == 0)
        {
            WakeAnchor.CaptureNow();
        }
    }

    public void ToggleWakeAnchor()
    {
        WakeAnchor.IsEnabled = !WakeAnchor.IsEnabled;
        Settings.SaveToDisk();
        ShowNotchToast("Wake Anchor", WakeAnchor.IsEnabled ? "Auto-restore on display wake enabled" : "Paused");
    }

    public void ToggleAutoMuteOnUnplug()
    {
        HeadphoneAutoMute.IsEnabled = !HeadphoneAutoMute.IsEnabled;
        Settings.SaveToDisk();
        ShowNotchToast("Auto-Mute on Unplug", HeadphoneAutoMute.IsEnabled ? "Enabled — speakers mute when headphones unplug" : "Disabled");
    }

    public void ToggleCleanCopy()
    {
        ClipboardHistory.CleanCopyUrlScrubEnabled = !ClipboardHistory.CleanCopyUrlScrubEnabled;
        Settings.SaveToDisk();
        ShowNotchToast("Clean Copy", ClipboardHistory.CleanCopyUrlScrubEnabled ? "Stripping URL tracking params" : "Paused");
    }

    public void StripClipboardToPlainText()
    {
        _ = Task.Run(async () =>
        {
            var (ok, msg) = await ClipboardHistory.StripFormattingToPlainTextAsync();
            ShowNotchToast(ok ? "Plain Text Ready" : "Plain Text", msg);
        });
    }

    public void InspectLockedFileFromClipboardOrDrop()
    {
        string? candidatePath = null;
        var entries = ClipboardHistory.Entries;
        foreach (var entry in entries)
        {
            if (entry.Kind == "File")
            {
                string first = entry.FullContent.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(first) && (File.Exists(first) || Directory.Exists(first)))
                {
                    candidatePath = first;
                    break;
                }
            }
            else if (entry.Kind == "Text")
            {
                string trimmed = entry.FullContent.Trim().Trim('"');
                if (trimmed.Length is >= 3 and <= 260 && (File.Exists(trimmed) || Directory.Exists(trimmed)))
                {
                    candidatePath = trimmed;
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            ShowNotchToast("File Locksmith", "Copy a file or file path first, then run Unlock Drop");
            return;
        }

        string path = candidatePath;
        _ = Task.Run(() =>
        {
            var lockers = FileLocksmith.FindLockingProcesses(path);
            string summary = FileLocksmithEngine.FormatLockSummary(path, lockers);
            ShowNotchToast("File Locksmith", summary);
        });
    }

    internal void StageSnip(string path)
    {
        _islandWindow?.StageDropFileAndOpen(path);
        SnipCorner.ShowFile(path);
    }

    public void LaunchScreenCapture(ScreenCaptureMode mode)
    {
        SnipCorner.Dismiss();
        _spotlightWindow?.HidePalette();
        _islandWindow?.CollapseForCapture();
        var overlay = new CaptureOverlayWindow(
            mode,
            onSnipSaved: StageSnip,
            onCompletedMessage: msg => _islandWindow?.ShowTransientToast("Capture", msg, string.Empty));
        overlay.Activate();
    }


    internal void OpenSetup()
    {
        OpenSettings();
        _settingsWindow?.ShowSetup();
    }

    internal void OpenChecks()
    {
        OpenSettings();
        _settingsWindow?.ShowChecks();
    }

    internal void OpenIntegrationSettings(string id)
    {
        OpenSettings();
        _settingsWindow?.ShowIntegration(id);
    }

    internal void OpenBlueBubblesSettings()
    {
        OpenSettings();
        _settingsWindow?.ShowBlueBubbles();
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

    public void RequestGracefulExit()
    {
        if (Interlocked.Exchange(ref _exitRequested, 1) != 0) return;

        // 1. Immediately restore Shell_TrayWnd, uncloak NekoDrop windows, unhook keyboard hooks, and release mutex.
        CleanupGlobalHooks();

        // 2. Arm a 1.5s background watchdog so WinUI's multi-window Exit() hang can never strand the process.
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500).ConfigureAwait(false);
            Environment.Exit(0);
        });

        // 3. Close active WinUI windows cleanly and invoke Exit().
        Window?[] windows =
        [
            _settingsWindow,
            _findMyWindow,
            _radialRingWindow,
            _spotlightWindow,
            _volumeFlyoutWindow,
            _brightnessFlyoutWindow,
            _subZeroVeilWindow,
            _dockWindow,
            _islandWindow
        ];
        foreach (var w in windows)
        {
            if (w is null) continue;
            try { w.Close(); } catch { }
        }

        try { Exit(); } catch { Environment.Exit(0); }
    }

    public static void CleanupGlobalHooks()
    {
        if (Interlocked.Exchange(ref _ownsSingleInstance, 0) == 0) return;
        static void Cleanup(Action dispose)
        {
            try { dispose(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        }
        Cleanup(ExplorerTools.Stop);
        Cleanup(()=>MagneticEdges.Enable(false));
        Cleanup(()=>SaveDrop.Configure(false));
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
        if (LazyLyrics.IsValueCreated) Cleanup(Lyrics.Dispose);
        Cleanup(ShakeShelf.Dispose);
        Cleanup(FocusDimmer.Dispose);
        Cleanup(UsbDevices.Dispose);
        Cleanup(Dictation.Dispose);
        Cleanup(RecentFileCatcher.Dispose);
        Cleanup(WakeAnchor.Dispose);
        Cleanup(HeadphoneAutoMute.Dispose);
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
