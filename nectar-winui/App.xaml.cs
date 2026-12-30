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
    public static LyricsService Lyrics { get; } = new();
    public static GlobalMouseShakeService ShakeShelf { get; } = new();
    public static FocusDimmerService FocusDimmer { get; } = new();
    public static UsbDeviceService UsbDevices { get; } = new();
    public static DictationService Dictation { get; } = new();
    public static RecentFileCatcherService RecentFileCatcher { get; } = new();
    public static WakeAnchorService WakeAnchor { get; } = new();
    public static HeadphoneAutoMuteService HeadphoneAutoMute { get; } = new();
    public static FileLocksmithService FileLocksmith { get; } = new();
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
        ShakeShelf.ShakeDetected += (_, _) => _radialRingWindow?.ShowAtCursor(stagedFilePath: null, openedForDrag: true);
        ShakeShelf.Start();
        UsbDevices.DriveArrived += (_, drv) => _islandWindow?.ShowTransientToast("USB Connected", drv.DisplayTitle, drv.CapacitySubtitle);
        UsbDevices.DriveRemoved += (_, drv) => _islandWindow?.ShowTransientToast("USB Removed", drv.DisplayTitle, "Disconnected");
        UsbDevices.Start();
        RecentFileCatcher.FileCaught += evt => _islandWindow?.StageCaughtFile(evt);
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
#if CI_SMOKE || DEBUG
        StartSmokeControlWatcherIfEnabled();
#endif
    }

