using System.Diagnostics;

namespace Nectar.WinUI.Services;

public sealed record SignalRgbPreset(string Name, string Url);

public sealed class SignalRgbService
{
    private readonly object _sync = new();
    private List<SignalRgbPreset> _presets =
    [
        new("Solid Obsidian", "signalrgb://effect/apply/Solid%20Color"),
        new("Side To Side", "signalrgb://effect/apply/Side%20To%20Side"),
        new("Spiral Rainbow", "signalrgb://effect/apply/Spiral%20Rainbow")
    ];
    private string _lastStatus = string.Empty;

    public event EventHandler? PresetsChanged;

    public IReadOnlyList<SignalRgbPreset> Presets
    {
        get { lock (_sync) return [.. _presets]; }
    }

    public string LastStatus
    {
        get { lock (_sync) return _lastStatus; }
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

        lock (_sync)
        {
            _presets = clean;
        }
        PresetsChanged?.Invoke(this, EventArgs.Empty);
    }

    public static string EnsureSilentLaunchUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return url;
        if (url.Contains("-silentlaunch-", StringComparison.OrdinalIgnoreCase)) return url;
        int hash = url.IndexOf('#');
        string head = hash >= 0 ? url[..hash] : url;
        string tail = hash >= 0 ? url[hash..] : string.Empty;
        string joined = head.Contains('?') ? $"{head}&-silentlaunch-" : $"{head}?-silentlaunch-";
        return joined + tail;
    }

    /// <summary>
    /// Zero-daemon protocol trigger: launches signalrgb:// URL directly via Windows shell handler
    /// with SignalRGB's -silentlaunch- flag so the GUI does not steal focus.
    /// </summary>
    public (bool Ok, string Message) TriggerPreset(SignalRgbPreset preset)
    {
        if (preset is null || !preset.Url.StartsWith("signalrgb://", StringComparison.OrdinalIgnoreCase))
        {
            return SetStatus(false, "Invalid signalrgb:// URL.");
        }

        try
        {
            string launchUrl = EnsureSilentLaunchUrl(preset.Url);
            using var _ = Process.Start(new ProcessStartInfo(launchUrl) { UseShellExecute = true });
            return SetStatus(true, $"SignalRGB: {preset.Name}");
        }
        catch (Exception ex)
        {
            return SetStatus(false, $"SignalRGB launch failed: {ex.Message}");
        }
    }

    private (bool, string) SetStatus(bool ok, string msg)
    {
        lock (_sync) _lastStatus = msg;
        return (ok, msg);
    }
}
