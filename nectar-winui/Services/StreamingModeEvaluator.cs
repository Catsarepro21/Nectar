namespace Nectar.WinUI.Services;

public sealed record DisplayModeSnapshot(
    string DeviceName,
    string DeviceString,
    int Width,
    int Height,
    int RefreshRateHz,
    bool IsPrimary);

public sealed record StreamingSessionEvaluation(
    bool IsStreaming,
    bool SunshineRunning,
    bool ActiveSessionConfirmed,
    bool VirtualDisplayActive,
    string Reason,
    string? ActiveVirtualDisplayName = null);

/// <summary>
/// Platform-neutral Sunshine / Moonlight streaming evaluator shared by StreamingModeService
/// and xUnit tests. Requires a confirmed active remote stream session (not merely a background
/// Sunshine service + permanently-enabled virtual display) so desktop use never triggers
/// false Streaming/Gaming mode. Never modifies Windows display settings.
/// </summary>
public static class StreamingModeEvaluator
{
    public static string GetOptionalPrepCommandSnippet() =>
        """[{"do":"powershell -NoProfile -Command \"$d = Join-Path $env:LOCALAPPDATA 'Nectar'; New-Item -ItemType Directory -Force -Path $d | Out-Null; Set-Content -Path (Join-Path $d 'sunshine-session.flag') -Value 'active'\"","undo":"powershell -NoProfile -Command \"Remove-Item -Path (Join-Path $env:LOCALAPPDATA 'Nectar\\sunshine-session.flag') -ErrorAction SilentlyContinue\""}]""";

    private static readonly string[] VirtualDisplayTokens =
    [
        "IddSampleDriver",
        "SudoVDA",
        "Virtual Display",
        "MikeTheTech",
        "VDD",
        "Parsec Virtual",
        "Sunshine"
    ];

    public static bool IsVirtualDisplayAdapter(string? deviceString)
    {
        if (string.IsNullOrWhiteSpace(deviceString)) return false;
        foreach (string token in VirtualDisplayTokens)
        {
            if (deviceString.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static StreamingSessionEvaluation Evaluate(
        bool sunshineRunning,
        bool activeStreamSessionConfirmed,
        IReadOnlyList<DisplayModeSnapshot> displays)
    {
        var vdd = displays.FirstOrDefault(d => IsVirtualDisplayAdapter(d.DeviceString));
        bool vddActive = vdd is not null;

        if (!sunshineRunning && !activeStreamSessionConfirmed)
        {
            return new StreamingSessionEvaluation(
                IsStreaming: false,
                SunshineRunning: false,
                ActiveSessionConfirmed: false,
                VirtualDisplayActive: vddActive,
                Reason: "Sunshine not running",
                ActiveVirtualDisplayName: vdd?.DeviceName);
        }

        if (!activeStreamSessionConfirmed)
        {
            return new StreamingSessionEvaluation(
                IsStreaming: false,
                SunshineRunning: sunshineRunning,
                ActiveSessionConfirmed: false,
                VirtualDisplayActive: vddActive,
                Reason: vddActive
                    ? $"Sunshine in standby (virtual display {vdd!.DeviceString} present, no active remote stream)"
                    : "Sunshine in standby (no active remote stream)",
                ActiveVirtualDisplayName: vdd?.DeviceName);
        }

        string reason = vddActive
            ? $"Active Sunshine stream on {vdd!.DeviceString} ({vdd.Width}x{vdd.Height}@{vdd.RefreshRateHz}Hz)"
            : "Active Sunshine remote streaming session";

        return new StreamingSessionEvaluation(
            IsStreaming: true,
            SunshineRunning: sunshineRunning,
            ActiveSessionConfirmed: true,
            VirtualDisplayActive: vddActive,
            Reason: reason,
            ActiveVirtualDisplayName: vdd?.DeviceName);
    }
}

/// <summary>
/// Debounced streaming state machine that tracks Streaming Mode transitions,
/// handles brief reconnects cleanly, and reports when Nectar should suppress overlays
/// and restore its prior state on disconnect.
/// </summary>
public sealed class StreamingModeStateMachine
{
    private bool _isStreaming;
    private int _consecutiveInactivePolls;
    private int _disconnectDebouncePolls;

    public StreamingModeStateMachine(int disconnectDebouncePolls = 2)
    {
        _disconnectDebouncePolls = Math.Max(1, disconnectDebouncePolls);
    }

    public int DisconnectDebouncePolls => _disconnectDebouncePolls;

    public void SetDisconnectDebouncePolls(int polls)
    {
        _disconnectDebouncePolls = Math.Max(1, polls);
    }

    public bool IsStreaming => _isStreaming;

    public (bool Changed, bool IsStreaming) Update(StreamingSessionEvaluation eval)
    {
        if (eval.IsStreaming)
        {
            _consecutiveInactivePolls = 0;
            if (!_isStreaming)
            {
                _isStreaming = true;
                return (true, true);
            }
            return (false, true);
        }

        if (!_isStreaming)
        {
            _consecutiveInactivePolls = 0;
            return (false, false);
        }

        _consecutiveInactivePolls++;
        if (_consecutiveInactivePolls >= _disconnectDebouncePolls)
        {
            _isStreaming = false;
            _consecutiveInactivePolls = 0;
            return (true, false);
        }

        return (false, true);
    }
}

/// <summary>
/// Incremental, zero-config reader for Sunshine's sunshine.log that parses exact
/// session lifecycle markers ("CLIENT CONNECTED" / "CLIENT DISCONNECTED") while
/// tracking file offset and log truncation/rotation cleanly.
/// </summary>
public sealed class SunshineLogSessionTracker
{
    private long _lastOffset;
    private bool _isClientConnected;
    private string? _lastEventMarker;

    public bool IsClientConnected => _isClientConnected;
    public string? LastEventMarker => _lastEventMarker;

    public void Reset()
    {
        _lastOffset = 0;
        _isClientConnected = false;
        _lastEventMarker = null;
    }

    public bool FeedLines(IEnumerable<string> lines)
    {
        foreach (string raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (raw.Contains("CLIENT CONNECTED", StringComparison.OrdinalIgnoreCase))
            {
                _isClientConnected = true;
                _lastEventMarker = "CLIENT CONNECTED";
            }
            else if (raw.Contains("CLIENT DISCONNECTED", StringComparison.OrdinalIgnoreCase))
            {
                _isClientConnected = false;
                _lastEventMarker = "CLIENT DISCONNECTED";
            }
        }
        return _isClientConnected;
    }

    public bool PollFile(string? logPath)
    {
        if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
        {
            return _isClientConnected;
        }

        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < _lastOffset)
            {
                // Log rotated or truncated
                _lastOffset = 0;
                _isClientConnected = false;
            }

            if (_lastOffset == 0 && fs.Length > 65_536)
            {
                // First read on a large existing log: seek to last 64 KB
                fs.Seek(-65_536, SeekOrigin.End);
            }
            else
            {
                fs.Seek(_lastOffset, SeekOrigin.Begin);
            }

            using var reader = new StreamReader(fs, leaveOpen: true);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
            {
                lines.Add(line);
            }
            _lastOffset = fs.Position;
            FeedLines(lines);
        }
        catch { }
        return _isClientConnected;
    }
}
