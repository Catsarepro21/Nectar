using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed record AdaptiveActivityMapping(
    string FanProfile,
    string SignalRgbPresetName);

public sealed record AdaptivePendingSuggestion(
    AdaptiveActivity Activity,
    double Confidence,
    AdaptiveContext Context,
    string? FanProfile,
    string? SignalRgbPresetName);

public sealed class AdaptiveEnginePersistedConfig
{
    public bool Enabled { get; set; } = true;
    public bool AutoApplyEnabled { get; set; }
    public bool AutoApplyFanControl { get; set; }
    public int CooldownSeconds { get; set; } = 90;
    public Dictionary<string, AdaptiveActivityMapping> Mappings { get; set; } = new();
    public AdaptiveModelState? Model { get; set; }
}

/// <summary>
/// Event-driven WinUI 3 adaptive preset controller.
/// Subscribes strictly to GamingModeService.ForegroundWindowChanged (zero timers, zero polling loops).
/// Writes adaptive_model.json ONLY on explicit Learn, Reset, or Settings save (0 B/s idle disk I/O).
/// </summary>
public sealed class AdaptiveEngineService : IDisposable
{
    private const int DismissSnoozeMinutes = 15;

    private static readonly string ModelFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nectar",
        "adaptive_model.json");

    private static readonly HashSet<string> IdleShellApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "shellexperiencehost", "searchhost", "lockapp", "startmenuexperiencehost", "applicationframehost"
    };

    private static readonly HashSet<string> StudyApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "onenote", "obsidian", "notion", "anki", "winword", "powerpnt", "excel",
        "acrobat", "acrord32", "sumatrapdf", "foxitpdfreader", "zotero", "goodnotes", "logseq"
    };

    private static readonly HashSet<string> DevApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "code", "code - insiders", "devenv", "rider64", "idea64", "pycharm64", "clion64", "webstorm64",
        "cursor", "windsurf", "zed", "windowsterminal", "wt", "pwsh", "powershell", "cmd", "mintty",
        "git-bash", "sublime_text", "notepad++", "antigravity", "kicad", "arduino ide", "stm32cubeide"
    };

    private static readonly HashSet<string> GamingApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "steamwebhelper", "epicgameslauncher", "riotclientservices", "battle.net",
        "playnite.desktopapp", "playnite.fullscreenapp", "xboxpcapp", "retroarch", "pcsx2", "rpcs3", "dolphin"
    };

    private static readonly HashSet<string> CreativeApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "blender", "photoshop", "afterfx", "adobe premiere pro", "illustrator", "lightroom",
        "resolve", "figma", "gimp-2.10", "inkscape", "krita", "audacity", "fl64", "ableton live",
        "obs64", "fusion360", "sldworks", "freecad", "bambu-studio", "orca-slicer", "prusaslicer"
    };

    private static readonly HashSet<string> MediaApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "spotify", "applemusic", "vlc", "mpv", "mpc-hc64", "potplayermini64", "tidal",
        "foobar2000", "musicbee", "plex", "netflix", "primevideo"
    };

    private readonly object _sync = new();
    private readonly AdaptiveModel _model = new();
    private readonly Dictionary<AdaptiveActivity, AdaptiveActivityMapping> _mappings = new();
    private readonly Dictionary<AdaptiveActivity, DateTimeOffset> _snoozedUntil = new();

    private bool _initialized;
    private bool _enabled = true;
    private bool _autoApplyEnabled;
    private bool _autoApplyFanControl;
    private int _cooldownSeconds = 90;

    private AdaptiveContext _lastObservedContext = new(null, null, null, null, null, null, null);
    private AdaptiveActivity? _lastConfirmedActivity;
    private AdaptiveActivity? _lastCandidateActivity;
    private int _consecutiveCandidateHits;
    private DateTimeOffset _lastSuggestionOrSwitchUtc = DateTimeOffset.MinValue;
    private AdaptivePendingSuggestion? _pendingSuggestion;
    private string _lastStatusMessage = "Learning ready";

    public event EventHandler? StateChanged;

    public AdaptiveEngineService()
    {
        foreach (AdaptiveActivity act in Enum.GetValues<AdaptiveActivity>())
        {
            _mappings[act] = new AdaptiveActivityMapping(string.Empty, string.Empty);
        }
    }

    public bool Enabled
    {
        get { lock (_sync) return _enabled; }
        set { lock (_sync) _enabled = value; }
    }

    public bool AutoApplyEnabled
    {
        get { lock (_sync) return _autoApplyEnabled; }
        set { lock (_sync) _autoApplyEnabled = value; }
    }

    public bool AutoApplyFanControl
    {
        get { lock (_sync) return _autoApplyFanControl; }
        set { lock (_sync) _autoApplyFanControl = value; }
    }

    public int CooldownSeconds
    {
        get { lock (_sync) return _cooldownSeconds; }
        set { lock (_sync) _cooldownSeconds = Math.Clamp(value, 15, 3600); }
    }

    public uint TotalSamples
    {
        get { lock (_sync) return _model.TotalSamples; }
    }

    public AdaptiveActivity? LastConfirmedActivity
    {
        get { lock (_sync) return _lastConfirmedActivity; }
    }

    public AdaptivePendingSuggestion? PendingSuggestion
    {
        get { lock (_sync) return _pendingSuggestion; }
    }

    public string LastStatusMessage
    {
        get { lock (_sync) return _lastStatusMessage; }
    }

    public void Initialize()
    {
        lock (_sync)
        {
            if (_initialized) return;
            _initialized = true;
        }

        LoadFromDiskIfExists();
        App.GamingMode.ForegroundWindowChanged += OnForegroundWindowChanged;
    }

    public AdaptiveActivityMapping GetMapping(AdaptiveActivity activity)
    {
        lock (_sync)
        {
            return _mappings.TryGetValue(activity, out var m)
                ? m
                : new AdaptiveActivityMapping(string.Empty, string.Empty);
        }
    }

    public void SetMapping(AdaptiveActivity activity, string? fanProfile, string? signalRgbPresetName)
    {
        lock (_sync)
        {
            _mappings[activity] = new AdaptiveActivityMapping(
                (fanProfile ?? string.Empty).Trim(),
                (signalRgbPresetName ?? string.Empty).Trim());
        }
    }

    public Dictionary<string, AdaptiveActivityMapping> ExportMappings()
    {
        lock (_sync)
        {
            var dict = new Dictionary<string, AdaptiveActivityMapping>(_mappings.Count);
            foreach (var kv in _mappings)
            {
                dict[kv.Key.ToString()] = kv.Value;
            }
            return dict;
        }
    }

    public void ImportMappings(Dictionary<string, AdaptiveActivityMapping>? mappings)
    {
        if (mappings is null) return;
        lock (_sync)
        {
            foreach (var kv in mappings)
            {
                if (Enum.TryParse<AdaptiveActivity>(kv.Key, ignoreCase: true, out var act) && kv.Value is not null)
                {
                    _mappings[act] = new AdaptiveActivityMapping(
                        (kv.Value.FanProfile ?? string.Empty).Trim(),
                        (kv.Value.SignalRgbPresetName ?? string.Empty).Trim());
                }
            }
        }
    }

    /// <summary>
    /// Strictly for UI preselection in the Notch manual activity picker — never predictive hardware actuation.
    /// </summary>
    public AdaptiveActivity? GetUiPreselectedNextActivity()
    {
        lock (_sync)
        {
            if (_lastConfirmedActivity is not AdaptiveActivity from) return null;
            return _model.PredictNext(from)?.Activity;
        }
    }

    public string FormatPresetSummary(AdaptiveActivity activity)
    {
        var map = GetMapping(activity);
        bool hasFan = !string.IsNullOrWhiteSpace(map.FanProfile);
        bool hasRgb = !string.IsNullOrWhiteSpace(map.SignalRgbPresetName);
        if (hasFan && hasRgb) return $"{map.FanProfile} + {map.SignalRgbPresetName}";
        if (hasFan) return map.FanProfile;
        if (hasRgb) return map.SignalRgbPresetName;
        return "No preset mapped";
    }

    private void OnForegroundWindowChanged(object? sender, IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;

        bool enabled;
        bool autoApply;
        bool autoFan;
        int cooldownSec;
        lock (_sync)
        {
            enabled = _enabled;
            autoApply = _autoApplyEnabled;
            autoFan = _autoApplyFanControl;
            cooldownSec = _cooldownSeconds;
        }

        if (!enabled || App.GamingMode.IsActive)
        {
            return;
        }

        AdaptiveContext ctx = CaptureContextFromForeground(hwnd);
        AdaptiveSuggestion? prediction;
        AdaptivePendingSuggestion? toAutoApply = null;
        bool shouldNotify = false;

        lock (_sync)
        {
            _lastObservedContext = ctx;
            prediction = _model.Predict(ctx);
            if (prediction is not AdaptiveSuggestion sug)
            {
                _lastCandidateActivity = null;
                _consecutiveCandidateHits = 0;
                return;
            }

            // Hysteresis: require 2 consecutive foreground events agreeing on the same activity
            // so quick Alt+Tab hops never flap fans or RGB.
            if (_lastCandidateActivity == sug.Activity)
            {
                _consecutiveCandidateHits++;
            }
            else
            {
                _lastCandidateActivity = sug.Activity;
                _consecutiveCandidateHits = 1;
            }

            if (_consecutiveCandidateHits < 2)
            {
                return;
            }

            if (_lastConfirmedActivity == sug.Activity)
            {
                return;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (_snoozedUntil.TryGetValue(sug.Activity, out var until) && now < until)
            {
                return;
            }

            if ((now - _lastSuggestionOrSwitchUtc).TotalSeconds < cooldownSec)
            {
                return;
            }

            var mapping = _mappings.TryGetValue(sug.Activity, out var m)
                ? m
                : new AdaptiveActivityMapping(string.Empty, string.Empty);

            var pending = new AdaptivePendingSuggestion(
                sug.Activity,
                sug.Confidence,
                ctx,
                string.IsNullOrWhiteSpace(mapping.FanProfile) ? null : mapping.FanProfile,
                string.IsNullOrWhiteSpace(mapping.SignalRgbPresetName) ? null : mapping.SignalRgbPresetName);

            _lastSuggestionOrSwitchUtc = now;

            if (autoApply && (pending.SignalRgbPresetName is not null || (autoFan && pending.FanProfile is not null)))
            {
                _pendingSuggestion = null;
                _lastConfirmedActivity = pending.Activity;
                toAutoApply = pending;
                _lastStatusMessage = $"Auto-applied {pending.Activity}";
                shouldNotify = true;
            }
            else
            {
                _pendingSuggestion = pending;
                _lastStatusMessage = $"Suggested {pending.Activity} ({Math.Round(pending.Confidence * 100)}%)";
                shouldNotify = true;
            }
        }

        if (toAutoApply is not null)
        {
            _ = ApplyPresetsForActivityAsync(toAutoApply.Activity, allowFanControl: autoFan);
        }

        if (shouldNotify)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// User explicitly accepted the pending suggestion: learn context + transition, persist, and apply presets.
    /// </summary>
    public async Task<string> AcceptPendingSuggestionAsync()
    {
        AdaptivePendingSuggestion? pending;
        lock (_sync)
        {
            pending = _pendingSuggestion;
            if (pending is null) return "No pending suggestion";

            _model.Learn(pending.Context, pending.Activity);
            if (_lastConfirmedActivity is AdaptiveActivity prev)
            {
                _model.LearnTransition(prev, pending.Activity);
            }

            _lastConfirmedActivity = pending.Activity;
            _pendingSuggestion = null;
            _lastSuggestionOrSwitchUtc = DateTimeOffset.UtcNow;
            _lastStatusMessage = $"Applied {pending.Activity}";
        }

        SaveToDisk();
        string applyMsg = await ApplyPresetsForActivityAsync(pending.Activity, allowFanControl: true);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return applyMsg;
    }

    /// <summary>
    /// User dismissed the suggestion: snooze this activity for 15 minutes without learning.
    /// </summary>
    public void DismissPendingSuggestion()
    {
        lock (_sync)
        {
            if (_pendingSuggestion is AdaptivePendingSuggestion pending)
            {
                _snoozedUntil[pending.Activity] = DateTimeOffset.UtcNow.AddMinutes(DismissSnoozeMinutes);
                _pendingSuggestion = null;
                _lastStatusMessage = $"Snoozed {pending.Activity} for {DismissSnoozeMinutes}m";
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Explicit manual confirmation/seeding from the Notch Status bar.
    /// </summary>
    public async Task<string> ConfirmManualActivityAsync(AdaptiveActivity activity, bool applyMappedPresets = true)
    {
        IntPtr fg = Win32InteropHelper.GetForegroundWindow();
        AdaptiveContext ctx = fg != IntPtr.Zero ? CaptureContextFromForeground(fg) : _lastObservedContext;

        lock (_sync)
        {
            _lastObservedContext = ctx;
            _model.Learn(ctx, activity);
            if (_lastConfirmedActivity is AdaptiveActivity prev)
            {
                _model.LearnTransition(prev, activity);
            }

            _lastConfirmedActivity = activity;
            _pendingSuggestion = null;
            _snoozedUntil.Remove(activity);
            _lastSuggestionOrSwitchUtc = DateTimeOffset.UtcNow;
            _lastStatusMessage = $"Learned {activity} ({_model.TotalSamples} samples)";
        }

        SaveToDisk();
        string result = applyMappedPresets
            ? await ApplyPresetsForActivityAsync(activity, allowFanControl: true)
            : $"Learned {activity}";
        StateChanged?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public void SaveConfiguration()
    {
        SaveToDisk();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ResetModel()
    {
        lock (_sync)
        {
            _model.Reset();
            _pendingSuggestion = null;
            _lastConfirmedActivity = null;
            _lastCandidateActivity = null;
            _consecutiveCandidateHits = 0;
            _snoozedUntil.Clear();
            _lastStatusMessage = "Model reset (0 samples)";
        }

        SaveToDisk();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<string> ApplyPresetsForActivityAsync(AdaptiveActivity activity, bool allowFanControl)
    {
        var map = GetMapping(activity);
        var parts = new List<string>(2);

        if (allowFanControl && !string.IsNullOrWhiteSpace(map.FanProfile) && App.Telemetry.IsFanControlDetected)
        {
            var (ok, msg) = await App.Telemetry.ApplyFanProfileAsync(map.FanProfile);
            parts.Add(ok ? $"Fan: {map.FanProfile}" : msg);
        }

        if (!string.IsNullOrWhiteSpace(map.SignalRgbPresetName))
        {
            var preset = App.SignalRgb.Presets.FirstOrDefault(p =>
                string.Equals(p.Name, map.SignalRgbPresetName, StringComparison.OrdinalIgnoreCase));
            if (preset is not null)
            {
                var (ok, msg) = App.SignalRgb.SetAdaptivePreset(preset);
                parts.Add(ok ? $"RGB: {preset.Name}" : msg);
            }
        }

        return parts.Count > 0 ? string.Join(" · ", parts) : $"{activity} confirmed";
    }

    private static AdaptiveContext CaptureContextFromForeground(IntPtr hwnd)
    {
        string? procName = TryGetProcessShortName(hwnd);
        bool isFullscreen = IsWindowFullscreenOnMonitor(hwnd);

        byte? appCat = ClassifyAppCategory(procName, isFullscreen);

        // Cached telemetry snapshot only — NEVER force-spawn nvidia-smi or PowerShell on window switches!
        TelemetrySnapshot telem = App.Telemetry.Current;
        byte? cpuBand = telem.CpuPercent > 0 ? PercentToBand(telem.CpuPercent) : (byte?)0;
        byte? gpuBand = telem.GpuPercent is int gp ? PercentToBand(gp) : null;
        byte? fsFlag = (byte)(isFullscreen ? 1 : 0);
        byte? idleBand = GetIdleBand();
        byte? mediaFlag = (byte)(App.Media.Current.IsPlaying ? 1 : 0);
        byte? timeBucket = (byte)Math.Clamp(DateTime.Now.Hour / 3, 0, 7);

        return new AdaptiveContext(appCat, cpuBand, gpuBand, fsFlag, idleBand, mediaFlag, timeBucket);
    }

    private static byte? ClassifyAppCategory(string? procName, bool isFullscreen)
    {
        if (string.IsNullOrWhiteSpace(procName)) return null;
        if (IdleShellApps.Contains(procName)) return 0;
        if (DevApps.Contains(procName)) return 2;
        if (StudyApps.Contains(procName)) return 1;
        if (GamingApps.Contains(procName)) return 3;
        if (CreativeApps.Contains(procName)) return 4;
        if (MediaApps.Contains(procName)) return 5;
        if (isFullscreen) return 3; // Unknown fullscreen foreground app -> Gaming bin
        return 6; // General
    }

    private static byte PercentToBand(int pct) => (byte)Math.Clamp(pct * 8 / 101, 0, 7);

    private static byte? GetIdleBand()
    {
        try
        {
            var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref lii)) return null;
            uint elapsedMs = unchecked((uint)Environment.TickCount - lii.dwTime);
            double sec = elapsedMs / 1000.0;
            return sec switch
            {
                < 5 => 0,
                < 15 => 1,
                < 45 => 2,
                < 120 => 3,
                < 300 => 4,
                < 600 => 5,
                < 1200 => 6,
                _ => 7
            };
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetProcessShortName(IntPtr hwnd)
    {
        try
        {
            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return null;
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsWindowFullscreenOnMonitor(IntPtr hwnd)
    {
        try
        {
            if (!Win32InteropHelper.GetWindowRect(hwnd, out var rc)) return false;
            var mon = Win32InteropHelper.GetPrimaryMonitorInfo(hwnd);
            int mw = mon.rcMonitor.Right - mon.rcMonitor.Left;
            int mh = mon.rcMonitor.Bottom - mon.rcMonitor.Top;
            return rc.Width >= mw - 2 && rc.Height >= mh - 2;
        }
        catch
        {
            return false;
        }
    }

    private void LoadFromDiskIfExists()
    {
        try
        {
            if (!File.Exists(ModelFilePath)) return;
            string json = File.ReadAllText(ModelFilePath);
            var cfg = JsonSerializer.Deserialize<AdaptiveEnginePersistedConfig>(json);
            if (cfg is null) return;

            lock (_sync)
            {
                _enabled = cfg.Enabled;
                _autoApplyEnabled = cfg.AutoApplyEnabled;
                _autoApplyFanControl = cfg.AutoApplyFanControl;
                _cooldownSeconds = Math.Clamp(cfg.CooldownSeconds, 15, 3600);
                _model.ImportState(cfg.Model);
            }

            ImportMappings(cfg.Mappings);
        }
        catch { }
    }

    private void SaveToDisk()
    {
        try
        {
            AdaptiveEnginePersistedConfig cfg;
            lock (_sync)
            {
                cfg = new AdaptiveEnginePersistedConfig
                {
                    Enabled = _enabled,
                    AutoApplyEnabled = _autoApplyEnabled,
                    AutoApplyFanControl = _autoApplyFanControl,
                    CooldownSeconds = _cooldownSeconds,
                    Mappings = ExportMappings(),
                    Model = _model.ExportState()
                };
            }

            string? dir = Path.GetDirectoryName(ModelFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(ModelFilePath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public void Dispose()
    {
        App.GamingMode.ForegroundWindowChanged -= OnForegroundWindowChanged;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
