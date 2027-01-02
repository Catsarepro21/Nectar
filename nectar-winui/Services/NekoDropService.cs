using System.Diagnostics;
using System.Runtime.InteropServices;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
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

public sealed class NekoDropService : IDisposable
{
    private const string PipeName = "nekodrop-nectar-v1";
    private const string ServiceName = "NekoDropService";
    public const int PluginBridgePort = 49271;

    private TcpListener? _pluginListener;
    private readonly object _cloakSync = new();
    private readonly List<IntPtr> _cloakedDragFloats = [];
    private volatile bool _floatSuppressionEnabled;
    private Win32InteropHelper.WinEventDelegate? _floatShowProc;
    private GCHandle _floatShowPin;
    private IntPtr _floatShowHook = IntPtr.Zero;
    private CancellationTokenSource? _pluginCts;
    private string? _lastPluginState;
    private DateTimeOffset _lastPluginUpdate = DateTimeOffset.MinValue;

    public NekoSnapshot Current { get; private set; } = new(false, false, "offline", false, 0, false, [], "Checking NekoDrop...");

    public event EventHandler<NekoSnapshot>? SnapshotChanged;
    public event EventHandler? DragFloatDetected;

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

    public string? FindLocalSendExecutable()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        string[] candidates =
        [
            Path.Combine(localAppData, "Programs", "LocalSend", "localsend_app.exe"),
            Path.Combine(programFiles, "LocalSend", "localsend_app.exe"),
            Path.Combine(programFilesX86, "LocalSend", "localsend_app.exe"),
        ];