#if CI_SMOKE || DEBUG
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
                string framesDir = Path.Combine(artifactsDir, "frames");
                Directory.CreateDirectory(framesDir);
                await Task.Delay(640);

                var mon = Win32InteropHelper.GetPrimaryMonitorInfo(IntPtr.Zero);
                int sx = mon.rcMonitor.Left;
                int sy = mon.rcMonitor.Top;
                int sw = Math.Max(640, mon.rcMonitor.Right - mon.rcMonitor.Left);
                int sh = Math.Max(480, mon.rcMonitor.Bottom - mon.rcMonitor.Top);
                int frameIdx = 0;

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

                async Task<string?> CaptureFrameAsync()
                {
                    try
                    {
                        string? tmp = await ScreenCaptureService.SaveRegionPngAsync(sx, sy, sw, sh);
                        if (!string.IsNullOrEmpty(tmp) && File.Exists(tmp))
                        {
                            string dest = Path.Combine(framesDir, $"vid_{frameIdx++:D3}.png");
                            File.Move(tmp, dest, overwrite: true);
                            return dest;
                        }
                    }
                    catch { }
                    return null;
                }

                async Task<string?> CaptureBurstAsync(int count, int intervalMs)
                {
                    string? last = null;
                    for (int i = 0; i < count; i++)
                    {
                        last = await CaptureFrameAsync();
                        if (i + 1 < count) await Task.Delay(intervalMs);
                    }
                    return last;
                }

                void CopyStill(string? srcPath, string stillName)
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(srcPath) && File.Exists(srcPath))
                        {
                            File.Copy(srcPath, Path.Combine(artifactsDir, stillName), overwrite: true);
                        }
                    }
                    catch { }
                }

                void OnUi(Action action) => _islandWindow?.DispatcherQueue.TryEnqueue(() => { try { action(); } catch { } });

                // Exercise the native tools window on the hosted Windows runner.
                DesktopToolsWindow? tools = null;
                var toolsReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                OnUi(() =>
                {
                    try
                    {
                        MakeRoomForDesktopTools();
                        tools = new DesktopToolsWindow();
                        tools.AddFromSearch(Path.Combine(workspace,"README.md"));
                        tools.AddFromSearch(Path.Combine(workspace,"SETTINGS.md"));
                        tools.ExerciseNavigation();
                        ((FrameworkElement)tools.Content).Loaded += (_, _) => toolsReady.TrySetResult(true);
                        tools.Activate();
                        // Keep the runner console behind this capture, even if it steals focus.
                        Win32InteropHelper.SetWindowPos(WinRT.Interop.WindowNative.GetWindowHandle(tools),
                            Win32InteropHelper.HWND_TOPMOST, 0,0,0,0, Win32InteropHelper.SWP_NOMOVE |
                            Win32InteropHelper.SWP_NOSIZE | Win32InteropHelper.SWP_SHOWWINDOW);
                    }
                    catch (Exception ex) { Win32InteropHelper.Log("DesktopTools ctor error: " + ex); }
                });
                if (await Task.WhenAny(toolsReady.Task,Task.Delay(3000)) == toolsReady.Task)
                {
                    await Task.Delay(950); // allow DWM to present the first composed frame
                    await CaptureAsync("ci-desktop-tools.png", sx, sy, sw, sh);
                    OnUi(()=>tools?.ShowPage("Tour"));
                    await Task.Delay(320);
                    await CaptureAsync("ci-gesture-practice.png", sx, sy, sw, sh);
                }
                else Win32InteropHelper.Log("DesktopTools ctor error: panel did not load");
                OnUi(() =>
                {
                    tools?.Close();
                    try
                    {
                        var checks=new SettingsWindow();
                        try { checks.ExerciseDashboard(); }
                        finally { checks.Close(); }
                    }
                    catch(Exception ex)
                    {
                        Win32InteropHelper.Log("Settings ctor error: "+ex);
                        Environment.Exit(1);
                    }
                });
                await Task.Delay(140);

                // Scene 1: Collapsed Notch with Izzy -> expand Phone tab -> Media tab -> collapse
                int notchW = Math.Min(380, sw);
                await CaptureAsync("ci-izzy-notch.png", sx + (sw - notchW) / 2, sy, notchW, 96);
                await CaptureBurstAsync(3, 120);

                OnUi(() => _islandWindow?.OpenPhoneTab(openedExternally: true));
                await Task.Delay(80);
                string? phoneLast = await CaptureBurstAsync(8, 120);
                CopyStill(phoneLast, "ci-notch-phone.png");

                OnUi(() => _islandWindow?.OpenExpandedTab(0, openedExternally: true));
                await Task.Delay(80);
                await CaptureBurstAsync(5, 120);

                OnUi(() => _islandWindow?.CollapseForCapture());
                await Task.Delay(80);
                await CaptureBurstAsync(4, 120);

                // Scene 2: Revealed Dock + Dock-Anchored Windows Key Search ("blu")
                OnUi(() => _dockWindow?.RevealForSearch());
                await Task.Delay(180);
                OnUi(() => _spotlightWindow?.ShowPalette("blu"));
                await Task.Delay(80);
                string? searchLast = await CaptureBurstAsync(5, 120);
                CopyStill(searchLast, "ci-search-dock.png");
                OnUi(() => _spotlightWindow?.ShowPalette("? share"));
                await Task.Delay(240);
                await CaptureAsync("ci-browse-share.png",sx,sy,sw,sh);
                OnUi(() =>
                {
                    try{(_spotlightWindow??throw new InvalidOperationException("Missing Spotlight")).ExerciseGuide();}
                    catch(Exception ex)
                    {
                        Win32InteropHelper.Log("Guide navigation error: "+ex);
                        Environment.Exit(1);
                    }
                    _spotlightWindow?.HidePalette();
                });
                await Task.Delay(140);

                // Scene 3: Orbit-style Radial Quick-Action Ring with hover highlight on Windows Share
                SetCursorPos(sx + sw / 2, sy + sh / 2);
                OnUi(() => _radialRingWindow?.ShowAtCursor(null, openedForDrag: false));
                await Task.Delay(250);
                await CaptureBurstAsync(3, 110);
                SetCursorPos(sx + sw / 2, sy + sh / 2 - 114);
                await Task.Delay(160);
                string? ringLast = await CaptureBurstAsync(4, 110);
                CopyStill(ringLast, "ci-radial-ring.png");
                OnUi(() => _radialRingWindow?.HideRing());
                await Task.Delay(140);

                // Scene 4: Liquid Glass Right-Edge Brightness Flyout (Compact 54 DIP Pill -> Expanded 316 DIP Panel)
                OnUi(() => _brightnessFlyoutWindow?.ShowCompactPreview());
                await Task.Delay(80);
                string? compactLast = await CaptureBurstAsync(3, 110);
                CopyStill(compactLast, "ci-brightness-compact.png");
                OnUi(() => _brightnessFlyoutWindow?.ExpandFromCompact());
                await Task.Delay(80);
                string? flyoutLast = await CaptureBurstAsync(5, 115);
                CopyStill(flyoutLast, "ci-brightness-flyout.png");
                OnUi(() => _brightnessFlyoutWindow?.TogglePinned());
                await Task.Delay(120);

                // Scene 5: Orbit Alt+Tab Window Switcher (with live window DWM preview + cycled step)
                OnUi(() => _altTabWindow?.ShowAndCycle(1));
                await Task.Delay(320);
                await CaptureAsync("ci-alttab.png", sx, sy, sw, sh);
                int cropSize = Math.Min(540, Math.Min(sw, sh));
                await CaptureAsync("ci-alttab-closeup.png", sx + (sw - cropSize) / 2, sy + (sh - cropSize) / 2, cropSize, cropSize);
                OnUi(() => _altTabWindow?.CycleSelection(1));
                await Task.Delay(220);
                await CaptureAsync("ci-alttab-cycled.png", sx + (sw - cropSize) / 2, sy + (sh - cropSize) / 2, cropSize, cropSize);
                OnUi(() => _altTabWindow?.CancelAndHide());
            }
            catch { }
        });
    }
#endif

    internal void MakeRoomForDesktopTools() => _islandWindow?.CollapseForCapture();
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

    public void ShowRadialRingAtCursor(string? stagedFilePath = null) => _radialRingWindow?.ShowAtCursor(stagedFilePath, openedForDrag: false);
    public void SyncRadialRingEnabled() => _radialRingWindow?.SyncEnabledState();
    public void ToggleBrightnessFlyout() => _brightnessFlyoutWindow?.TogglePinned();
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
    public void StepVolumeFromWheel(int deltaPercent) => _volumeFlyoutWindow?.StepMasterVolume(deltaPercent);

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
        Cleanup(Lyrics.Dispose);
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
