using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed record NekoPeer(string Id, string Name, string Model, string Protocol, bool Busy, string State, double Progress);

public sealed record NekoSnapshot(
    bool Connected,
    bool Installed,
    string State,
    bool Looking,
    int PendingIncomingCount,
    bool SendFilesSupported,
    IReadOnlyList<NekoPeer> Devices,
    string StatusText,
    bool ServiceInstalled = false,
    bool ServiceRunning = false,
    IReadOnlyList<string>? Modules = null);

public sealed class NekoDropService
{
    private const string PipeName = "nekodrop-nectar-v1";
    private const string ServiceName = "NekoDropService";

    public NekoSnapshot Current { get; private set; } = new(false, false, "offline", false, 0, false, [], "Checking NekoDrop...");

    public event EventHandler<NekoSnapshot>? SnapshotChanged;

    public string? FindCompanionExecutable()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "companion", "nekodrop.exe"),
            Path.Combine(localAppData, "Nectar", "companion", "nekodrop.exe"),
            Path.Combine(localAppData, "Nectar", "NekoDropCompanion", "nekodrop.exe"),
            Path.Combine(localAppData, "Programs", "Nectar", "companion", "nekodrop.exe"),
            Path.Combine(programFiles, "Nectar", "companion", "nekodrop.exe"),
            Path.Combine(programFiles, "NekoDrop", "nekodrop.exe"),
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// On-demand check of Windows service NekoDropService (zero background polling).
    /// </summary>
    public (bool Installed, bool Running) QueryWindowsServiceStatus()
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe", $"query {ServiceName}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return (false, false);
            string output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(1200))
            {
                try { proc.Kill(); } catch { }
                return (false, false);
            }

            if (proc.ExitCode != 0 || output.Contains("1060", StringComparison.Ordinal))
            {
                return (false, false);
            }

            bool running = output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
            return (true, running);
        }
        catch
        {
            return (false, false);
        }
    }

    public async Task<bool> StartWindowsServiceElevatedAsync()
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe", $"start {ServiceName}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                await Task.Run(() => proc.WaitForExit(5000));
            }
            await Task.Delay(900);
            await RefreshSnapshotAsync();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryLaunchCompanionHeadless()
    {
        string? exe = FindCompanionExecutable();
        if (exe is null) return false;
        try
        {
            if (Process.GetProcessesByName("nekodrop").Length == 0)
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                Process.Start(psi);
            }
            Win32InteropHelper.CloakProcessWindows("nekodrop");
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryOpenOrUncloakCompanion()
    {
        try
        {
            var procs = Process.GetProcessesByName("nekodrop");
            if (procs.Length > 0)
            {
                foreach (var p in procs)
                {
                    if (p.MainWindowHandle != IntPtr.Zero)
                    {
                        int cloak = 0;
                        _ = Win32InteropHelper.DwmSetWindowAttribute(p.MainWindowHandle, Win32InteropHelper.DWMWA_CLOAK, ref cloak, sizeof(int));
                        Win32InteropHelper.ShowWindow(p.MainWindowHandle, Win32InteropHelper.SW_RESTORE);
                        Win32InteropHelper.SetForegroundWindow(p.MainWindowHandle);
                    }
                }
                return true;
            }

            string? exe = FindCompanionExecutable();
            if (exe is null) return false;
            Process.Start(new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<NekoSnapshot> RefreshSnapshotAsync()
    {
        bool installed = FindCompanionExecutable() is not null;
        var (svcInstalled, svcRunning) = await Task.Run(QueryWindowsServiceStatus);
        Win32InteropHelper.CloakProcessWindows("nekodrop");

        var doc = await ExchangeAsync(new { @do = "snapshot" });
        if (doc is null)
        {
            string msg = svcInstalled && !svcRunning
                ? "Service stopped • Click Start Service to recover"
                : (installed
                    ? "NekoDrop companion installed (offline) • LAN/LocalSend fallback ready"
                    : "NekoDrop not installed • LAN/LocalSend fallback ready");
            Current = new NekoSnapshot(false, installed, "offline", false, 0, false, [], msg, svcInstalled, svcRunning, []);
            SnapshotChanged?.Invoke(this, Current);
            return Current;
        }

        using (doc)
        {
            var root = doc.RootElement;
            bool ok = root.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
            if (!ok)
            {
                Current = new NekoSnapshot(false, installed, "error", false, 0, false, [], "NekoDrop returned protocol error", svcInstalled, svcRunning, []);
                SnapshotChanged?.Invoke(this, Current);
                return Current;
            }

            string state = root.TryGetProperty("state", out var st) ? st.GetString() ?? "ready" : "ready";
            bool looking = root.TryGetProperty("looking", out var lk) && lk.GetBoolean();
            int pending = root.TryGetProperty("pendingIncomingCount", out var pi) ? pi.GetInt32() : 0;
            bool sendFiles = root.TryGetProperty("capabilities", out var caps) &&
                             caps.ValueKind == JsonValueKind.Array &&
                             caps.EnumerateArray().Any(c => c.GetString() == "send-files");

            // Optional v3.2+ module/plugin/relay metadata (safe no-op on older pipe schemas)
            var modules = new List<string>();
            foreach (var key in new[] { "modules", "plugins", "relays" })
            {
                if (root.TryGetProperty(key, out var modArr) && modArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in modArr.EnumerateArray())
                    {
                        if (m.ValueKind == JsonValueKind.String)
                        {
                            var s = m.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) modules.Add(s);
                        }
                        else if (m.ValueKind == JsonValueKind.Object && m.TryGetProperty("name", out var nm))
                        {
                            var s = nm.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) modules.Add(s);
                        }
                    }
                }
            }

            var peers = new List<NekoPeer>();
            if (root.TryGetProperty("devices", out var devs) && devs.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in devs.EnumerateArray())
                {
                    string id = d.TryGetProperty("id", out var v) ? v.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    peers.Add(new NekoPeer(
                        id,
                        d.TryGetProperty("name", out v) ? v.GetString() ?? id : id,
                        d.TryGetProperty("model", out v) ? v.GetString() ?? "Apple Device" : "Apple Device",
                        d.TryGetProperty("protocol", out v) ? v.GetString() ?? "airdrop" : "airdrop",
                        d.TryGetProperty("busy", out v) && v.GetBoolean(),
                        d.TryGetProperty("state", out v) ? v.GetString() ?? "" : "",
                        d.TryGetProperty("progress", out v) ? v.GetDouble() : 0.0));
                }
            }

            string modSuffix = modules.Count > 0 ? $" • {modules.Count} module(s)" : "";
            string status = peers.Count > 0
                ? $"NekoDrop connected • {peers.Count} nearby{modSuffix}"
                : $"NekoDrop connected • Scanning...{modSuffix}";

            Current = new NekoSnapshot(true, true, state, looking, pending, sendFiles, peers, status, svcInstalled, svcRunning, modules);
            SnapshotChanged?.Invoke(this, Current);
            return Current;
        }
    }

    public async Task<bool> SendFilesAsync(string peerId, IReadOnlyList<string> paths)
    {
        if (string.IsNullOrWhiteSpace(peerId) || paths.Count == 0) return false;
        Win32InteropHelper.CloakProcessWindows("nekodrop");
        using var doc = await ExchangeAsync(new { @do = "send-files", peer = peerId, paths });
        return doc is not null && doc.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean();
    }

    public async Task<bool> OpenReceiveAsync()
    {
        Win32InteropHelper.CloakProcessWindows("nekodrop");
        using var doc = await ExchangeAsync(new { @do = "open-receive" });
        return doc is not null && doc.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean();
    }

    private static async Task<JsonDocument?> ExchangeAsync(object payload)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(900));
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(350, cts.Token);

            string json = JsonSerializer.Serialize(payload) + "\n";
            byte[] reqBytes = Encoding.UTF8.GetBytes(json);
            await pipe.WriteAsync(reqBytes, cts.Token);
            await pipe.FlushAsync(cts.Token);

            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            string? line = await reader.ReadLineAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(line)) return null;
            return JsonDocument.Parse(line);
        }
        catch
        {
            return null;
        }
    }
}
