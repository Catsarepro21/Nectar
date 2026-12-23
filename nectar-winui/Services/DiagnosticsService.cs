using System.Diagnostics;
using System.Text.Json;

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
    string WeatherStatus);

/// <summary>
/// Zero-overhead on-demand Performance & Diagnostics Inspector.
/// Samples process metrics and integration health strictly when requested by Settings
/// or when exporting a sanitized diagnostic report.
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
            WeatherStatus: App.Weather.Current.IsLoaded ? $"{App.Weather.Current.TempFahrenheit}°F ({App.Weather.Current.Condition})" : "No data");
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
    }
}
