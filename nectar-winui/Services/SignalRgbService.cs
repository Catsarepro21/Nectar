using System.Diagnostics;
using System.Net.Sockets;

namespace Nectar.WinUI.Services;

public sealed record SignalRgbPreset(string Name, string Url);

public enum SignalRgbMode
{
    Idle = 0,
    Gaming = 1,
    Streaming = 2,
    Custom = 3
}

public sealed record SignalRgbUdpConfig(
    bool Enabled = false,
    string Host = "127.0.0.1",
    int Port = 21324,
    int LedCount = 60,
    string IdleColorHex = "#E5E7EB",
    string GamingColorHex = "#38BDF8",
    string StreamingColorHex = "#818CF8",
    string IdlePresetName = "",
    string GamingPresetName = "",
    string StreamingPresetName = "",
    bool KeepaliveEnabled = true,
    byte TimeoutSeconds = 5);

/// <summary>
/// SignalRGB Free integration supporting local DRGB UDP packets (no Pro-only REST dependency),
/// optional keepalive refresh so DRGB receivers don't revert after timeout, exact custom preset
/// restoration, Nollie controller compatibility via SignalRGB, automatic Idle/Gaming/Streaming
/// transitions, and strict state deduplication.
/// </summary>
public sealed class SignalRgbService : IDisposable
{
    private readonly Func<string, (bool Ok, string Message)>? _uriDispatcher;

    public SignalRgbService(Func<string, (bool Ok, string Message)>? uriDispatcher = null)
    {
        _uriDispatcher = uriDispatcher;
    }
    public const int DefaultUdpPort = 21324;
    private const byte DrgbProtocolId = 0x02;

    private readonly object _sync = new();
    private List<SignalRgbPreset> _presets =
    [
        new("Solid Obsidian", "signalrgb://effect/apply/Solid%20Color"),
        new("Multizone", "signalrgb://effect/apply/Multizone"),
        new("Good Night", "signalrgb://effect/apply/Good%20Night")
    ];
    private SignalRgbUdpConfig _udpConfig = new();
    private SignalRgbMode _currentMode = SignalRgbMode.Idle;
    private SignalRgbMode? _previousModeBeforeOverride;
    private string? _lastCustomPresetUrl;
    private string? _previousCustomPresetUrl;
    // Centralized priority state coordinator: Manual > Streaming > Gaming > Adaptive > Baseline(Custom/Idle)
    private long _manualGeneration;
    private SignalRgbMode? _manualOverrideMode;
    private string? _manualOverridePresetUrl;
    private bool _coordinatorStreamingActive;
    private bool _coordinatorGamingActive;
    private SignalRgbMode? _coordinatorAdaptiveMode;
    private string? _coordinatorAdaptivePresetUrl;
    private SignalRgbMode _baselineMode = SignalRgbMode.Idle;
    private string? _baselineCustomPresetUrl;
    private string? _lastAppliedSignature;
    private byte[]? _lastUdpPacket;
    private Timer? _keepaliveTimer;
    private string _status = "Ready (SignalRGB Free UDP + URI presets)";

    public event EventHandler? PresetsChanged;
    public event EventHandler<SignalRgbMode>? ModeChanged;

    public IReadOnlyList<SignalRgbPreset> Presets
    {
        get { lock (_sync) return [.. _presets]; }
    }

    public SignalRgbUdpConfig UdpConfig
    {
        get { lock (_sync) return _udpConfig; }
    }

    public SignalRgbMode CurrentMode
    {
        get { lock (_sync) return _currentMode; }
    }

    public string? ActiveCustomPresetUrl
    {
        get { lock (_sync) return _lastCustomPresetUrl; }
    }

    public string StatusMessage
    {
        get { lock (_sync) return _status; }
    }

