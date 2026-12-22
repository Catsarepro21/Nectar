using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Nectar.WinUI.Services;

public sealed record AgentHookEvent(
    string Agent,
    string Status,
    string Detail,
    string? RequestId,
    bool RequiresApproval);

/// <summary>
/// Event-driven local Named Pipe listener (`Nectar.AgentHook.v1`) for AI coding agents
/// (Claude Code, Codex CLI, Cursor, etc.). Strictly 0% idle CPU and 0 B/s idle disk I/O —
/// sleeps blocked in WaitForConnectionAsync until a CLI hook script sends a single JSON line.
/// </summary>
public sealed class AgentHookService : IDisposable
{
    public const string PipeName = "Nectar.AgentHook.v1";

    private CancellationTokenSource? _cts;
    private Task? _listenerTask;
    private bool _disposed;

    public event EventHandler<AgentHookEvent>? AgentEventReceived;

    public static AgentHookEvent? ParseAgentEvent(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string agent = root.TryGetProperty("agent", out var aEl) && !string.IsNullOrWhiteSpace(aEl.GetString())
                ? aEl.GetString()!.Trim()
                : "AI Agent";
            string status = root.TryGetProperty("status", out var sEl) && !string.IsNullOrWhiteSpace(sEl.GetString())
                ? sEl.GetString()!.Trim()
                : "Update";
            string detail = root.TryGetProperty("detail", out var dEl)
                ? (dEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            string? reqId = root.TryGetProperty("requestId", out var rEl) ? rEl.GetString()?.Trim() : null;
            bool requiresApproval = root.TryGetProperty("requiresApproval", out var apEl) && apEl.ValueKind == JsonValueKind.True;

            return new AgentHookEvent(agent, status, detail, reqId, requiresApproval);
        }
        catch
        {
            return null;
        }
    }

    public void Start()
    {
        if (_disposed || _listenerTask is not null) return;
        _cts = new CancellationTokenSource();
        _listenerTask = Task.Run(() => RunPipeLoopAsync(_cts.Token));
    }

    private async Task RunPipeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 2,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct);

                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                string? line = await reader.ReadLineAsync(ct);
                if (!string.IsNullOrWhiteSpace(line) && line.Length <= 8192)
                {
                    var ev = ParseAgentEvent(line);
                    if (ev is not null)
                    {
                        AgentEventReceived?.Invoke(this, ev);
                        byte[] ack = Encoding.UTF8.GetBytes("{\"ok\":true}\n");
                        await server.WriteAsync(ack, ct);
                        await server.FlushAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try { await Task.Delay(500, ct); } catch { break; }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
    }
}
