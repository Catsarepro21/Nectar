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

    private static string NectarBound(string value, int limit) => value.Length <= limit ? value : value[..limit];

    private object NectarBridgeSnapshot() => new
    {
        ok = true,
        version = 1,
        // Deliberately not the unfinished supervisor transfer schema.
        capabilities = new[] { "snapshot", "open-send" },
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
        pendingIncomingCount = Model.Requests.Count
    };
}