        string? found = candidates.FirstOrDefault(File.Exists);
        if (found is not null) return found;

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string p = Path.Combine(dir.Trim(), "localsend_app.exe");
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
        }
        return null;
    }

    public (bool Ok, string Message) TryLaunchLocalSend(string? filePath = null)
    {
        string? exe = FindLocalSendExecutable();
        if (exe is null)
        {
            return (false, "LocalSend is not installed (install from localsend.org to use as fallback).");
        }
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true
            };
            if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            {
                psi.ArgumentList.Add(filePath);
            }
            Process.Start(psi);
            return (true, "Launched LocalSend fallback.");
        }
        catch (Exception ex)
        {
            return (false, $"LocalSend launch failed: {ex.Message}");
        }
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
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(1200))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, false);
            }
            string output = stdoutTask.Wait(250) ? stdoutTask.Result : string.Empty;
            _ = stderrTask.Wait(100);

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
            var existingProcs = Process.GetProcessesByName("nekodrop");
            bool anyRunning = existingProcs.Length > 0;
            foreach (var p in existingProcs) p.Dispose();
            if (!anyRunning)
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                using var _ = Process.Start(psi);
            }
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
                try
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
                }
                finally
                {
                    foreach (var p in procs) p.Dispose();
                }
                return true;
            }

            string? exe = FindCompanionExecutable();
            if (exe is null) return false;
            using var startedProc = Process.Start(new ProcessStartInfo(exe)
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

        var doc = await ExchangeAsync(new { @do = "snapshot" });
        if (doc is null)
        {
            bool pluginFresh = !string.IsNullOrWhiteSpace(_lastPluginState) &&
                               (DateTimeOffset.UtcNow - _lastPluginUpdate) < TimeSpan.FromMinutes(10);
            string msg;
            string state = "offline";
            bool connected = false;
            if (svcInstalled && !svcRunning)
            {
                msg = "Service stopped • Click Start Service to recover";
            }
            else if (pluginFresh)
            {
                state = _lastPluginState!;
                msg = $"NekoDrop telemetry only • {state}";
            }
            else if (installed)
            {
                msg = "NekoDrop installed • Transfer connection unavailable";
            }
            else
            {
                msg = "NekoDrop not installed • Stage files to prepare";
            }
            Current = new NekoSnapshot(connected, installed, state, false, 0, false, [], msg, svcInstalled, svcRunning, pluginFresh ? ["nectar-bridge"] : []);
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
        if (!Current.SendFilesSupported || string.IsNullOrWhiteSpace(peerId) || paths.Count == 0) return false;
        using var doc = await ExchangeAsync(new { @do = "send-files", peer = peerId, paths });
        return doc is not null && doc.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean();
    }

    public async Task<bool> OpenReceiveAsync()
    {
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

    /// <summary>
    /// Starts a lightweight loopback-only (127.0.0.1:49271) listener for the NekoDrop v3
    /// nectar-bridge plugin. Zero polling, zero URL ACLs required.
    /// </summary>
    public void StartPluginBridgeListener()
    {
        if (_pluginListener is not null) return;
        try
        {
            _pluginCts = new CancellationTokenSource();
            var ct = _pluginCts.Token;
            var listener = new TcpListener(IPAddress.Loopback, PluginBridgePort);
            listener.Start(4);
            _pluginListener = listener;

            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    TcpClient? client = null;
                    try
                    {
                        client = await listener.AcceptTcpClientAsync(ct);
                        using (client)
                        using (var stream = client.GetStream())
                        {
                            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            connCts.CancelAfter(1500);
                            var connCt = connCts.Token;

                            // Read raw HTTP header block byte-for-byte so UTF-8 Content-Length never stalls
                            byte[] rawBuf = new byte[4096];
                            int rawLen = 0;
                            int headerEnd = -1;
                            while (rawLen < rawBuf.Length)
                            {
                                int n = await stream.ReadAsync(rawBuf.AsMemory(rawLen, rawBuf.Length - rawLen), connCt);
                                if (n <= 0) break;
                                rawLen += n;
                                headerEnd = FindHeaderEnd(rawBuf.AsSpan(0, rawLen));
                                if (headerEnd >= 0) break;
                            }

                            if (headerEnd < 0) continue;

                            string headerText = Encoding.ASCII.GetString(rawBuf, 0, headerEnd);
                            string[] headerLines = headerText.Split(["\r\n", "\n"], StringSplitOptions.None);
                            if (headerLines.Length == 0) continue;

                            string[] reqParts = headerLines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            if (reqParts.Length < 2 || !reqParts[0].Equals("POST", StringComparison.OrdinalIgnoreCase))
                            {
                                byte[] mna = Encoding.ASCII.GetBytes("HTTP/1.1 405 Method Not Allowed\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                await stream.WriteAsync(mna, connCt);
                                continue;
                            }

                            if (!reqParts[1].Equals("/nekodrop/state", StringComparison.OrdinalIgnoreCase))
                            {
                                byte[] nf = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                await stream.WriteAsync(nf, connCt);
                                continue;
                            }

                            int contentLength = 0;
                            bool hasOrigin = false;
                            for (int h = 1; h < Math.Min(headerLines.Length, 33); h++)
                            {
                                string line = headerLines[h];
                                if (line.StartsWith("Origin:", StringComparison.OrdinalIgnoreCase))
                                {
                                    hasOrigin = true;
                                }
                                else if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                                         int.TryParse(line.AsSpan("Content-Length:".Length).Trim(), out int len))
                                {
                                    contentLength = len;
                                }
                            }

                            // Reject cross-origin browser requests (DNS rebinding / CSRF defense)
                            if (hasOrigin)
                            {
                                byte[] forb = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                await stream.WriteAsync(forb, connCt);
                                continue;
                            }

                            if (contentLength < 0 || contentLength > 16384)
                            {
                                byte[] tooLarge = Encoding.ASCII.GetBytes("HTTP/1.1 413 Payload Too Large\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                await stream.WriteAsync(tooLarge, connCt);
                                continue;
                            }

                            string body = string.Empty;
                            if (contentLength > 0)
                            {
                                byte[] bodyBytes = new byte[contentLength];
                                int bodyStart = headerEnd + 4;
                                int alreadyRead = Math.Max(0, Math.Min(contentLength, rawLen - bodyStart));
                                if (alreadyRead > 0)
                                {
                                    Buffer.BlockCopy(rawBuf, bodyStart, bodyBytes, 0, alreadyRead);
                                }
                                int offset = alreadyRead;
                                while (offset < contentLength)
                                {
                                    int n = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), connCt);
                                    if (n <= 0) break;
                                    offset += n;
                                }
                                if (offset == contentLength)
                                {
                                    body = Encoding.UTF8.GetString(bodyBytes, 0, offset);
                                }
                            }

                            ApplyPluginEventJson(body);

                            byte[] okResp = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
                            await stream.WriteAsync(okResp, connCt);
                            await stream.FlushAsync(connCt);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        client?.Dispose();
                    }
                }
            }, ct);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"NekoDropService.StartPluginBridgeListener skipped: {ex.Message}");
        }
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> buf)
    {
        for (int i = 0; i <= buf.Length - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private void ApplyPluginEventJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? state = null;
            if (root.TryGetProperty("serviceState", out var ss) && ss.ValueKind == JsonValueKind.String)
                state = ss.GetString();
            else if (root.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String)
                state = st.GetString();

            if (string.IsNullOrWhiteSpace(state)) return;
            bool svcRunning = state is not null &&
                              (state.Contains("running", StringComparison.OrdinalIgnoreCase) ||
                               state.Contains("ready", StringComparison.OrdinalIgnoreCase));

            _lastPluginState = string.IsNullOrWhiteSpace(state) ? "ready" : state;
            _lastPluginUpdate = DateTimeOffset.UtcNow;

            if (Current.Connected) return; // A plugin heartbeat cannot override negotiated pipe capabilities.
            Current = Current with
            {
                State = _lastPluginState,
                ServiceRunning = svcRunning,
                SendFilesSupported = false,
                StatusText = $"NekoDrop telemetry only • {_lastPluginState}",
                Modules = ["nectar-bridge"]
            };
            SnapshotChanged?.Invoke(this, Current);
        }
        catch { }
    }

    public async Task<(bool Ok, string Status)> SendStagedFilesAsync(IReadOnlyList<string> paths)
    {
        var existing = paths.Where(File.Exists).ToList();
        if (existing.Count == 0)
        {
            return (false, "No valid staged files to send");
        }

        // Prefer active named-pipe peer if available
        var snapshot = Current;
        if (snapshot.SendFilesSupported && snapshot.Devices.Count > 1)
            return (false, "Select a specific device on the radar to send.");
        if (snapshot.SendFilesSupported && snapshot.Devices.Count == 1)
        {
            var peer = snapshot.Devices[0];
            bool piped = await SendFilesAsync(peer.Id, existing);
            if (piped)
            {
                return (true, $"Queued {existing.Count} item(s) for {peer.Name}");
            }
            return (false, "NekoDrop did not confirm the request. Check the receiver before retrying.");
        }

        // Fallback: pass staged file paths directly to nekodrop.exe
        string? exe = FindCompanionExecutable();
        if (exe is not null)
        {
            try
            {
                var psi = new ProcessStartInfo(exe)
                {
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
                    UseShellExecute = true
                };
                foreach (var p in existing)
                {
                    psi.ArgumentList.Add(p);
                }
                using var launched = Process.Start(psi);
                if (launched is null) return (false, "Could not open NekoDrop");
                _ = Task.Run(AnchorSendPopupUnderNotchAsync);
                return (true, $"Handed {existing.Count} item(s) to NekoDrop");
            }
            catch (Exception ex)
            {
                Win32InteropHelper.Log($"SendStagedFilesAsync launch error: {ex.Message}");
            }
        }

        return (false, "NekoDrop not found • Install or start service");
    }


    private static async Task AnchorSendPopupUnderNotchAsync()
    {
        try
        {
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(1500);
            IntPtr targetHwnd = IntPtr.Zero;

            while (DateTimeOffset.UtcNow < deadline && targetHwnd == IntPtr.Zero)
            {
                Win32InteropHelper.EnumWindows((h, _) =>
                {
                    if (!Win32InteropHelper.IsWindowVisible(h) || Win32InteropHelper.IsIconic(h)) return true;
                    string procName = Win32InteropHelper.GetWindowProcessName(h);
                    if (!procName.Equals("nekodrop.exe", StringComparison.OrdinalIgnoreCase)) return true;

                    int len = Win32InteropHelper.GetWindowTextLengthW(h);
                    var sb = new StringBuilder(Math.Max(64, len + 2));
                    if (len > 0) Win32InteropHelper.GetWindowTextW(h, sb, sb.Capacity);
                    string title = sb.ToString();

                    if (Win32InteropHelper.GetWindowRect(h, out var r) && r.Width >= 200 && r.Height >= 140)
                    {
                        if (title.Contains("Send", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("NekoDrop", StringComparison.OrdinalIgnoreCase) ||
                            targetHwnd == IntPtr.Zero)
                        {
                            targetHwnd = h;
                            if (title.Contains("Send", StringComparison.OrdinalIgnoreCase)) return false;
                        }
                    }
                    return true;
                }, IntPtr.Zero);

                if (targetHwnd == IntPtr.Zero)
                {
                    await Task.Delay(50);
                }
            }

            if (targetHwnd == IntPtr.Zero || !Win32InteropHelper.GetWindowRect(targetHwnd, out var rect))
            {
                return;
            }

            int roundPref = Win32InteropHelper.DWMWCP_ROUND;
            _ = Win32InteropHelper.DwmSetWindowAttribute(targetHwnd, Win32InteropHelper.DWMWA_WINDOW_CORNER_PREFERENCE, ref roundPref, sizeof(int));

            var mon = Win32InteropHelper.GetPrimaryMonitorInfo(targetHwnd);
            double scale = Win32InteropHelper.GetScaleFactor(targetHwnd);
            int w = rect.Width;
            int h = rect.Height;
            int targetX = mon.rcMonitor.Left + (mon.rcMonitor.Width - w) / 2;
            int targetY = mon.rcMonitor.Top + (int)Math.Round(42.0 * scale);
            int slidePx = (int)Math.Round(22.0 * scale);

            long origEx = Win32InteropHelper.GetWindowLongPtr(targetHwnd, Win32InteropHelper.GWL_EXSTYLE).ToInt64();
            bool hadLayered = (origEx & Win32InteropHelper.WS_EX_LAYERED) != 0;
            if (!hadLayered)
            {
                Win32InteropHelper.SetWindowLongPtr(targetHwnd, Win32InteropHelper.GWL_EXSTYLE, new IntPtr(origEx | Win32InteropHelper.WS_EX_LAYERED));
            }

            Win32InteropHelper.SetLayeredWindowAttributes(targetHwnd, 0, 0, Win32InteropHelper.LWA_ALPHA);
            Win32InteropHelper.SetWindowPos(
                targetHwnd,
                Win32InteropHelper.HWND_TOPMOST,
                targetX,
                targetY - slidePx,
                w,
                h,
                Win32InteropHelper.SWP_SHOWWINDOW);
            Win32InteropHelper.SetForegroundWindow(targetHwnd);

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 185 && Win32InteropHelper.IsWindow(targetHwnd))
            {
                await Task.Delay(12);
                double t = Math.Clamp(sw.ElapsedMilliseconds / 180.0, 0.0, 1.0);
                double eased = 1.0 - Math.Pow(1.0 - t, 3.0);
                int curY = (targetY - slidePx) + (int)Math.Round(slidePx * eased);
                byte alpha = (byte)Math.Clamp((int)Math.Round(255.0 * eased), 0, 255);

                Win32InteropHelper.SetWindowPos(
                    targetHwnd,
                    IntPtr.Zero,
                    targetX,
                    curY,
                    0,
                    0,
                    Win32InteropHelper.SWP_NOSIZE | Win32InteropHelper.SWP_NOZORDER | Win32InteropHelper.SWP_NOACTIVATE);
                Win32InteropHelper.SetLayeredWindowAttributes(targetHwnd, 0, alpha, Win32InteropHelper.LWA_ALPHA);
            }

            if (Win32InteropHelper.IsWindow(targetHwnd))
            {
                Win32InteropHelper.SetWindowPos(
                    targetHwnd,
                    IntPtr.Zero,
                    targetX,
                    targetY,
                    0,
                    0,
                    Win32InteropHelper.SWP_NOSIZE | Win32InteropHelper.SWP_NOZORDER | Win32InteropHelper.SWP_NOACTIVATE);
                Win32InteropHelper.SetLayeredWindowAttributes(targetHwnd, 0, 255, Win32InteropHelper.LWA_ALPHA);
                if (!hadLayered)
                {
                    long curEx = Win32InteropHelper.GetWindowLongPtr(targetHwnd, Win32InteropHelper.GWL_EXSTYLE).ToInt64();
                    Win32InteropHelper.SetWindowLongPtr(targetHwnd, Win32InteropHelper.GWL_EXSTYLE, new IntPtr(curEx & ~Win32InteropHelper.WS_EX_LAYERED));
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// Starts NekoDrop corner drag-float suppression: cloaks any visible matching drag pills
    /// and installs an out-of-context EVENT_OBJECT_SHOW hook so newly spawned pills are cloaked
    /// immediately (never touching titled Main/Send/Finder/Confirm/Settings windows).
    /// </summary>
    public void StartDragFloatSuppression()
    {
        _floatSuppressionEnabled = true;
        InstallDragFloatShowHook();
        CloakExistingDragFloats();
    }

    public void SetFloatSuppression(bool enabled)
    {
        _floatSuppressionEnabled = enabled;
        if (enabled)
        {
            InstallDragFloatShowHook();
            CloakExistingDragFloats();
        }
        else
        {
            UninstallDragFloatShowHook();
            UncloakDragFloats();
        }
    }

    public static bool IsDragFloatMeta(string? exePath, string? className, int titleLength, uint style, uint exStyle) =>
        NekoDropDragMatcher.IsDragFloatMeta(exePath, className, titleLength, style, exStyle);

    public static bool IsDragFloatWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        _ = Win32InteropHelper.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return false;

        var cls = new StringBuilder(64);
        if (Win32InteropHelper.GetClassNameW(hwnd, cls, cls.Capacity) <= 0) return false;
        string className = cls.ToString();
        if (!NekoDropDragMatcher.IsDragFloatClassName(className)) return false;

        uint style = unchecked((uint)Win32InteropHelper.GetWindowLongPtr(hwnd, Win32InteropHelper.GWL_STYLE).ToInt64());
        uint exStyle = unchecked((uint)Win32InteropHelper.GetWindowLongPtr(hwnd, Win32InteropHelper.GWL_EXSTYLE).ToInt64());
        if ((style & NekoDropDragMatcher.WsCaption) != 0) return false;
        if ((exStyle & NekoDropDragMatcher.WsExToolWindow) == 0 || (exStyle & NekoDropDragMatcher.WsExLayered) == 0)
            return false;

        int titleLen = Win32InteropHelper.GetWindowTextLengthW(hwnd);
        if (className.StartsWith("HwndWrapper[", StringComparison.Ordinal) && titleLen != 0) return false;

        string? exePath = Win32InteropHelper.TryGetProcessPath(pid);
        return NekoDropDragMatcher.IsDragFloatMeta(exePath, className, titleLen, style, exStyle);
    }

    public void CloakDragFloatWindow(IntPtr hwnd) => _ = TryCloakDragFloatWindow(hwnd);

    private bool TryCloakDragFloatWindow(IntPtr hwnd)
    {
        if (!_floatSuppressionEnabled || hwnd == IntPtr.Zero) return false;
        try
        {
            if (!IsDragFloatWindow(hwnd)) return false;
            int cloak = 1;
            int hr = Win32InteropHelper.DwmSetWindowAttribute(hwnd, Win32InteropHelper.DWMWA_CLOAK, ref cloak, sizeof(int));
            if (hr == 0)
            {
                lock (_cloakSync)
                {
                    if (!_cloakedDragFloats.Contains(hwnd))
                    {
                        if (_cloakedDragFloats.Count >= 32) _cloakedDragFloats.RemoveAt(0);
                        _cloakedDragFloats.Add(hwnd);
                    }
                }
            }
            return true;
        }
        catch { return false; }
    }

    public void CloakExistingDragFloats()
    {
        if (!_floatSuppressionEnabled) return;
        try
        {
            Win32InteropHelper.EnumWindows((hwnd, _) =>
            {
                if (Win32InteropHelper.IsWindowVisible(hwnd))
                {
                    CloakDragFloatWindow(hwnd);
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
    }

    public void UncloakDragFloats()
    {
        List<IntPtr> hwnds;
        lock (_cloakSync)
        {
            if (_cloakedDragFloats.Count == 0) return;
            hwnds = [.. _cloakedDragFloats];
            _cloakedDragFloats.Clear();
        }
        int uncloak = 0;
        foreach (IntPtr hwnd in hwnds)
        {
            if (hwnd == IntPtr.Zero) continue;
            try
            {
                if (Win32InteropHelper.IsWindow(hwnd))
                {
                    _ = Win32InteropHelper.DwmSetWindowAttribute(hwnd, Win32InteropHelper.DWMWA_CLOAK, ref uncloak, sizeof(int));
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// Detects an active external OS file drag by checking for a visible SysDragImage or DragImage
    /// window owned by another process (only called while VK_LBUTTON is held — zero idle polling).
    /// </summary>
    public static bool IsExternalOsFileDragVisible()
    {
        try
        {
            uint selfPid = (uint)Environment.ProcessId;
            ReadOnlySpan<string> classes = ["SysDragImage", "DragImage"];
            foreach (string cls in classes)
            {
                IntPtr hwnd = IntPtr.Zero;
                while ((hwnd = Win32InteropHelper.FindWindowExW(IntPtr.Zero, hwnd, cls, null)) != IntPtr.Zero)
                {
                    if (!Win32InteropHelper.IsWindowVisible(hwnd)) continue;
                    _ = Win32InteropHelper.GetWindowThreadProcessId(hwnd, out uint pid);
                    if (pid != 0 && pid != selfPid) return true;
                }
            }
        }
        catch { }
        return false;
    }

    private void InstallDragFloatShowHook()
    {
        if (_floatShowHook != IntPtr.Zero) return;
        try
        {
            _floatShowProc = OnDragFloatShowEvent;
            if (!_floatShowPin.IsAllocated)
            {
                _floatShowPin = GCHandle.Alloc(_floatShowProc);
            }
            _floatShowHook = Win32InteropHelper.SetWinEventHook(
                Win32InteropHelper.EVENT_OBJECT_SHOW,
                Win32InteropHelper.EVENT_OBJECT_SHOW,
                IntPtr.Zero,
                _floatShowProc,
                0,
                0,
                Win32InteropHelper.WINEVENT_OUTOFCONTEXT | Win32InteropHelper.WINEVENT_SKIPOWNPROCESS);
            if (_floatShowHook == IntPtr.Zero && _floatShowPin.IsAllocated)
            {
                _floatShowPin.Free();
                _floatShowProc = null;
            }
        }
        catch
        {
            if (_floatShowHook == IntPtr.Zero && _floatShowPin.IsAllocated)
            {
                _floatShowPin.Free();
                _floatShowProc = null;
            }
        }
    }

    private void UninstallDragFloatShowHook()
    {
        if (_floatShowHook != IntPtr.Zero)
        {
            _ = Win32InteropHelper.UnhookWinEvent(_floatShowHook);
            _floatShowHook = IntPtr.Zero;
        }
        if (_floatShowPin.IsAllocated)
        {
            _floatShowPin.Free();
        }
        _floatShowProc = null;
    }

    private void OnDragFloatShowEvent(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (!_floatSuppressionEnabled || idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero) return;
        if (TryCloakDragFloatWindow(hwnd))
        {
            DragFloatDetected?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        _floatSuppressionEnabled = false;
        UninstallDragFloatShowHook();
        UncloakDragFloats();
        try
        {
            _pluginCts?.Cancel();
            _pluginListener?.Stop();
            _pluginCts?.Dispose();
        }
        catch { }
        _pluginListener = null;
        _pluginCts = null;
    }
}
