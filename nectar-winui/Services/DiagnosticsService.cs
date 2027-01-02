using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed record DiagnosticsSnapshot(
    DateTimeOffset CapturedAt,
    TimeSpan Uptime,
    bool CpuSampleReady,
    double CpuPercent,
    double WorkingSetMb,
    double PrivateMemoryMb,
    double ManagedHeapMb,
    int HandleCount,
    int ThreadCount,
    bool GamingModeActive,
    int BlueBubblesUnreadCount,
    string BlueBubblesStatus,
    string ClipboardSyncStatus,
    string NekoDropStatus,
    string UpdaterStatus,
    string WeatherStatus,
    double DisplayRefreshHz = 60.0,
    double FrameBudgetMs = 16.67,
    bool ReducedMotionEnabled = false,
    bool StreamingModeActive = false,
    string SignalRgbStatus = "",
    string SunshineStatus = "");

/// <summary>
/// Zero-overhead on-demand Performance & Diagnostics Inspector + Built-in Non-Destructive Self-Test.
/// Samples process metrics, display timing, and integration health strictly when requested by Settings
/// or when exporting a sanitized diagnostic / self-test report.
/// </summary>
public sealed class DiagnosticsService
{
    public SelfTestReport? LastSelfTestReport { get; private set; }

    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private TimeSpan _lastCpuTime;
    private DateTimeOffset _lastCpuSampleAt;

