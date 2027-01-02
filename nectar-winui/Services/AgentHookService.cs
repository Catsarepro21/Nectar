using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Nectar.WinUI.Services;

public enum AgentSessionVisualState
{
    Hidden = 0,
    Working = 1,
    WaitingApproval = 2,
    Done = 3
}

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

    private volatile int _activeTaskCount;
    private volatile int _pendingApprovalFlag;
    private string _lastAgentName = string.Empty;
    private string _lastAgentStatus = string.Empty;

    private volatile int _visualState;
    public DateTimeOffset LastEventUtc { get; private set; } = DateTimeOffset.MinValue;

    public bool IsTaskRunning => _activeTaskCount > 0;
    public bool HasPendingApproval => _pendingApprovalFlag > 0;
    public string LastAgentName => _lastAgentName;
    public string LastAgentStatus => _lastAgentStatus;
    public AgentSessionVisualState VisualState => (AgentSessionVisualState)_visualState;

    public static AgentSessionVisualState ResolveVisualState(AgentHookEvent? ev)
    {
        if (ev is null) return AgentSessionVisualState.Hidden;
        string s = (ev.Status ?? string.Empty).Trim().ToLowerInvariant();
        if (ev.RequiresApproval || s.Contains("approv") || s.Contains("wait") || s.Contains("input") || s.Contains("confirm"))
            return AgentSessionVisualState.WaitingApproval;
        if (IsRunningEvent(ev))
            return AgentSessionVisualState.Working;
        if (s is "done" or "complete" or "completed" or "finished" or "success" or "succeeded")
            return AgentSessionVisualState.Done;
        return AgentSessionVisualState.Hidden;
    }

    public void ApplyEventForState(AgentHookEvent ev)
    {
        _lastAgentName = ev.Agent ?? string.Empty;
        _lastAgentStatus = ev.Status ?? string.Empty;
        LastEventUtc = DateTimeOffset.UtcNow;
        var visual = ResolveVisualState(ev);
        Interlocked.Exchange(ref _visualState, (int)visual);
        if (IsRunningEvent(ev))
        {
            Interlocked.Exchange(ref _activeTaskCount, 1);
            Interlocked.Exchange(ref _pendingApprovalFlag, ev.RequiresApproval || visual == AgentSessionVisualState.WaitingApproval ? 1 : 0);
        }
        else
        {
            Interlocked.Exchange(ref _activeTaskCount, 0);
            Interlocked.Exchange(ref _pendingApprovalFlag, 0);
        }
    }

    public static bool IsRunningEvent(AgentHookEvent ev)
    {
        if (ev.RequiresApproval) return true;
        string s = (ev.Status ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(s)) return false;
        if (s is "done" or "complete" or "completed" or "error" or "failed" or "idle" or "cancelled" or "canceled" or "stop" or "stopped")
            return false;
        return s.Contains("run") || s.Contains("work") || s.Contains("think") ||
               s.Contains("build") || s.Contains("wait") || s.Contains("approv") ||
               s.Contains("progress") || s.Contains("busy");
    }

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
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(ct);

                using var requestDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                requestDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                string? line = await ReadBoundedLineAsync(server, maxBytes: 8192, requestDeadline.Token);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    var ev = ParseAgentEvent(line);
                    if (ev is not null)
                    {
                        ApplyEventForState(ev);
                        AgentEventReceived?.Invoke(this, ev);
                        byte[] ack = Encoding.UTF8.GetBytes("{\"ok\":true}\n");
                        await server.WriteAsync(ack, requestDeadline.Token);
                        await server.FlushAsync(requestDeadline.Token);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) { /* timed-out client; accept the next one */ }
            catch
            {
                try { await Task.Delay(500, ct); } catch { break; }
            }
        }
    }

    internal static async Task<string?> ReadBoundedLineAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var oneByte = new byte[1];
        using var ms = new MemoryStream(Math.Min(maxBytes, 1024));
        int bytesRead = 0;
        while (bytesRead < maxBytes)
        {
            int n = await stream.ReadAsync(oneByte.AsMemory(0, 1), ct);
            if (n == 0) break;
            bytesRead++;
            byte b = oneByte[0];
            if (b == 0x0A) break;
            if (b != 0x0D) ms.WriteByte(b);
        }
        if (ms.Length == 0 || bytesRead >= maxBytes) return null;
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _listenerTask?.Wait(150); } catch { }
        try { _cts?.Dispose(); } catch { }
    }
}
