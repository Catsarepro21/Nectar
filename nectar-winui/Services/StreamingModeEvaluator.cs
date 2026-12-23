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
    bool VirtualDisplayActive,
    string Reason,
    string? ActiveVirtualDisplayName = null);

/// <summary>
/// Platform-neutral Sunshine / Moonlight streaming & virtual display evaluator
/// shared by StreamingModeService and xUnit tests. Never modifies display settings.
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
        IReadOnlyList<DisplayModeSnapshot> displays,
        bool moonlightClientRunning = false)
    {
        if (moonlightClientRunning)
        {
            return new StreamingSessionEvaluation(
                IsStreaming: true,
                SunshineRunning: sunshineRunning,
                VirtualDisplayActive: false,
                Reason: "Moonlight client active");
        }

        if (!sunshineRunning)
        {
            return new StreamingSessionEvaluation(
                IsStreaming: false,
                SunshineRunning: false,
                VirtualDisplayActive: false,
                Reason: "Sunshine not running");
        }

        var vdd = displays.FirstOrDefault(d => IsVirtualDisplayAdapter(d.DeviceString));
        if (vdd is not null)
        {
            return new StreamingSessionEvaluation(
                IsStreaming: true,
                SunshineRunning: true,
                VirtualDisplayActive: true,
                Reason: $"Sunshine active with virtual display ({vdd.DeviceString}, {vdd.Width}x{vdd.Height}@{vdd.RefreshRateHz}Hz)",
                ActiveVirtualDisplayName: vdd.DeviceName);
        }

        // Secondary heuristic: Sunshine running and primary display switched to a 60 Hz 1080p stream target
        // while a higher-refresh physical monitor (>=120 Hz) is absent from primary.
        var primary = displays.FirstOrDefault(d => d.IsPrimary);
        bool hasHighRefreshPrimary = primary is not null && primary.RefreshRateHz >= 120;
        if (primary is not null && !hasHighRefreshPrimary && primary.Width == 1920 && primary.Height == 1080 && primary.RefreshRateHz == 60 && displays.Count > 1)
        {
            return new StreamingSessionEvaluation(
                IsStreaming: true,
                SunshineRunning: true,
                VirtualDisplayActive: true,
                Reason: "Sunshine active on 1080p 60Hz virtual/stream display",
                ActiveVirtualDisplayName: primary.DeviceName);
        }

        return new StreamingSessionEvaluation(
            IsStreaming: false,
            SunshineRunning: true,
            VirtualDisplayActive: false,
            Reason: "Sunshine running in standby (no active virtual display session)");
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
