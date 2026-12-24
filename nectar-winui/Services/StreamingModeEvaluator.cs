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
    private readonly int _disconnectDebouncePolls;

    public StreamingModeStateMachine(int disconnectDebouncePolls = 2)
    {
        _disconnectDebouncePolls = Math.Max(1, disconnectDebouncePolls);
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
