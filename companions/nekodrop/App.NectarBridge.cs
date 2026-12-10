// SPDX-License-Identifier: GPL-2.0-only
// Original adapter for the separate NekoDrop WPF client, not linked into Nectar.
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace NekoDrop;

public sealed partial class App
{
    private CancellationTokenSource? _nectarBridgeLifetime;
    private Task? _nectarBridgeTask;
    private const string NectarBridgePipe = "nekodrop-nectar-v1";
    private const int NectarRequestLimit = 32768;
    private const int NectarMaxHandoffFiles = 50;
    private const int NectarResponseLimit = 65536;
    private bool _nectarPickerOpen;

    private bool NectarManaged => _startArgs.Contains("--nectar-managed-parent");

    internal static bool TryParseNectarParentArgs(string[] args, out int pid, out long expectedStartTicks)
    {
        pid = 0;
        expectedStartTicks = 0;
        int pidIndex = Array.IndexOf(args, "--nectar-managed-parent");
        int startIndex = Array.IndexOf(args, "--nectar-managed-parent-start");
        if (pidIndex < 0 || pidIndex + 1 >= args.Length) return false;
        if (startIndex < 0 || startIndex + 1 >= args.Length) return false;
        if (!int.TryParse(args[pidIndex + 1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out pid) || pid <= 0)
            return false;
        if (!long.TryParse(args[startIndex + 1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out expectedStartTicks) || expectedStartTicks <= 0)
            return false;
        return true;
    }

    internal static bool IsMatchingParentStartTime(long actualStartTicks, long expectedStartTicks) =>
        expectedStartTicks > 0 && actualStartTicks == expectedStartTicks;

    private void RequestManagedExit(CancellationToken stop)
    {
        if (stop.IsCancellationRequested) return;
        _ = Dispatcher.BeginInvoke(new Action(Quit));
        // Fallback if a modal dialog (OpenFileDialog / MessageBox) blocks the WPF UI thread.
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(3), stop); }
            catch (OperationCanceledException) { return; }
            if (!stop.IsCancellationRequested)
                Environment.Exit(0);
        });
    }

    private void WatchNectarParent(CancellationToken stop)
    {
        if (!NectarManaged) return;
        if (!TryParseNectarParentArgs(_startArgs, out int pid, out long expectedStartTicks))
        {
            RequestManagedExit(stop);
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                using var parent = Process.GetProcessById(pid);
                long actualStartTicks = parent.StartTime.ToFileTimeUtc();
                if (!IsMatchingParentStartTime(actualStartTicks, expectedStartTicks))
                {
                    RequestManagedExit(stop);
                    return;
                }
                await parent.WaitForExitAsync(stop);
            }
            catch (OperationCanceledException) { return; }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            RequestManagedExit(stop);
        });
    }

    private void TriggerManagedFatalExit(CancellationToken stop)
    {
        if (NectarManaged && !stop.IsCancellationRequested)
            _ = Dispatcher.BeginInvoke(new Action(Quit));
    }

    private static NamedPipeServerStream CreateNectarBridgePipe() =>
        new NamedPipeServerStream(
            NectarBridgePipe,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private void StartNectarBridge()
    {
        if (!_startArgs.Contains("--nectar-bridge") || _nectarBridgeTask is not null) return;
        _nectarBridgeLifetime = new CancellationTokenSource();
        var token = _nectarBridgeLifetime.Token;
        _nectarBridgeTask = Task.Run(() => NectarBridgeLoop(token), token);
        _ = _nectarBridgeTask.ContinueWith(
            _ => TriggerManagedFatalExit(token),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
        WatchNectarParent(token);
    }

    private async Task StopNectarBridgeAsync()
    {
        var lifetime = _nectarBridgeLifetime;
        var worker = _nectarBridgeTask;
        if (lifetime is null) return;
        lifetime.Cancel();
        try { if (worker is not null) await worker; }
        catch (OperationCanceledException) { }
        finally {
            lifetime.Dispose();
            _nectarBridgeLifetime = null;
            _nectarBridgeTask = null;
        }
    }

    private async Task NectarBridgeLoop(CancellationToken stop)
    {
        NamedPipeServerStream? pipe = null;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                bool recreatePipe = false;
                try
                {
                    // Reuse a single user-session pipe instance to avoid disconnect/recreate races.
                    // Never expose the privileged radio pipe.
                    pipe ??= CreateNectarBridgePipe();
                    await pipe.WaitForConnectionAsync(stop);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    var ct = deadline.Token;
                    var line = await ReadNectarRequest(pipe, ct);
                    if (line is not null)
                    {
                        object reply;
                        using (var json = JsonDocument.Parse(line))
                        {
                            var root = json.RootElement;
                            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("do", out var op) || op.ValueKind != JsonValueKind.String)
                                reply = new { ok = false, error = "invalid-request" };
                            else
                            {
                                string? command = op.GetString();
                                string? peerId = root.TryGetProperty("peer", out var peer) && peer.ValueKind == JsonValueKind.String ? peer.GetString() : null;
                                List<string>? rawPaths = null;
                                if (root.TryGetProperty("paths", out var pathsProp) && pathsProp.ValueKind == JsonValueKind.Array)
                                {
                                    rawPaths = new List<string>();
                                    foreach (var item in pathsProp.EnumerateArray())
                                    {
                                        if (item.ValueKind != JsonValueKind.String || rawPaths.Count >= NectarMaxHandoffFiles) { rawPaths = null; break; }
                                        var p = item.GetString();
                                        if (string.IsNullOrWhiteSpace(p) || p.Length > 1024) { rawPaths = null; break; }
                                        rawPaths.Add(p);
                                    }
                                }
                                // Read-only model access or an explicit visible native send window.
                                // No external file-path execution, acceptance, settings or radio commands.
                                reply = await Dispatcher.InvokeAsync<object>(() =>
                                {
                                    if (_quitting || ct.IsCancellationRequested) return new { ok = false, error = "closing" };
                                    if (command == "snapshot") return NectarBridgeSnapshot();
                                    if (command == "open-send")
                                    {
                                        ShowSendWindow();
                                        return new { ok = true, version = 1, opened = true };
                                    }
                                    if (command == "open-receive")
                                    {
                                        ShowWindow();
                                        return new { ok = true, version = 1, opened = true };
                                    }
                                    if (command == "send-to" && peerId is { Length: > 0 and <= 256 })
                                    {
                                        if (_nectarPickerOpen) return new { ok = false, error = "file-picker-busy" };
                                        var target = Model.Devices.FirstOrDefault(d => d.Id == peerId && !d.ForAsk && !d.Stale && !d.Busy);
                                        if (target is null) return new { ok = false, error = "device-unavailable" };
                                        _nectarPickerOpen = true;
                                        // Native file chooser and native confirmation are required; paths never come from IPC.
                                        _ = Dispatcher.BeginInvoke(new Action(() => NectarPickAndSend(peerId)));
                                        return new { ok = true, version = 1, opened = true };
                                    }
                                    if (command == "send-files" && peerId is { Length: > 0 and <= 256 } && rawPaths is { Count: > 0 and <= NectarMaxHandoffFiles })
                                    {
                                        if (_nectarPickerOpen) return new { ok = false, error = "file-picker-busy" };
                                        var target = Model.Devices.FirstOrDefault(d => d.Id == peerId && !d.ForAsk && !d.Stale && !d.Busy);
                                        if (target is null) return new { ok = false, error = "device-unavailable" };
                                        _nectarPickerOpen = true;
                                        var handoffPaths = rawPaths.ToList();
                                        _ = Dispatcher.BeginInvoke(new Action(() => NectarSendFiles(peerId, handoffPaths)));
                                        return new { ok = true, version = 1, opened = true };
                                    }
                                    return new { ok = false, error = "unsupported-command" };
                                }, System.Windows.Threading.DispatcherPriority.Normal, ct).Task;
                            }
                        }
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(reply);
                        if (bytes.Length <= NectarResponseLimit - 1)
                        {
                            await pipe.WriteAsync(bytes.AsMemory(), ct);
                            await pipe.WriteAsync(new byte[] { 10 }.AsMemory(), ct);
                            await pipe.FlushAsync(ct);
                            // The Rust client closes after reading the complete response. Avoid
                            // DisconnectNamedPipe discarding bytes before that read completes.
                            using var closeDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            closeDeadline.CancelAfter(TimeSpan.FromMilliseconds(500));
                            var trailing = new byte[1];
                            if (await pipe.ReadAsync(trailing.AsMemory(), closeDeadline.Token) != 0)
                                recreatePipe = true;
                        }
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (OperationCanceledException) { recreatePipe = true; }
                catch (JsonException) { }
                catch (IOException) { recreatePipe = true; if (!stop.IsCancellationRequested) await Task.Delay(100, stop); }
                catch (ObjectDisposedException) { recreatePipe = true; }
                catch (UnauthorizedAccessException)
                {
                    TriggerManagedFatalExit(stop);
                    return;
                }
                catch (Exception)
                {
                    TriggerManagedFatalExit(stop);
                    return;
                }
                finally
                {
                    if (pipe is not null)
                    {
                        if (recreatePipe)
                        {
                            pipe.Dispose();
                            pipe = null;
                        }
                        else
                        {
                            try { pipe.Disconnect(); }
                            catch (IOException) { pipe.Dispose(); pipe = null; }
                            catch (ObjectDisposedException) { pipe = null; }
                            catch (InvalidOperationException) { pipe.Dispose(); pipe = null; }
                        }
                    }
                }
            }
        }
        finally
        {
            pipe?.Dispose();
        }
    }

    private static async Task<byte[]?> ReadNectarRequest(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[NectarRequestLimit];
        var one = new byte[1];
        for (int i = 0; i < buffer.Length; i++)
        {
            if (await stream.ReadAsync(one.AsMemory(), ct) != 1) return null;
            if (one[0] == 10) return buffer[..i];
            buffer[i] = one[0];
        }
        return null;
    }

    private void NectarPickAndSend(string peerId)
    {
        try
        {
            if (_quitting) return;
            var target = Model.Devices.FirstOrDefault(d => d.Id == peerId && !d.ForAsk && !d.Stale && !d.Busy);
            if (target is null) return;
            var picker = new Microsoft.Win32.OpenFileDialog { Multiselect = true, CheckFileExists = true, Title = "Nectar Drop: choose files" };
            if (picker.ShowDialog() != true || _quitting) return;
            var paths = picker.FileNames;
            if (paths.Length is < 1 or > 100) return;
            target = Model.Devices.FirstOrDefault(d => d.Id == peerId && !d.ForAsk && !d.Stale && !d.Busy);
            if (target is null) return;
            // Device labels are untrusted display text; remove control characters.
            var name = NectarBound(new string(target.Name.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray()), 96);
            if (System.Windows.MessageBox.Show($"Send {paths.Length} selected file(s) to {name}?", "Nectar Drop", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (_quitting) return;
            var live = Model.Devices.FirstOrDefault(d => d.Id == peerId && !d.ForAsk && !d.Stale && !d.Busy);
            if (live is not null && ReferenceEquals(live, target)) SendFilesTo([live], paths);
        }
        finally { _nectarPickerOpen = false; }
    }

    internal static string? NectarHandoffPath(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length is 0 or > 1024 || trimmed.Any(char.IsControl)) return null;
        if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(trimmed)) return null;
        try
        {
            var full = Path.GetFullPath(trimmed);
            if (full.StartsWith("\\\\", StringComparison.Ordinal)) return null;
            var attrs = File.GetAttributes(full);
            return (attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 ? full : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private void NectarSendFiles(string peerId, List<string> rawPaths)
    {
        try
        {
            if (_quitting) return;
            var validated = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in rawPaths)
            {
                var full = NectarHandoffPath(raw);
                if (full is null)
                {
                    ShowUnavailableHandoff();
                    return;
                }
                if (seen.Add(full)) validated.Add(full);
            }
            if (validated.Count is < 1 or > NectarMaxHandoffFiles) return;
            var target = Model.Devices.FirstOrDefault(d => d.Id == peerId && !d.ForAsk && !d.Stale && !d.Busy);
            if (target is null) return;
            var name = NectarBound(new string(target.Name.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray()), 96);
            var preview = string.Join(", ", validated.Take(3).Select(p => NectarBound(new string(System.IO.Path.GetFileName(p).Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray()), 64)));
            if (System.Windows.MessageBox.Show($"Send {validated.Count} dropped file(s) ({preview}) to {name}?", "Nectar Drop", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (_quitting) return;
            if (validated.Any(path => NectarHandoffPath(path) is null))
            {
                ShowUnavailableHandoff();
                return;
            }
            var live = Model.Devices.FirstOrDefault(d => d.Id == peerId && !d.ForAsk && !d.Stale && !d.Busy);
            if (live is not null && ReferenceEquals(live, target)) SendFilesTo([live], validated.ToArray());
        }
        finally { _nectarPickerOpen = false; }
    }

    private static void ShowUnavailableHandoff() => System.Windows.MessageBox.Show(
        "A dropped file is unavailable. Select the files again and retry.",
        "Nectar Drop", MessageBoxButton.OK, MessageBoxImage.Warning, MessageBoxResult.OK);

    private static string NectarBound(string value, int limit) => value.Length <= limit ? value : value[..limit];

    private object NectarBridgeSnapshot() => new
    {
        ok = true,
        version = 1,
        // Deliberately not the unfinished supervisor transfer schema.
        capabilities = new[] { "snapshot", "open-send", "open-receive", "send-to", "send-files" },
        state = NectarBound(Model.Air, 32),
        looking = Model.Looking,
        devices = Model.Devices.Where(d => !d.ForAsk && !d.Stale).Take(64).Select(d => new
        {
            id = NectarBound(d.Id, 256),
            name = NectarBound(d.Name, 96),
            model = NectarBound(d.Model, 96),
            protocol = NectarBound(d.Protocol, 32),
            busy = d.Busy,
            state = NectarBound(d.State, 32),
            progress = double.IsFinite(d.Progress) ? d.Progress : 0
        }).ToArray(),
        pendingIncomingCount = Math.Min(Model.Requests.Count, 64)
    };
}
