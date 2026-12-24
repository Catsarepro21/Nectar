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

        // 2. Display & Refresh Timing
        checks.Add(new SelfTestCheckResult(
            "env.display",
            "Display",
            "Primary Display Refresh & Motion",
            snap.DisplayRefreshHz >= 60 ? SelfTestStatus.Pass : SelfTestStatus.Warning,
            $"{snap.DisplayRefreshHz:F0} Hz (frame budget {snap.FrameBudgetMs:F2} ms), Reduced Motion: {(snap.ReducedMotionEnabled ? "On" : "Off")}"));

        // 3. Dock & Shortcut Enumeration
        var dockItems = App.Dock.GetSnapshot();
        checks.Add(new SelfTestCheckResult(
            "shell.dock",
            "Shell",
            "Dock Pins & Window Matching",
            dockItems.Count > 0 ? SelfTestStatus.Pass : SelfTestStatus.Warning,
            $"{dockItems.Count} dock items ({dockItems.Count(d => d.IsPinned)} pinned, {dockItems.Count(d => d.IsRunning)} running)"));

        // 4. Clipboard & Notifications
        checks.Add(new SelfTestCheckResult(
            "shell.clipboard",
            "Shell",
            "Clipboard History & Sync",
            SelfTestStatus.Pass,
            $"History active ({App.ClipboardHistory.Items.Count} entries), Sync: {snap.ClipboardSyncStatus}"));

        checks.Add(new SelfTestCheckResult(
            "shell.notifications",
            "Shell",
            "Native Notification Access",
            SelfTestStatus.Pass,
            $"Notification service initialized ({App.Notifications.Notifications.Count} buffered)"));

        // 5. BlueBubbles Connectivity (read-only metadata)
        checks.Add(new SelfTestCheckResult(
            "apple.bluebubbles",
            "Apple Ecosystem",
            "BlueBubbles Server",
            App.BlueBubbles.IsConfigured ? SelfTestStatus.Pass : SelfTestStatus.Unavailable,
            App.BlueBubbles.IsConfigured ? snap.BlueBubblesStatus : "Not configured in Settings"));

        // 6. Find My Local Map Bundle & Capability
        string mapHtml = Path.Combine(AppContext.BaseDirectory, "Assets", "Map", "map.html");
        string leafletJs = Path.Combine(AppContext.BaseDirectory, "Assets", "Map", "leaflet.js");
        bool localMapOk = File.Exists(mapHtml) && File.Exists(leafletJs);
        checks.Add(new SelfTestCheckResult(
            "apple.findmy",
            "Apple Ecosystem",
            "Find My Local Map & Endpoint",
            localMapOk ? (App.BlueBubbles.IsConfigured ? SelfTestStatus.Pass : SelfTestStatus.Warning) : SelfTestStatus.Fail,
            localMapOk
                ? (App.BlueBubbles.IsConfigured ? "Local Leaflet 1.9.4 bundle ready; BlueBubbles configured" : "Local Leaflet 1.9.4 bundle ready; configure BlueBubbles for live devices")
                : "Local Leaflet 1.9.4 bundle missing from Assets/Map"));

        // 7. NekoDrop Companion
        checks.Add(new SelfTestCheckResult(
            "apple.nekodrop",
            "Apple Ecosystem",
            "NekoDrop Companion Bridge",
            App.NekoDrop.Current.Connected ? SelfTestStatus.Pass : SelfTestStatus.Unavailable,
            snap.NekoDropStatus));

        // 8. SignalRGB Free
        checks.Add(new SelfTestCheckResult(
            "hw.signalrgb",
            "Hardware",
            "SignalRGB Free Coordinator",
            SelfTestStatus.Pass,
            $"Mode: {App.SignalRgb.CurrentMode} | {snap.SignalRgbStatus}"));

        // 9. FanControl Profiles
        int fanCount = App.Telemetry.DiscoveredFanProfiles.Count;
        checks.Add(new SelfTestCheckResult(
            "hw.fancontrol",
            "Hardware",
            "FanControl Profile Discovery",
            fanCount > 0 ? SelfTestStatus.Pass : SelfTestStatus.Unavailable,
            fanCount > 0 ? $"Discovered {fanCount} FanControl profile(s)" : "No FanControl profiles discovered"));

        // 10. Sunshine Streaming Mode
        App.StreamingMode.RefreshNow();
        var sunEval = App.StreamingMode.LastEvaluation;
        bool sunLogExists = File.Exists(App.StreamingMode.SunshineLogPath);
        checks.Add(new SelfTestCheckResult(
            "gaming.sunshine",
            "Gaming & Streaming",
            "Sunshine Session Detection",
            sunEval.SunshineRunning ? SelfTestStatus.Pass : SelfTestStatus.Unavailable,
            $"{sunEval.Reason} | RTSP port {App.StreamingMode.RtspPort} | Log {(sunLogExists ? "present" : "not found")}"));

        // 11. Hardware Monitoring
        checks.Add(new SelfTestCheckResult(
            "hw.telemetry",
            "Hardware",
            "Hardware HUD Telemetry",
            SelfTestStatus.Pass,
            $"Hardware HUD initialized (Gaming Mode: {(snap.GamingModeActive ? "Active" : "Idle")})"));

        // 12. Resource Budget & Optional Extended Idle Sampling
        if (extended)
        {
            double wsStart = snap.WorkingSetMb;
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            snap = CaptureSnapshot();
            double deltaMb = Math.Round(snap.WorkingSetMb - wsStart, 2);
            bool cpuOk = !snap.CpuSampleReady || snap.CpuPercent <= 1.5;
            bool memOk = snap.WorkingSetMb <= 200.0;
            checks.Add(new SelfTestCheckResult(
                "perf.extended",
                "Performance",
                "Extended Idle Resource Sample (3s)",
                cpuOk && memOk ? SelfTestStatus.Pass : SelfTestStatus.Warning,
                $"CPU {(snap.CpuSampleReady ? $"{snap.CpuPercent:F2}%" : "warming")}, WS {snap.WorkingSetMb:F1} MB (Δ {deltaMb:+0.00;-0.00;0.00} MB), Handles {snap.HandleCount}, Threads {snap.ThreadCount}"));
        }
        else
        {
            bool memOk = snap.WorkingSetMb <= 180.0;
            checks.Add(new SelfTestCheckResult(
                "perf.budget",
                "Performance",
                "Working Set & Handle Budget",
                memOk ? SelfTestStatus.Pass : SelfTestStatus.Warning,
                $"WS {snap.WorkingSetMb:F1} MB, Private {snap.PrivateMemoryMb:F1} MB, Heap {snap.ManagedHeapMb:F1} MB, Handles {snap.HandleCount}, Threads {snap.ThreadCount}"));
        }

        return SelfTestReportBuilder.Build(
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
            checks: checks);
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