    public DiagnosticsSnapshot CaptureSnapshot()
    {
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();

        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan cpuNow = proc.TotalProcessorTime;
        bool cpuReady = false;
        double cpuPct = 0.0;
        if (_lastCpuSampleAt != default)
        {
            double wallMs = (now - _lastCpuSampleAt).TotalMilliseconds;
            if (wallMs >= 100)
            {
                double cpuMs = (cpuNow - _lastCpuTime).TotalMilliseconds;
                cpuPct = Math.Clamp((cpuMs / (wallMs * Environment.ProcessorCount)) * 100.0, 0.0, 100.0);
                cpuReady = true;
            }
        }
        _lastCpuTime = cpuNow;
        _lastCpuSampleAt = now;

        var timing = DisplayMotionHelper.QueryPrimaryDisplayTiming();

        return new DiagnosticsSnapshot(
            CapturedAt: now,
            Uptime: now - _startedAt,
            CpuSampleReady: cpuReady,
            CpuPercent: Math.Round(cpuPct, 2),
            WorkingSetMb: Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1),
            PrivateMemoryMb: Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 1),
            ManagedHeapMb: Math.Round(GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0), 1),
            HandleCount: proc.HandleCount,
            ThreadCount: proc.Threads.Count,
            GamingModeActive: App.GamingMode.IsActive,
            BlueBubblesUnreadCount: App.BlueBubbles.UnreadCount,
            BlueBubblesStatus: ReliabilityHelpers.RedactDiagnosticsText(App.BlueBubbles.StatusMessage),
            ClipboardSyncStatus: ReliabilityHelpers.RedactDiagnosticsText(App.ClipboardSync.StatusMessage),
            NekoDropStatus: App.NekoDrop.Current.Connected ? "Connected" : "Idle / Disconnected",
            UpdaterStatus: ReliabilityHelpers.RedactDiagnosticsText(App.Updater.StatusMessage),
            WeatherStatus: App.Weather.Current.IsLoaded ? $"{App.Weather.Current.TempFahrenheit}°F ({App.Weather.Current.Condition})" : "No data",
            DisplayRefreshHz: timing.RefreshRateHz,
            FrameBudgetMs: timing.FrameBudgetMs,
            ReducedMotionEnabled: timing.ReducedMotionEnabled,
            StreamingModeActive: App.StreamingMode.IsActive,
            SignalRgbStatus: ReliabilityHelpers.RedactDiagnosticsText(App.SignalRgb.StatusMessage),
            SunshineStatus: ReliabilityHelpers.RedactDiagnosticsText(App.StreamingMode.LastEvaluation.Reason));
    }

    /// <summary>
    /// Runs a non-destructive hardware, runtime, and integration self-test.
    /// Never sends messages, files, or physical device commands, and never records credentials,
    /// tokens, private message text, clipboard content, or exact GPS coordinates.
    /// </summary>
    public async Task<SelfTestReport> RunSelfTestAsync(bool extended = false, CancellationToken ct = default)
    {
        var checks = new List<SelfTestCheckResult>();
        var snap = CaptureSnapshot();

        // 1. OS & Runtime
        bool isX64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
        checks.Add(new SelfTestCheckResult(
            "env.os",
            "Environment",
            "Windows OS & x64 Runtime",
            isX64 ? SelfTestStatus.Pass : SelfTestStatus.Warning,
            $"{RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.FrameworkDescription})"));

        // 2. Display & Refresh Timing (distinguish measured DWM timing vs 60 Hz fallback)
        var liveTiming = DisplayMotionHelper.QueryPrimaryDisplayTiming();
        checks.Add(new SelfTestCheckResult(
            "env.display",
            "Display",
            "Primary Display Refresh & Motion",
            liveTiming.IsMeasured && liveTiming.RefreshRateHz >= 60 ? SelfTestStatus.Pass : SelfTestStatus.Warning,
            liveTiming.IsMeasured
                ? $"Measured {liveTiming.RefreshRateHz:F0} Hz (frame budget {liveTiming.FrameBudgetMs:F2} ms), Reduced Motion: {(liveTiming.ReducedMotionEnabled ? "On" : "Off")}"
                : $"Estimated {liveTiming.RefreshRateHz:F0} Hz fallback (DWM timing unavailable), Reduced Motion: {(liveTiming.ReducedMotionEnabled ? "On" : "Off")}"));

        // 3. Dock & Shortcut Enumeration
        var dockItems = App.Dock.GetSnapshot();
        checks.Add(new SelfTestCheckResult(
            "shell.dock",
            "Shell",
            "Dock Pins & Window Matching",
            dockItems.Count > 0 ? SelfTestStatus.Pass : SelfTestStatus.Warning,
            $"{dockItems.Count} dock items ({dockItems.Count(d => d.IsPinned)} pinned, {dockItems.Count(d => d.IsRunning)} running)"));

        // 4. Clipboard History & Sync (separate local history from peer sync)
        int clipCount = App.ClipboardHistory.Entries.Count;
        checks.Add(new SelfTestCheckResult(
            "shell.clipboard_history",
            "Shell",
            "Clipboard History Capture",
            clipCount > 0 ? SelfTestStatus.Pass : SelfTestStatus.NotTested,
            clipCount > 0
                ? $"Captured {clipCount} clipboard entry/entries"
                : "Listener initialized; copy any item to verify live capture",
            Remediation: clipCount > 0 ? null : "Copy text to confirm clipboard capture works."));

        bool clipSyncEnabled = App.ClipboardSync.Enabled;
        checks.Add(new SelfTestCheckResult(
            "shell.clipboard_sync",
            "Shell",
            "Clipboard Peer Sync",
            !clipSyncEnabled
                ? SelfTestStatus.Disabled
                : (snap.ClipboardSyncStatus.Contains("Connected", StringComparison.OrdinalIgnoreCase) || snap.ClipboardSyncStatus.Contains("Listening", StringComparison.OrdinalIgnoreCase)
                    ? SelfTestStatus.RequiresHardware
                    : SelfTestStatus.Warning),
            clipSyncEnabled
                ? $"{snap.ClipboardSyncStatus} (peer delivery requires live partner device)"
                : "Disabled in Settings",
            Remediation: clipSyncEnabled ? null : "Enable Clipboard Sync in Settings and pair a Tailscale/LAN peer."));

        // 5. Native Notification Access (only Pass when Windows actually grants listener permission)
        checks.Add(new SelfTestCheckResult(
            "shell.notifications",
            "Shell",
            "Native Notification Access",
            App.Notifications.IsSupported ? SelfTestStatus.Pass : SelfTestStatus.Unavailable,
            App.Notifications.IsSupported
                ? $"Windows Notification Listener granted ({App.Notifications.Items.Count} buffered)"
                : $"Notification Listener not granted ({App.Notifications.AccessStatus})",
            Remediation: App.Notifications.IsSupported ? null : "Grant notification access in Windows Settings → Privacy & security → Notifications."));

        // 6. BlueBubbles Server (separate configuration from verified live connectivity)
        bool bbConfigured = App.BlueBubbles.IsConfigured;
        bool bbConnected = bbConfigured && snap.BlueBubblesStatus.StartsWith("Connected", StringComparison.OrdinalIgnoreCase);
        checks.Add(new SelfTestCheckResult(
            "apple.bluebubbles",
            "Apple Ecosystem",
            "BlueBubbles Server Connectivity",
            !bbConfigured
                ? SelfTestStatus.Disabled
                : (bbConnected ? SelfTestStatus.Pass : SelfTestStatus.Warning),
            !bbConfigured
                ? "Not configured in Settings"
                : snap.BlueBubblesStatus,
            Remediation: bbConnected ? null : "Verify Tailscale is connected and BlueBubbles server URL/password are valid."));

        // 7. Find My Local Map Bundle vs Live Device Feed (never equate bundled files with live Find My)
        string mapHtml = Path.Combine(AppContext.BaseDirectory, "Assets", "Map", "map.html");
        string leafletJs = Path.Combine(AppContext.BaseDirectory, "Assets", "Map", "leaflet.js");
        bool localMapOk = File.Exists(mapHtml) && File.Exists(leafletJs);
        checks.Add(new SelfTestCheckResult(
            "apple.findmy_bundle",
            "Apple Ecosystem",
            "Find My Local Leaflet 1.9.4 Bundle",
            localMapOk ? SelfTestStatus.Pass : SelfTestStatus.Fail,
            localMapOk
                ? $"Local Leaflet bundle present (Offline Privacy Mode: {(App.Settings.FindMyOfflinePrivacyMode ? "On" : "Off")})"
                : "Local Leaflet 1.9.4 bundle missing from Assets/Map",
            Remediation: localMapOk ? null : "Rebuild or reinstall Nectar so Assets/Map/map.html and leaflet.js are present."));

        checks.Add(new SelfTestCheckResult(
            "apple.findmy_live",
            "Apple Ecosystem",
            "Find My Live Mac Endpoint",
            !bbConfigured ? SelfTestStatus.Disabled : SelfTestStatus.RequiresHardware,
            !bbConfigured
                ? "BlueBubbles not configured"
                : "Open standalone Find My to verify macOS Sonoma Devices.data/Items.data response on your Mac",
            Remediation: !bbConfigured ? "Configure BlueBubbles first." : "Ensure Find My is open on the Mac and BlueBubbles has Full Disk Access."));

        // 8. NekoDrop Companion
        checks.Add(new SelfTestCheckResult(
            "apple.nekodrop",
            "Apple Ecosystem",
            "NekoDrop Companion Bridge",
            App.NekoDrop.Current.Connected ? SelfTestStatus.Pass : SelfTestStatus.Unavailable,
            snap.NekoDropStatus,
            Remediation: App.NekoDrop.Current.Connected ? null : "Start the NekoDrop companion app on this PC."));

        // 8b. LocalSend Fallback Detection
        string? localSendExe = App.NekoDrop.FindLocalSendExecutable();
        checks.Add(new SelfTestCheckResult(
            "apple.localsend",
            "Apple Ecosystem",
            "LocalSend Fallback",
            localSendExe is not null ? SelfTestStatus.RequiresHardware : SelfTestStatus.Unavailable,
            localSendExe is not null
                ? "LocalSend executable detected (transfer requires live partner device)"
                : "LocalSend not installed",
            Remediation: localSendExe is not null ? null : "Install LocalSend from localsend.org if you want a LAN transfer fallback."));

        // 9. SignalRGB Free + Nollie ARGB (UDP is fire-and-forget — never unconditional Pass)
        bool rgbConfigured = App.SignalRgb.UdpConfig.Enabled || App.SignalRgb.Presets.Count > 0;
        checks.Add(new SelfTestCheckResult(
            "hw.signalrgb",
            "Hardware",
            "SignalRGB Free + Nollie Coordinator",
            rgbConfigured ? SelfTestStatus.RequiresHardware : SelfTestStatus.Disabled,
            rgbConfigured
                ? $"Mode: {App.SignalRgb.CurrentMode} | {snap.SignalRgbStatus} (UDP is fire-and-forget; physical LED response requires visual confirmation)"
                : "No SignalRGB presets or WLED UDP target configured",
            Remediation: rgbConfigured ? "Use 'Test UDP Packet' in Settings and confirm LED response visually on hardware." : "Enable WLED UDP or add signalrgb:// presets in Settings."));

        // 10. FanControl Profiles
        int fanCount = App.Telemetry.FanProfiles.Count;
        bool fanReady = App.Telemetry.IsFanControlDetected && fanCount > 0;
        checks.Add(new SelfTestCheckResult(
            "hw.fancontrol",
            "Hardware",
            "FanControl Profile Discovery",
            fanReady ? SelfTestStatus.Pass : SelfTestStatus.Unavailable,
            fanReady ? $"Discovered {fanCount} FanControl profile(s)" : "FanControl executable or profiles not detected",
            Remediation: fanReady ? null : "Set your FanControl path or API URL in Settings."));

        // 11. Sunshine Streaming Mode (read-only snapshot; never mutates streaming/RGB state)
        var sunEval = App.StreamingMode.LastEvaluation;
        bool sunLogExists = File.Exists(App.StreamingMode.SunshineLogPath);
        checks.Add(new SelfTestCheckResult(
            "gaming.sunshine",
            "Gaming & Streaming",
            "Sunshine Session Detection",
            sunEval.IsStreaming
                ? SelfTestStatus.Pass
                : (sunEval.SunshineRunning ? SelfTestStatus.RequiresHardware : SelfTestStatus.Unavailable),
            $"{sunEval.Reason} | RTSP port {App.StreamingMode.RtspPort} | Log {(sunLogExists ? "present" : "not found")}",
            Remediation: sunEval.SunshineRunning
                ? (sunEval.IsStreaming ? null : "Connect Moonlight from your iPhone to verify live streaming transition.")
                : "Start Sunshine service to enable streaming detection."));

        // 12. Hardware Telemetry Sensors
        checks.Add(new SelfTestCheckResult(
            "hw.telemetry",
            "Hardware",
            "Hardware HUD Telemetry",
            SelfTestStatus.RequiresHardware,
            $"Gaming Mode: {(snap.GamingModeActive ? "Active" : "Idle")} | Live GPU/CPU sensor overlay requires physical hardware session"));

        // 13. Resource Budget & Optional Extended Idle Sampling (never Pass if CPU sample unavailable)
        if (extended)
        {
            double wsStart = snap.WorkingSetMb;
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            snap = CaptureSnapshot();
            double deltaMb = Math.Round(snap.WorkingSetMb - wsStart, 2);
            SelfTestStatus perfStatus = !snap.CpuSampleReady
                ? SelfTestStatus.NotTested
                : (snap.CpuPercent <= 1.5 && snap.WorkingSetMb <= 200.0 ? SelfTestStatus.Pass : SelfTestStatus.Warning);
            checks.Add(new SelfTestCheckResult(
                "perf.extended",
                "Performance",
                "Extended Resource Sample (3s)",
                perfStatus,
                $"CPU {(snap.CpuSampleReady ? $"{snap.CpuPercent:F2}%" : "unavailable")}, WS {snap.WorkingSetMb:F1} MB (Δ {deltaMb:+0.00;-0.00;0.00} MB), Handles {snap.HandleCount}, Threads {snap.ThreadCount}",
                Remediation: perfStatus == SelfTestStatus.Pass ? null : "Close Settings and measure warm idle with the standalone perf harness."));
        }
        else
        {
            SelfTestStatus perfStatus = !snap.CpuSampleReady
                ? SelfTestStatus.NotTested
                : (snap.WorkingSetMb <= 180.0 && snap.CpuPercent <= 2.0 ? SelfTestStatus.Pass : SelfTestStatus.Warning);
            checks.Add(new SelfTestCheckResult(
                "perf.budget",
                "Performance",
                "Working Set & CPU Sample",
                perfStatus,
                $"CPU {(snap.CpuSampleReady ? $"{snap.CpuPercent:F2}%" : "not yet sampled (run Extended)")}, WS {snap.WorkingSetMb:F1} MB, Private {snap.PrivateMemoryMb:F1} MB, Heap {snap.ManagedHeapMb:F1} MB, Handles {snap.HandleCount}, Threads {snap.ThreadCount}",
                Remediation: snap.CpuSampleReady ? null : "Run Extended Self-Test (3s) to measure CPU delta."));
        }

        var report = SelfTestReportBuilder.Build(
            mode: extended ? "Extended" : "Quick",
            osDescription: RuntimeInformation.OSDescription,
            architecture: RuntimeInformation.ProcessArchitecture.ToString(),
            displayRefreshHz: snap.DisplayRefreshHz,
            frameBudgetMs: snap.FrameBudgetMs,
            reducedMotionEnabled: snap.ReducedMotionEnabled,
            workingSetMb: snap.WorkingSetMb,
            privateMemoryMb: snap.PrivateMemoryMb,
            managedHeapMb: snap.ManagedHeapMb,
            threadCount: snap.ThreadCount,
            handleCount: snap.HandleCount,
            checks: checks,
            appVersion: App.Updater.CurrentVersion);
        LastSelfTestReport = report;
        return report;
    }

    public string ExportSelfTestReport(SelfTestReport report)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nectar");
        Directory.CreateDirectory(dir);
        string outPath = Path.Combine(dir, "nectar-self-test.json");
        File.WriteAllText(outPath, SelfTestReportBuilder.SerializeSanitizedJson(report));
        return outPath;
    }

    public string ExportSanitizedReport()
    {
        var snap = CaptureSnapshot();
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nectar");
        Directory.CreateDirectory(dir);
        string outPath = Path.Combine(dir, "nectar-diagnostics.json");
        string json = JsonSerializer.Serialize(snap, new JsonSerializerOptions { WriteIndented = true });
        string sanitized = ReliabilityHelpers.RedactDiagnosticsText(json);
        File.WriteAllText(outPath, sanitized);
        return outPath;
    }

    public void ReconnectServices()
    {
        App.Taskbar.EnsureTrayGuardHealthy();
        App.BlueBubbles.TriggerCatchUpSync();
        _ = App.NekoDrop.RefreshSnapshotAsync();
        _ = App.Weather.RefreshAsync();
        App.StreamingMode.RefreshNow();
    }
}
