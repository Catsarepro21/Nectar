// SPDX-License-Identifier: GPL-2.0-only
// Original adapter for the separate NekoDrop WPF client, not linked into Nectar.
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
    private const int NectarRequestLimit = 4096;
    private const int NectarResponseLimit = 65536;
    private bool _nectarPickerOpen;
    private long _nectarLastActionMs;

    private void StartNectarBridge()
    {
        if (!_startArgs.Contains("--nectar-bridge") || _nectarBridgeTask is not null) return;
        _nectarBridgeLifetime = new CancellationTokenSource();
        var token = _nectarBridgeLifetime.Token;
        _nectarBridgeTask = Task.Run(() => NectarBridgeLoop(token), token);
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
        while (!stop.IsCancellationRequested)
        {
            try
            {
                // One user-session client at a time. Never expose the privileged radio pipe.
                using var pipe = new NamedPipeServerStream(NectarBridgePipe, PipeDirection.InOut,
                    1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var ct = deadline.Token;
                var line = await ReadNectarRequest(pipe, ct);
                if (line is null) continue;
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
                        // Read-only model access or an explicit visible native send window.
                        // No external file-path execution, acceptance, settings or radio commands.
                        reply = await Dispatcher.InvokeAsync<object>(() =>
                        {
                            if (_quitting || ct.IsCancellationRequested) return new { ok = false, error = "closing" };
                            if (command == "snapshot") return NectarBridgeSnapshot();
                            var now = Environment.TickCount64;
                            if (_nectarLastActionMs != 0 && now - _nectarLastActionMs < 1500) return new { ok = false, error = "action-rate-limited" };
                            _nectarLastActionMs = now;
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
                            return new { ok = false, error = "unsupported-command" };
                        }, System.Windows.Threading.DispatcherPriority.Normal, ct).Task;
                    }
                }
                var bytes = JsonSerializer.SerializeToUtf8Bytes(reply);
                if (bytes.Length > NectarResponseLimit - 1) continue;
                await pipe.WriteAsync(bytes.AsMemory(), ct);
                await pipe.WriteAsync(new byte[] { 10 }.AsMemory(), ct);
                await pipe.FlushAsync(ct);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { }
            catch (JsonException) { }
            catch (IOException) { if (!stop.IsCancellationRequested) await Task.Delay(250, stop); }
            catch (UnauthorizedAccessException) { return; }
            finally { if (!stop.IsCancellationRequested) await Task.Delay(150, stop); }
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
        catch (Exception)
        {
            if (!_quitting) System.Windows.MessageBox.Show("NekoDrop could not start this transfer.", "Nectar Drop", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _nectarPickerOpen = false; }
    }

    private static string NectarBound(string value, int limit) => value.Length <= limit ? value : value[..limit];

    private object NectarBridgeSnapshot() => new
    {
        ok = true,
        version = 1,
        // Deliberately not the unfinished supervisor transfer schema.
        capabilities = new[] { "snapshot", "open-send", "open-receive", "send-to" },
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
