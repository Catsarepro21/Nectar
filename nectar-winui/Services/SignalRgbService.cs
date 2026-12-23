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
    string StreamingPresetName = "");

/// <summary>
/// SignalRGB Free integration supporting local DRGB UDP packets (no Pro-only REST dependency),
/// custom URI presets, Nollie controller compatibility via SignalRGB, automatic Idle/Gaming/Streaming
/// transitions with previous-effect restoration, and strict state deduplication.
/// </summary>
public sealed class SignalRgbService
{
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
    private string? _lastAppliedSignature;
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

    public string StatusMessage
    {
        get { lock (_sync) return _status; }
    }

    public void ConfigureUdp(SignalRgbUdpConfig config)
    {
        var sanitized = config with
        {
            Host = string.IsNullOrWhiteSpace(config.Host) ? "127.0.0.1" : config.Host.Trim(),
            Port = config.Port is < 1 or > 65535 ? DefaultUdpPort : config.Port,
            LedCount = Math.Clamp(config.LedCount, 1, 490)
        };
        lock (_sync)
        {
            _udpConfig = sanitized;
            _lastAppliedSignature = null;
            _status = sanitized.Enabled
                ? $"UDP active ({sanitized.Host}:{sanitized.Port}, {sanitized.LedCount} LEDs)"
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
    public static byte[] BuildDrgbUdpPacket(byte r, byte g, byte b, int ledCount = 60, byte timeoutSeconds = 2)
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
            byte[] packet = BuildDrgbUdpPacket(r, g, b, cfg.LedCount);
            if (udpSink is not null)
            {
                udpSink(packet);
            }
            else
            {
                SendUdpPacketSafe(cfg.Host, cfg.Port, packet);
            }
        }
        else if (allowUriLaunch && matchingPreset is not null)
        {
            _ = TriggerPreset(matchingPreset.Url);
        }

        ModeChanged?.Invoke(this, targetMode);
        return true;
    }

    /// <summary>
    /// Restores the mode that was active before entering Gaming or Streaming mode.
    /// </summary>
    public bool RestorePreviousMode(Action<byte[]>? udpSink = null, bool allowUriLaunch = true)
    {
        SignalRgbMode restoreTarget;
        lock (_sync)
        {
            restoreTarget = _previousModeBeforeOverride ?? SignalRgbMode.Idle;
            _previousModeBeforeOverride = null;
        }
        return TransitionToMode(restoreTarget, udpSink, allowUriLaunch);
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

    public (bool Ok, string Message) TriggerPreset(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !url.Trim().StartsWith("signalrgb://", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "URL must start with signalrgb://");
        }

        string safeUrl = EnsureSilentLaunchUrl(url.Trim());
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = safeUrl,
                UseShellExecute = true
            });
            lock (_sync)
            {
                _currentMode = SignalRgbMode.Custom;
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
}