    public void ConfigureUdp(SignalRgbUdpConfig config)
    {
        byte clampedTimeout = config.TimeoutSeconds < 1 ? (byte)5 : config.TimeoutSeconds;
        var sanitized = config with
        {
            Host = string.IsNullOrWhiteSpace(config.Host) ? "127.0.0.1" : config.Host.Trim(),
            Port = config.Port is < 1 or > 65535 ? DefaultUdpPort : config.Port,
            LedCount = Math.Clamp(config.LedCount, 1, 490),
            TimeoutSeconds = clampedTimeout
        };
        lock (_sync)
        {
            _udpConfig = sanitized;
            _lastAppliedSignature = null;
            if (!sanitized.Enabled || !sanitized.KeepaliveEnabled)
            {
                StopKeepaliveLocked();
            }
            _status = sanitized.Enabled
                ? $"UDP active ({sanitized.Host}:{sanitized.Port}, {sanitized.LedCount} LEDs, keepalive {(sanitized.KeepaliveEnabled ? "on" : "off")})"
                : "URI preset mode (UDP disabled)";
        }
        PresetsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetPresets(IEnumerable<SignalRgbPreset> presets)
    {
        var clean = presets
            .Where(p => !string.IsNullOrWhiteSpace(p.Name)
                        && !string.IsNullOrWhiteSpace(p.Url)
                        && p.Url.Trim().StartsWith("signalrgb://", StringComparison.OrdinalIgnoreCase))
            .Select(p => new SignalRgbPreset(p.Name.Trim(), p.Url.Trim()))
            .Take(6)
            .ToList();

        lock (_sync) _presets = clean;
        PresetsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Builds a WLED/SignalRGB Free DRGB UDP packet ([0x02, timeout, R, G, B, ...]).
    /// Works with SignalRGB's free local UDP input and downstream Nollie controllers.
    /// </summary>
    public static byte[] BuildDrgbUdpPacket(byte r, byte g, byte b, int ledCount = 60, byte timeoutSeconds = 5)
    {
        int clamped = Math.Clamp(ledCount, 1, 490);
        byte[] packet = new byte[2 + clamped * 3];
        packet[0] = DrgbProtocolId;
        packet[1] = timeoutSeconds;
        for (int i = 0; i < clamped; i++)
        {
            int offset = 2 + i * 3;
            packet[offset] = r;
            packet[offset + 1] = g;
            packet[offset + 2] = b;
        }
        return packet;
    }

    public static bool TryParseHexRgb(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string clean = hex.Trim().TrimStart('#');
        if (clean.Length != 6) return false;
        return byte.TryParse(clean[0..2], System.Globalization.NumberStyles.HexNumber, null, out r)
            && byte.TryParse(clean[2..4], System.Globalization.NumberStyles.HexNumber, null, out g)
            && byte.TryParse(clean[4..6], System.Globalization.NumberStyles.HexNumber, null, out b);
    }

    public (bool Ok, string Message) SendTestUdpPacket(Action<byte[]>? udpSink = null)
    {
        SignalRgbUdpConfig cfg;
        lock (_sync) cfg = _udpConfig;
        if (!TryParseHexRgb(cfg.GamingColorHex, out byte r, out byte g, out byte b))
        {
            r = 0x38; g = 0xBD; b = 0xF8;
        }
        byte[] packet = BuildDrgbUdpPacket(r, g, b, cfg.LedCount, cfg.TimeoutSeconds);
        if (udpSink is not null)
        {
            udpSink(packet);
            return (true, $"Dispatched {packet.Length}-byte WLED DRGB UDP packet to {cfg.Host}:{cfg.Port} (fire-and-forget; UDP does not confirm hardware receipt)");
        }
        try
        {
            using var client = new UdpClient();
            client.Send(packet, packet.Length, cfg.Host, cfg.Port);
            return (true, $"Dispatched {packet.Length}-byte WLED DRGB UDP packet to {cfg.Host}:{cfg.Port} (fire-and-forget; UDP does not confirm hardware receipt)");
        }
        catch (Exception ex)
        {
            return (false, $"UDP send failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Transitions SignalRGB to Idle, Gaming, or Streaming mode with strict state deduplication.
    /// Returns true if an actual transition occurred, false if already in that state (no-op).
    /// </summary>
    public bool TransitionToMode(SignalRgbMode targetMode, Action<byte[]>? udpSink = null, bool allowUriLaunch = true)
    {
        SignalRgbUdpConfig cfg;
        SignalRgbPreset? matchingPreset = null;
        string colorHex;

        lock (_sync)
        {
            if (_currentMode == targetMode && _lastAppliedSignature is not null)
            {
                return false;
            }

            if ((targetMode == SignalRgbMode.Gaming || targetMode == SignalRgbMode.Streaming)
                && _currentMode != SignalRgbMode.Gaming
                && _currentMode != SignalRgbMode.Streaming)
            {
                _previousModeBeforeOverride = _currentMode;
                _previousCustomPresetUrl = _currentMode == SignalRgbMode.Custom ? _lastCustomPresetUrl : null;
            }

            cfg = _udpConfig;
            colorHex = targetMode switch
            {
                SignalRgbMode.Gaming => cfg.GamingColorHex,
                SignalRgbMode.Streaming => cfg.StreamingColorHex,
                _ => cfg.IdleColorHex
            };

            string presetName = targetMode switch
            {
                SignalRgbMode.Gaming => cfg.GamingPresetName,
                SignalRgbMode.Streaming => cfg.StreamingPresetName,
                _ => cfg.IdlePresetName
            };

            if (!string.IsNullOrWhiteSpace(presetName))
            {
                matchingPreset = _presets.FirstOrDefault(p =>
                    p.Name.Equals(presetName.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            string signature = $"{targetMode}|{cfg.Enabled}|{cfg.Host}:{cfg.Port}|{colorHex}|{matchingPreset?.Url ?? ""}";
            if (string.Equals(_lastAppliedSignature, signature, StringComparison.Ordinal))
            {
                _currentMode = targetMode;
                return false;
            }

            _currentMode = targetMode;
            _lastAppliedSignature = signature;
            _status = $"Mode: {targetMode}";
        }

        if (cfg.Enabled && TryParseHexRgb(colorHex, out byte r, out byte g, out byte b))
        {
            byte[] packet = BuildDrgbUdpPacket(r, g, b, cfg.LedCount, cfg.TimeoutSeconds);
            lock (_sync)
            {
                _lastUdpPacket = packet;
                if (cfg.KeepaliveEnabled && udpSink is null && targetMode != SignalRgbMode.Idle)
                {
                    StartKeepaliveLocked(cfg);
                }
                else
                {
                    StopKeepaliveLocked();
                }
            }

            if (udpSink is not null)
            {
                udpSink(packet);
            }
            else
            {
                SendUdpPacketSafe(cfg.Host, cfg.Port, packet);
            }
        }
        else
        {
            lock (_sync) StopKeepaliveLocked();
        }
        if (allowUriLaunch && matchingPreset is not null)
        {
            var launch = TriggerPreset(matchingPreset.Url, updateCustomState: false);
            if (!launch.Ok)
            {
                lock (_sync)
                {
                    _lastAppliedSignature = null;
                    _status = launch.Message;
                }
                return false;
            }
        }

        ModeChanged?.Invoke(this, targetMode);
        return true;
    }

    /// <summary>
    /// Restores the mode (or exact custom preset) that was active before entering Gaming or Streaming.
    /// If <paramref name="isGamingStillActive"/> is true (e.g. ending Streaming while a game is still running),
    /// transitions cleanly to Gaming instead of prematurely returning to Idle.
    /// </summary>
    public bool RestorePreviousMode(
        Action<byte[]>? udpSink = null,
        bool allowUriLaunch = true,
        bool isGamingStillActive = false)
    {
        if (isGamingStillActive)
        {
            return TransitionToMode(SignalRgbMode.Gaming, udpSink, allowUriLaunch);
        }

        SignalRgbMode restoreTarget;
        string? restoreCustomUrl;
        lock (_sync)
        {
            restoreTarget = _previousModeBeforeOverride ?? SignalRgbMode.Idle;
            restoreCustomUrl = _previousCustomPresetUrl;
            _previousModeBeforeOverride = null;
            _previousCustomPresetUrl = null;
        }

        if (restoreTarget == SignalRgbMode.Custom && !string.IsNullOrWhiteSpace(restoreCustomUrl))
        {
            lock (_sync)
            {
                StopKeepaliveLocked();
                _currentMode = SignalRgbMode.Custom;
                _lastCustomPresetUrl = restoreCustomUrl;
                _lastAppliedSignature = $"Custom|{restoreCustomUrl}";
                _status = "Restored previous custom SignalRGB preset";
            }
            if (allowUriLaunch)
            {
                _ = TriggerPreset(restoreCustomUrl);
            }
            ModeChanged?.Invoke(this, SignalRgbMode.Custom);
            return true;
        }

        return TransitionToMode(restoreTarget, udpSink, allowUriLaunch);
    }

    private void StartKeepaliveLocked(SignalRgbUdpConfig cfg)
    {
        int intervalMs = Math.Clamp((cfg.TimeoutSeconds * 1000) / 2, 1000, 10_000);
        _keepaliveTimer?.Dispose();
        _keepaliveTimer = new Timer(_ =>
        {
            byte[]? pkt;
            string host;
            int port;
            lock (_sync)
            {
                if (!_udpConfig.Enabled || !_udpConfig.KeepaliveEnabled || _lastUdpPacket is null) return;
                pkt = _lastUdpPacket;
                host = _udpConfig.Host;
                port = _udpConfig.Port;
            }
            SendUdpPacketSafe(host, port, pkt);
        }, null, intervalMs, intervalMs);
    }

    private void StopKeepaliveLocked()
    {
        _keepaliveTimer?.Dispose();
        _keepaliveTimer = null;
    }

    private static void SendUdpPacketSafe(string host, int port, byte[] packet)
    {
        try
        {
            using var client = new UdpClient();
            client.Send(packet, packet.Length, host, port);
        }
        catch { }
    }

    public (bool Ok, string Message) TriggerPreset(SignalRgbPreset preset) =>
        TriggerPreset(preset?.Url ?? string.Empty);

    public (bool Ok, string Message) TriggerPreset(string url, bool launchProcess = true, bool updateCustomState = true)
    {
        if (string.IsNullOrWhiteSpace(url) || !url.Trim().StartsWith("signalrgb://", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "URL must start with signalrgb://");
        }

        string safeUrl = EnsureSilentLaunchUrl(url.Trim());
        try
        {
            if (launchProcess)
            {
                if (_uriDispatcher is not null)
                {
                    var dispatched = _uriDispatcher(safeUrl);
                    if (!dispatched.Ok)
                    {
                        lock (_sync) _status = dispatched.Message;
                        return dispatched;
                    }
                }
                else
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = safeUrl,
                        UseShellExecute = true
                    });
                }
            }
            if (!updateCustomState) return (true, "Dispatched SignalRGB preset");
            lock (_sync)
            {
                StopKeepaliveLocked();
                _currentMode = SignalRgbMode.Custom;
                _lastCustomPresetUrl = safeUrl;
                _lastAppliedSignature = $"Custom|{safeUrl}";
                _status = "Triggered custom SignalRGB preset";
            }
            return (true, "Triggered SignalRGB preset");
        }
        catch (Exception ex)
        {
            return (false, $"SignalRGB launch failed: {ex.Message}");
        }
    }

    public static string EnsureSilentLaunchUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        if (url.Contains("-silentlaunch-", StringComparison.OrdinalIgnoreCase)) return url;

        int hashIdx = url.IndexOf('#');
        string head = hashIdx >= 0 ? url[..hashIdx] : url;
        string tail = hashIdx >= 0 ? url[hashIdx..] : string.Empty;
        string sep = head.Contains('?') ? "&" : "?";
        return $"{head}{sep}-silentlaunch-{tail}";
    }

    /// <summary>
    /// Centralized lighting priority resolver:
    /// 1. Explicit manual override
    /// 2. Streaming
    /// 3. Gaming
    /// 4. Adaptive activity profile
    /// 5. Baseline desktop lighting (Idle or exact previous Custom preset)
    /// </summary>
    public (SignalRgbMode Mode, string? CustomPresetUrl) ResolveCoordinatedTarget()
    {
        lock (_sync)
        {
            return ResolveCoordinatedTargetLocked();
        }
    }

    private (SignalRgbMode Mode, string? CustomPresetUrl) ResolveCoordinatedTargetLocked()
    {
        if (_manualOverrideMode.HasValue)
        {
            return (_manualOverrideMode.Value, _manualOverrideMode.Value == SignalRgbMode.Custom ? _manualOverridePresetUrl : null);
        }
        if (_coordinatorStreamingActive) return (SignalRgbMode.Streaming, null);
        if (_coordinatorGamingActive) return (SignalRgbMode.Gaming, null);
        if (_coordinatorAdaptiveMode.HasValue)
        {
            return (_coordinatorAdaptiveMode.Value, _coordinatorAdaptiveMode.Value == SignalRgbMode.Custom ? _coordinatorAdaptivePresetUrl : null);
        }
        if (_baselineMode == SignalRgbMode.Custom && !string.IsNullOrWhiteSpace(_baselineCustomPresetUrl))
        {
            return (SignalRgbMode.Custom, _baselineCustomPresetUrl);
        }
        return (SignalRgbMode.Idle, null);
    }

    // Commit both inputs before dispatching. A stream also suppresses the shell,
    // but does not by itself mean a game is running.
    public bool ReconcileActivity(bool gaming, bool streaming, Action<byte[]>? udpSink = null, bool allowUriLaunch = true)
    {
        lock (_sync)
        {
            if (_coordinatorGamingActive == gaming && _coordinatorStreamingActive == streaming) return false;
            _coordinatorGamingActive = gaming;
            _coordinatorStreamingActive = streaming;
        }
        return ApplyCoordinatedStateDetailed(udpSink, allowUriLaunch).Changed;
    }

    public bool SetGamingActive(bool active, Action<byte[]>? udpSink = null, bool allowUriLaunch = true)
    {
        lock (_sync)
        {
            if (_coordinatorGamingActive == active) return false;
            _coordinatorGamingActive = active;
        }
        return ApplyCoordinatedStateDetailed(udpSink, allowUriLaunch).Changed;
    }

    public bool SetStreamingActive(bool active, Action<byte[]>? udpSink = null, bool allowUriLaunch = true)
    {
        lock (_sync)
        {
            if (_coordinatorStreamingActive == active) return false;
            _coordinatorStreamingActive = active;
        }
        return ApplyCoordinatedStateDetailed(udpSink, allowUriLaunch).Changed;
    }

    public bool HasManualOverride
    {
        get { lock (_sync) return _manualOverrideMode.HasValue; }
    }

    public bool SetAdaptiveMode(SignalRgbMode? mode, Action<byte[]>? udpSink = null, bool allowUriLaunch = true)
    {
        lock (_sync)
        {
            if (_coordinatorAdaptiveMode == mode && _coordinatorAdaptivePresetUrl is null) return false;
            _coordinatorAdaptiveMode = mode;
            _coordinatorAdaptivePresetUrl = null;
        }
        return ApplyCoordinatedStateDetailed(udpSink, allowUriLaunch).Changed;
    }

    public (bool Ok, string Message) SetAdaptivePreset(SignalRgbPreset? preset, Action<byte[]>? udpSink = null, bool allowUriLaunch = true)
    {
        if (preset is null || string.IsNullOrWhiteSpace(preset.Url))
        {
            SetAdaptiveMode(null, udpSink, allowUriLaunch);
            return (true, "Adaptive RGB cleared");
        }
        string trimmed = preset.Url.Trim();
        if (!trimmed.StartsWith("signalrgb://", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "URL must start with signalrgb://");
        }
        lock (_sync)
        {
            _coordinatorAdaptiveMode = SignalRgbMode.Custom;
            _coordinatorAdaptivePresetUrl = trimmed;
        }

        var (resolvedMode, resolvedUrl) = ResolveCoordinatedTarget();
        if (resolvedMode != SignalRgbMode.Custom || !string.Equals(resolvedUrl, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return (true, $"Deferred ({resolvedMode} priority active)");
        }

        var (_, ok, msg) = ApplyCoordinatedStateDetailed(udpSink, allowUriLaunch);
        return ok ? (true, $"Adaptive RGB: {preset.Name}") : (false, msg);
    }

    public (bool Ok, string Message) SelectManualPreset(SignalRgbPreset preset, Action<byte[]>? udpSink = null, bool allowUriLaunch = true)
    {
        if (preset is null || string.IsNullOrWhiteSpace(preset.Url) || !preset.Url.Trim().StartsWith("signalrgb://", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "URL must start with signalrgb://");
        }
        var (_, ok, msg) = TrySetManualOverride(SignalRgbMode.Custom, preset.Url, true, udpSink, allowUriLaunch);
        return ok ? (true, $"Manual RGB override: {preset.Name}") : (false, msg);
    }

    public bool ClearManualOverride(Action<byte[]>? udpSink = null, bool allowUriLaunch = true) =>
        SetManualOverride(null, null, udpSink, allowUriLaunch);

    public bool SetManualOverride(SignalRgbMode? mode, string? customPresetUrl = null, Action<byte[]>? udpSink = null, bool allowUriLaunch = true) =>
        TrySetManualOverride(mode, customPresetUrl, false, udpSink, allowUriLaunch).Changed;

    private (bool Changed, bool Ok, string Message) TrySetManualOverride(
        SignalRgbMode? mode, string? url, bool updateBaseline, Action<byte[]>? udpSink, bool allowUriLaunch)
    {
        string? trimmed = mode == SignalRgbMode.Custom ? url?.Trim() : null;
        if (mode == SignalRgbMode.Custom && (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme != "signalrgb" || uri.Host.Length == 0 || uri.UserInfo.Length != 0))
            return (false, false, "Invalid SignalRGB preset URL");
        if (mode.HasValue && !Enum.IsDefined(mode.Value)) return (false, false, "Unknown lighting mode");

        long generation;
        SignalRgbMode? previousMode;
        string? previousUrl;
        lock (_sync)
        {
            generation = ++_manualGeneration;
            previousMode = _manualOverrideMode;
            previousUrl = _manualOverridePresetUrl;
            _manualOverrideMode = mode;
            _manualOverridePresetUrl = trimmed;
        }
        var result = ApplyCoordinatedStateDetailed(udpSink, allowUriLaunch);
        lock (_sync)
        {
            if (generation != _manualGeneration) return result;
            if (!result.Ok)
            {
                _manualOverrideMode = previousMode;
                _manualOverridePresetUrl = previousUrl;
            }
            else if (updateBaseline)
            {
                _baselineMode = SignalRgbMode.Custom;
                _baselineCustomPresetUrl = trimmed;
            }
        }
        return result;
    }

    public void SetBaselineCustomPreset(string? customPresetUrl)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(customPresetUrl))
            {
                _baselineMode = SignalRgbMode.Idle;
                _baselineCustomPresetUrl = null;
            }
            else
            {
                _baselineMode = SignalRgbMode.Custom;
                _baselineCustomPresetUrl = customPresetUrl.Trim();
                // Intentionally do NOT mutate _lastCustomPresetUrl here; applied state updates only after dispatch succeeds.
            }
        }
    }

    private (bool Changed, bool Ok, string Message) ApplyCoordinatedStateDetailed(Action<byte[]>? udpSink, bool allowUriLaunch)
    {
        var (targetMode, customUrl) = ResolveCoordinatedTarget();
        if (targetMode == SignalRgbMode.Custom && !string.IsNullOrWhiteSpace(customUrl))
        {
            string trimmed = customUrl.Trim();
            string normalized = EnsureSilentLaunchUrl(trimmed);
            lock (_sync)
            {
                string? appliedNorm = string.IsNullOrWhiteSpace(_lastCustomPresetUrl)
                    ? null
                    : EnsureSilentLaunchUrl(_lastCustomPresetUrl);
                if (_currentMode == SignalRgbMode.Custom
                    && string.Equals(appliedNorm, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, true, "Preset already active");
                }
            }

            if (allowUriLaunch)
            {
                var (ok, msg) = TriggerPreset(normalized, launchProcess: true);
                if (!ok)
                {
                    lock (_sync) _status = msg;
                    return (false, false, msg);
                }
            }

            lock (_sync)
            {
                StopKeepaliveLocked();
                _currentMode = SignalRgbMode.Custom;
                _lastCustomPresetUrl = trimmed;
                _lastAppliedSignature = $"Custom|{normalized}";
                _status = "Applied custom SignalRGB preset";
            }
            ModeChanged?.Invoke(this, SignalRgbMode.Custom);
            return (true, true, "Applied custom SignalRGB preset");
        }

        bool changed = TransitionToMode(targetMode, udpSink, allowUriLaunch);
        return (changed, true, StatusMessage);
    }

    public void Dispose()
    {
        lock (_sync) StopKeepaliveLocked();
    }
}
