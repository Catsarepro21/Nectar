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
    string StatusText);

public sealed class NekoDropService
{
    private const string PipeName = "nekodrop-nectar-v1";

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
        ];

        return candidates.FirstOrDefault(File.Exists);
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

    public async Task<NekoSnapshot> RefreshSnapshotAsync()
    {
        bool installed = FindCompanionExecutable() is not null;
        Win32InteropHelper.CloakProcessWindows("nekodrop");

        var doc = await ExchangeAsync(new { @do = "snapshot" });
        if (doc is null)
        {
            string msg = installed
                ? "NekoDrop companion installed (offline) • LAN/LocalSend fallback ready"
                : "NekoDrop not installed • LAN/LocalSend fallback ready";
            Current = new NekoSnapshot(false, installed, "offline", false, 0, false, [], msg);
            SnapshotChanged?.Invoke(this, Current);
            return Current;
        }

        using (doc)
        {
            var root = doc.RootElement;
            bool ok = root.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
            if (!ok)
            {
                Current = new NekoSnapshot(false, installed, "error", false, 0, false, [], "NekoDrop returned protocol error");
                SnapshotChanged?.Invoke(this, Current);
                return Current;
            }

            string state = root.TryGetProperty("state", out var st) ? st.GetString() ?? "ready" : "ready";
            bool looking = root.TryGetProperty("looking", out var lk) && lk.GetBoolean();
            int pending = root.TryGetProperty("pendingIncomingCount", out var pi) ? pi.GetInt32() : 0;
            bool sendFiles = root.TryGetProperty("capabilities", out var caps) &&
                             caps.ValueKind == JsonValueKind.Array &&
                             caps.EnumerateArray().Any(c => c.GetString() == "send-files");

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

            string status = peers.Count > 0
                ? $"NekoDrop connected • {peers.Count} nearby device(s)"
                : "NekoDrop connected • Scanning for nearby Apple devices...";

            Current = new NekoSnapshot(true, true, state, looking, pending, sendFiles, peers, status);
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
