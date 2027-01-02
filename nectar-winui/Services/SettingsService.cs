using Nectar.WinUI.Services.Integrations;
using System.Text.Json;
using Nectar.WinUI.Interop;
using Windows.UI;

namespace Nectar.WinUI.Services;

public enum GlassPresetId
{
    DeepObsidian = 0,
    FrostedGlass = 1,
    Daylight = 2
}

public enum NotchVisibilityMode
{
    SmartAutoHide = 0,
    AlwaysVisible = 1
}

public enum DropTabStyle
{
    PeerAvatars = 0,
    MinimalistRipple = 1
}

public enum PhoneTabStyle
{
    LockscreenPreview = 0,
    CompactBar = 1
}

public sealed record GlassPresetSpec(
    GlassPresetId Id,
    string DisplayName,
    Color TintColor,
    float NotchTintOpacity,
    float NotchLuminosityOpacity,
    float DockTintOpacity,
    float DockLuminosityOpacity,
    float AltTabTintOpacity,
    float AltTabLuminosityOpacity,
    Color NotchSurfaceFill,
    Color DockSurfaceFill,
    Color SpecularBorder,
    Color FallbackColor,
    bool IsLight);

public sealed class NectarSettingsSnapshot
{
    public bool WallpaperTint {get;set;}
    public string GlassPreset { get; set; } = nameof(GlassPresetId.FrostedGlass);
    public bool MatchWindowsAccent { get; set; } = false;
    public string ManualAccentHex { get; set; } = string.Empty;
    public bool HideTaskbar { get; set; }
    public bool AltTabEnabled { get; set; } = true;
    public bool Use24HourClock { get; set; }
    public bool UseCelsius { get; set; }
    public bool ShowDockWindowPreviews { get; set; } = true;
    public bool EnableWindowSnapHotkeys { get; set; } = true;
    public bool RadialRingEnabled { get; set; } = true;
    public bool BrightnessEdgeSliderEnabled { get; set; } = true;
    public bool IzzyPetEnabled { get; set; } = true;
    public string NotchHotkeyPreset { get; set; } = nameof(Services.NotchHotkeyPreset.AltShiftN);
    public string SpotlightHotkeyPreset { get; set; } = nameof(Services.SpotlightHotkeyPreset.Disabled);
    public string DockVisibilityMode { get; set; } = nameof(Services.DockVisibilityMode.SmartAutoHide);
    public string NotchVisibilityMode { get; set; } = nameof(Services.NotchVisibilityMode.SmartAutoHide);
    public bool ThinStripRestingMode { get; set; }
    public string DropTabStyle { get; set; } = nameof(Services.DropTabStyle.PeerAvatars);
    public string PhoneTabStyle { get; set; } = nameof(Services.PhoneTabStyle.LockscreenPreview);
    public bool SuppressNativeToasts { get; set; }
    public bool ExcludeNotchFromCapture { get; set; }
    public bool GamingModeManualOverride { get; set; }
    public List<string> CalendarIcsUrls { get; set; } = [];
    public string FanControlPath { get; set; } = string.Empty;
    public string FanControlApiUrl { get; set; } = string.Empty;
    public bool HasCustomFanProfiles { get; set; }
    public List<string> FanProfiles { get; set; } = [];
    public string BlueBubblesServerUrl { get; set; } = string.Empty;
    public int BlueBubblesPollSeconds { get; set; }
    public List<SignalRgbPreset> SignalRgbPresets { get; set; } = [];
    public SignalRgbUdpConfig? SignalRgbUdp { get; set; }
    public string IPhoneLinkPath { get; set; } = string.Empty;
    public bool IPhoneLinkAutoClickMirror { get; set; } = true;
    public string? SideStoreLastRefreshUtc { get; set; }
    public bool AdaptiveEnabled { get; set; } = true;
    public bool AdaptiveAutoApplyEnabled { get; set; }
    public bool AdaptiveAutoApplyFanControl { get; set; }
    public int AdaptiveCooldownSeconds { get; set; } = 90;
    public Dictionary<string, AdaptiveActivityMapping>? AdaptiveMappings { get; set; }
    public List<string> PinnedDockOrder { get; set; } = [];
    public bool ClipboardSyncEnabled { get; set; }
    public int UpdateChannel { get; set; }
    public int UpdateCheckIntervalHours { get; set; } = 6;
    public bool ReplaceWinKeyWithSpotlight { get; set; } = true;
    public string ClipboardSyncPeerUrl { get; set; } = string.Empty;
    public int ClipboardSyncListenPort { get; set; } = ClipboardSyncProtocol.DefaultListenPort;
    public List<string> MediaBlockedApps { get; set; } = [];
    public bool FindMyOfflinePrivacyMode { get; set; } = true;
    public int SunshineRtspPort { get; set; } = StreamingModeService.DefaultRtspPort;
    public string SunshineLogPath { get; set; } = StreamingModeService.DefaultSunshineLogPath;
    public int SunshineDisconnectDebouncePolls { get; set; } = 2;
    public bool SunshineUseSessionFlag { get; set; } = true;
    public bool SunshineManualOverride { get; set; }
    public string PlayniteLibraryPath { get; set; } = string.Empty;
    public string AdGuardHomeUrl { get; set; } = string.Empty;
    public string AdGuardHomeUsername { get; set; } = string.Empty;
    public string SunshineUrl { get; set; } = string.Empty;
    public List<string> DiscordQuickLinks { get; set; } = [];
    public Dictionary<string, IntegrationConfigEntry>? Integrations { get; set; }
    public int FocusDimmerIntensityPercent { get; set; } = 68;
    public bool ShakeShelfEnabled { get; set; } = true;
    public bool DownloadCatcherEnabled { get; set; } = true;
    public bool AutoDeleteUsedScreenshots { get; set; }
    public string DictationEndpointUrl { get; set; } = "http://127.0.0.1:8178/inference";
    public bool WakeAnchorEnabled { get; set; } = true;
    public bool AutoMuteOnUnplugEnabled { get; set; } = true;
    public bool CleanCopyUrlScrubEnabled { get; set; } = true;
}

public sealed class SettingsService
{
    private readonly object _saveSync = new();
    private bool _suppressAutoSave;
    private GlassPresetId _activePreset = GlassPresetId.FrostedGlass;
    private NotchVisibilityMode _notchVisibilityMode = NotchVisibilityMode.SmartAutoHide;
    private bool _thinStripRestingMode;
    private DropTabStyle _dropTabStyle = DropTabStyle.PeerAvatars;
    private PhoneTabStyle _phoneTabStyle = PhoneTabStyle.LockscreenPreview;
    private DateTimeOffset? _sideStoreLastRefreshUtc;
    private bool _use24HourClock;
    private bool _useCelsius;
    private bool _excludeNotchFromCapture;
    private bool _radialRingEnabled = true;
    private bool _brightnessEdgeSliderEnabled = true;
    private bool _izzyPetEnabled = true;
    private bool _findMyOfflinePrivacyMode = true;

    public static readonly IReadOnlyList<GlassPresetSpec> AllPresets =
    [
        new GlassPresetSpec(
            GlassPresetId.DeepObsidian,
            "Deep Obsidian",
            TintColor: Color.FromArgb(255, 8, 10, 15),
            NotchTintOpacity: 0.80f,
            NotchLuminosityOpacity: 0.88f,
            DockTintOpacity: 0.78f,
            DockLuminosityOpacity: 0.86f,
            AltTabTintOpacity: 0.24f,
            AltTabLuminosityOpacity: 0.36f,
            NotchSurfaceFill: Color.FromArgb(238, 8, 10, 15),
            DockSurfaceFill: Color.FromArgb(230, 8, 10, 15),
            SpecularBorder: Color.FromArgb(42, 255, 255, 255),
            FallbackColor: Color.FromArgb(244, 8, 10, 15),
            IsLight: false),
        new GlassPresetSpec(
            GlassPresetId.FrostedGlass,
            "Frosted Glass",
            TintColor: Color.FromArgb(255, 12, 15, 22),
            NotchTintOpacity: 0.68f,
            NotchLuminosityOpacity: 0.80f,
            DockTintOpacity: 0.66f,
            DockLuminosityOpacity: 0.78f,
            AltTabTintOpacity: 0.20f,
            AltTabLuminosityOpacity: 0.30f,
            NotchSurfaceFill: Color.FromArgb(212, 12, 15, 22),
            DockSurfaceFill: Color.FromArgb(204, 11, 14, 20),
            SpecularBorder: Color.FromArgb(54, 255, 255, 255),
            FallbackColor: Color.FromArgb(236, 12, 15, 22),
            IsLight: false),
        new GlassPresetSpec(
            GlassPresetId.Daylight,
            "Clear Slate",
            TintColor: Color.FromArgb(255, 26, 33, 48),
            NotchTintOpacity: 0.56f,
            NotchLuminosityOpacity: 0.72f,
            DockTintOpacity: 0.56f,
            DockLuminosityOpacity: 0.72f,
            AltTabTintOpacity: 0.16f,
            AltTabLuminosityOpacity: 0.26f,
            NotchSurfaceFill: Color.FromArgb(196, 22, 28, 42),
            DockSurfaceFill: Color.FromArgb(190, 22, 28, 42),
            SpecularBorder: Color.FromArgb(68, 255, 255, 255),
            FallbackColor: Color.FromArgb(224, 26, 33, 48),
            IsLight: false)
    ];

    public event EventHandler<GlassPresetSpec>? PresetChanged;
    public event EventHandler<NotchVisibilityMode>? NotchVisibilityModeChanged;
    public event EventHandler<bool>? ThinStripRestingModeChanged;
    public event EventHandler? DisplayPreferencesChanged;

    public bool ExcludeNotchFromCapture
    {
        get => _excludeNotchFromCapture;
        set
        {
            if (_excludeNotchFromCapture == value) return;
            _excludeNotchFromCapture = value;
            DisplayPreferencesChanged?.Invoke(this, EventArgs.Empty);
            SaveToDisk();
        }
    }

    public bool RadialRingEnabled
    {
        get => _radialRingEnabled;
        set
        {
            if (_radialRingEnabled == value) return;
            _radialRingEnabled = value;
            SaveToDisk();
        }
    }

    public bool BrightnessEdgeSliderEnabled
    {
        get => _brightnessEdgeSliderEnabled;
        set
        {
            if (_brightnessEdgeSliderEnabled == value) return;
            _brightnessEdgeSliderEnabled = value;
            SaveToDisk();
        }
    }

    public bool IzzyPetEnabled
    {
        get => _izzyPetEnabled;
        set
        {
            if (_izzyPetEnabled == value) return;
            _izzyPetEnabled = value;
            SaveToDisk();
        }
    }

    public bool FindMyOfflinePrivacyMode
    {
        get => _findMyOfflinePrivacyMode;
        set
        {
            if (_findMyOfflinePrivacyMode == value) return;
            _findMyOfflinePrivacyMode = value;
            SaveToDisk();
        }
    }

    public bool Use24HourClock
    {
        get => _use24HourClock;
        set
        {
            if (_use24HourClock == value) return;
            _use24HourClock = value;
            DisplayPreferencesChanged?.Invoke(this, EventArgs.Empty);
            SaveToDisk();
        }
    }

    public bool ShowDockWindowPreviews { get; set; } = true;
    public bool EnableWindowSnapHotkeys { get; set; } = true;
    public string PlayniteLibraryPath { get; set; } = string.Empty;
    public string AdGuardHomeUrl { get; set; } = string.Empty;
    public string AdGuardHomeUsername { get; set; } = string.Empty;
    public string SunshineUrl { get; set; } = string.Empty;
    public List<string> DiscordQuickLinks { get; set; } = [];
    private static string AdGuardSecretPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nectar",
        "adguard.key");

    public static string LoadAdGuardPassword()
    {
        try
        {
            if (!File.Exists(AdGuardSecretPath)) return string.Empty;
            return Win32InteropHelper.UnprotectSecret(File.ReadAllText(AdGuardSecretPath)) ?? string.Empty;
        }
        catch { return string.Empty; }
    }

    public static void SaveAdGuardPassword(string? password)
    {
        try
        {
            string? dir = Path.GetDirectoryName(AdGuardSecretPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (string.IsNullOrEmpty(password))
            {
                if (File.Exists(AdGuardSecretPath)) File.Delete(AdGuardSecretPath);
                return;
            }
            string? enc = Win32InteropHelper.ProtectSecret(password);
            if (!string.IsNullOrEmpty(enc)) File.WriteAllText(AdGuardSecretPath, enc);
        }
        catch { }
    }

    public DropTabStyle DropTabStyle => _dropTabStyle;
    public PhoneTabStyle PhoneTabStyle => _phoneTabStyle;
    public DateTimeOffset? SideStoreLastRefreshUtc => _sideStoreLastRefreshUtc;

    public void MarkSideStoreRefreshedNow(bool persist = true)
    {
        _sideStoreLastRefreshUtc = DateTimeOffset.UtcNow;
        if (persist) SaveToDisk();
    }
    public event EventHandler? TabStyleChanged;

    public void SetDropTabStyle(DropTabStyle style, bool persist = true)
    {
        if (_dropTabStyle == style) return;
        _dropTabStyle = style;
        if (persist && !_suppressAutoSave) SaveToDisk();
        TabStyleChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetPhoneTabStyle(PhoneTabStyle style, bool persist = true)
    {
        if (_phoneTabStyle == style) return;
        _phoneTabStyle = style;
        if (persist && !_suppressAutoSave) SaveToDisk();
        TabStyleChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool UseCelsius
    {
        get => _useCelsius;
        set
        {
            if (_useCelsius == value) return;
            _useCelsius = value;
            DisplayPreferencesChanged?.Invoke(this, EventArgs.Empty);
            SaveToDisk();
        }
    }

    public string FormatTime(DateTime dt) =>
        dt.ToString(_use24HourClock ? "HH:mm" : "h:mm tt");

    public string FormatTime(DateTimeOffset dto) =>
        FormatTime(dto.LocalDateTime);

    public GlassPresetId ActivePresetId => _activePreset;
    public bool WallpaperTint {get;private set;}
    private Color? wallpaper;
    private int wallpaperVersion;
    public GlassPresetSpec CurrentPreset => Preview(_activePreset);
    public GlassPresetSpec Preview(GlassPresetId id)=>WallpaperGlass.Apply(AllPresets[(int)id],wallpaper);
    public bool HasWallpaperSample=>wallpaper.HasValue;
    public async void SetWallpaperTint(bool enabled,bool persist=true)
    {
        int version=++wallpaperVersion;
        WallpaperTint=enabled;
        if(persist)SaveToDisk();
        Color? next=enabled?await WallpaperGlass.Sample():null;
        if(version!=wallpaperVersion)return;
        wallpaper=next;
        PresetChanged?.Invoke(this,CurrentPreset);
    }

    public NotchVisibilityMode NotchVisibilityMode
    {
        get => _notchVisibilityMode;
        set
        {
            if (_notchVisibilityMode == value) return;
            _notchVisibilityMode = value;
            NotchVisibilityModeChanged?.Invoke(this, _notchVisibilityMode);
            SaveToDisk();
        }
    }

    public bool ThinStripRestingMode
    {
        get => _thinStripRestingMode;
        set
        {
            if (_thinStripRestingMode == value) return;
            _thinStripRestingMode = value;
            ThinStripRestingModeChanged?.Invoke(this, _thinStripRestingMode);
            SaveToDisk();
        }
    }

    public void SelectPreset(GlassPresetId id)
    {
        if (_activePreset == id) return;
        _activePreset = id;
        PresetChanged?.Invoke(this, CurrentPreset);
        SaveToDisk();
    }

    private static string SettingsFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nectar", "settings.json");

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    private string? _lastSavedJson;

    private static string DockOrderFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nectar", "dock_order.json");

    public void SaveToDisk()
    {
        if (_suppressAutoSave) return;
        try
        {
            lock (_saveSync)
            {
                string json = ExportToJson();
                if (string.Equals(json, _lastSavedJson, StringComparison.Ordinal)) return;
                string path = SettingsFilePath;
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = path + ".tmp";
                string bak = path + ".bak";
                byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(json);
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    fs.Write(utf8, 0, utf8.Length);
                    fs.Flush(flushToDisk: true);
                }
                if (File.Exists(path))
                {
                    try { File.Copy(path, bak, overwrite: true); } catch { }
                }
                File.Move(tmp, path, overwrite: true);
                _lastSavedJson = json;
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"SettingsService.SaveToDisk error: {ex.Message}");
        }
    }

    public bool LoadFromDisk()
    {
        try
        {
            string path = SettingsFilePath;
            string bak = path + ".bak";
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                if (TryImportFromJson(json, out _, isStartupLoad: true))
                {
                    _lastSavedJson = json;
                    return true;
                }
                // Quarantine corrupt settings file before trying backup so auto-save never silently clobbers it
                try
                {
                    string corrupt = path + ".corrupt";
                    File.Move(path, corrupt, overwrite: true);
                    Win32InteropHelper.Log($"SettingsService.LoadFromDisk quarantined corrupt settings to {corrupt}");
                }
                catch { }
            }
            if (File.Exists(bak))
            {
                string bakJson = File.ReadAllText(bak);
                if (TryImportFromJson(bakJson, out _, isStartupLoad: true))
                {
                    Win32InteropHelper.Log("SettingsService.LoadFromDisk recovered settings from settings.json.bak");
                    return true;
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"SettingsService.LoadFromDisk error: {ex.Message}");
            return false;
        }
    }

    public IReadOnlyList<string> LoadPinnedDockOrder()
    {
        try
        {
            string path = DockOrderFilePath;
            if (!File.Exists(path)) return [];
            var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path));
            return list is { Count: > 0 } ? list : [];
        }
        catch
        {
            return [];
        }
    }

    public void SavePinnedDockOrder(IReadOnlyList<string> order)
    {
        try
        {
            lock (_saveSync)
            {
                string path = DockOrderFilePath;
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(order));
                File.Move(tmp, path, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"SettingsService.SavePinnedDockOrder error: {ex.Message}");
        }
    }

    public string ExportToJson()
    {
        var snapshot = new NectarSettingsSnapshot
        {
            WallpaperTint=WallpaperTint,
            GlassPreset = _activePreset.ToString(),
            MatchWindowsAccent = App.Accent.MatchWindowsAccent,
            ManualAccentHex = App.Accent.ManualAccentHex,
            HideTaskbar = App.Taskbar.HideTaskbar,
            AltTabEnabled = App.AltTabHook.PersistedIsEnabled,
            Use24HourClock = _use24HourClock,
            UseCelsius = _useCelsius,
            ShowDockWindowPreviews = ShowDockWindowPreviews,
            EnableWindowSnapHotkeys = EnableWindowSnapHotkeys,
            RadialRingEnabled = _radialRingEnabled,
            BrightnessEdgeSliderEnabled = _brightnessEdgeSliderEnabled,
            IzzyPetEnabled = _izzyPetEnabled,
            NotchHotkeyPreset = App.AltTabHook.NotchHotkeyPreset.ToString(),
            SpotlightHotkeyPreset = App.AltTabHook.SpotlightHotkeyPreset.ToString(),
            DockVisibilityMode = App.Dock.VisibilityMode.ToString(),
            NotchVisibilityMode = _notchVisibilityMode.ToString(),
            ThinStripRestingMode = _thinStripRestingMode,
            DropTabStyle = _dropTabStyle.ToString(),
            PhoneTabStyle = _phoneTabStyle.ToString(),
            SuppressNativeToasts = App.Notifications.SuppressNativeToasts,
            ExcludeNotchFromCapture = _excludeNotchFromCapture,
            GamingModeManualOverride = App.GamingMode.ManualOverride,
            CalendarIcsUrls = [.. App.Calendar.FeedUrls],
            FanControlPath = App.Telemetry.FanControlPath,
            FanControlApiUrl = App.Telemetry.FanControlApiUrl,
            HasCustomFanProfiles = App.Telemetry.HasCustomFanProfiles,
            FanProfiles = App.Telemetry.HasCustomFanProfiles ? [.. App.Telemetry.FanProfiles] : [],
            BlueBubblesServerUrl = App.BlueBubbles.ServerUrl,
            BlueBubblesPollSeconds = App.BlueBubbles.PollSeconds,
            SignalRgbPresets = [.. App.SignalRgb.Presets],
            SignalRgbUdp = App.SignalRgb.UdpConfig,
            IPhoneLinkPath = App.IPhoneLink.CustomPath,
            IPhoneLinkAutoClickMirror = App.IPhoneLink.AutoClickStartMirroring,
            SideStoreLastRefreshUtc = _sideStoreLastRefreshUtc?.ToString("O"),
            AdaptiveEnabled = App.Adaptive.Enabled,
            AdaptiveAutoApplyEnabled = App.Adaptive.AutoApplyEnabled,
            AdaptiveAutoApplyFanControl = App.Adaptive.AutoApplyFanControl,
            AdaptiveCooldownSeconds = App.Adaptive.CooldownSeconds,
            AdaptiveMappings = App.Adaptive.ExportMappings(),
            PinnedDockOrder = [.. App.Dock.GetPinnedOrder()],
            ClipboardSyncEnabled = App.ClipboardSync.Enabled,
            UpdateChannel = (int)App.Updater.Channel,
            UpdateCheckIntervalHours = App.Updater.CheckIntervalHours,
            ReplaceWinKeyWithSpotlight = App.AltTabHook.PersistedReplaceWinKeyWithSpotlight,
            FindMyOfflinePrivacyMode = _findMyOfflinePrivacyMode,
            SunshineRtspPort = App.StreamingMode.RtspPort,
            SunshineLogPath = App.StreamingMode.SunshineLogPath,
            SunshineDisconnectDebouncePolls = App.StreamingMode.DisconnectDebouncePolls,
            SunshineUseSessionFlag = App.StreamingMode.UseSessionFlag,
            SunshineManualOverride = App.StreamingMode.ManualOverride,
            ClipboardSyncPeerUrl = App.ClipboardSync.PeerUrl,
            ClipboardSyncListenPort = App.ClipboardSync.ListenPort,
            MediaBlockedApps = [.. App.Media.BlockedApps],
            PlayniteLibraryPath = PlayniteLibraryPath,
            AdGuardHomeUrl = AdGuardHomeUrl,
            AdGuardHomeUsername = AdGuardHomeUsername,
            SunshineUrl = SunshineUrl,
            DiscordQuickLinks = [.. DiscordQuickLinks],
            Integrations = App.Integrations.ExportConfigs(),
            FocusDimmerIntensityPercent = (int)Math.Round(App.FocusDimmer.Intensity * 100.0),
            ShakeShelfEnabled = _radialRingEnabled,
            DownloadCatcherEnabled = App.RecentFileCatcher.IsEnabled,
            AutoDeleteUsedScreenshots = App.RecentFileCatcher.AutoDeleteUsedScreenshots,
            DictationEndpointUrl = App.Dictation.EndpointUrl,
            WakeAnchorEnabled = App.WakeAnchor.IsEnabled,
            AutoMuteOnUnplugEnabled = App.HeadphoneAutoMute.IsEnabled,
            CleanCopyUrlScrubEnabled = App.ClipboardHistory.CleanCopyUrlScrubEnabled
        };

        return JsonSerializer.Serialize(snapshot, IndentedJson);
    }

    public bool TryImportFromJson(string json, out string statusMessage)
        => TryImportFromJson(json, out statusMessage, isStartupLoad: false);

    private bool TryImportFromJson(string json, out string statusMessage, bool isStartupLoad)
    {
        bool prevSuppress = _suppressAutoSave;
        bool imported = false;
        _suppressAutoSave = true;
        try
        {
            var snap = JsonSerializer.Deserialize<NectarSettingsSnapshot>(json);
            if (snap is null)
            {
                statusMessage = "Invalid settings JSON.";
                return false;
            }

            SetWallpaperTint(snap.WallpaperTint,false);
            if (Enum.TryParse<GlassPresetId>(snap.GlassPreset, ignoreCase: true, out var preset))
            {
                SelectPreset(preset);
            }

            if (!string.IsNullOrWhiteSpace(snap.ManualAccentHex))
            {
                App.Accent.TrySetManualAccentHex(snap.ManualAccentHex, applyIfManual: false);
            }
            App.Accent.MatchWindowsAccent = snap.MatchWindowsAccent;
            if (!snap.MatchWindowsAccent && !string.IsNullOrWhiteSpace(snap.ManualAccentHex))
            {
                App.Accent.TrySetManualAccentHex(snap.ManualAccentHex, applyIfManual: true);
            }

            App.Taskbar.HideTaskbar = snap.HideTaskbar;
            App.AltTabHook.IsEnabled = snap.AltTabEnabled;
            if (Enum.TryParse<NotchHotkeyPreset>(snap.NotchHotkeyPreset, ignoreCase: true, out var hotkeyPreset))
            {
                App.AltTabHook.NotchHotkeyPreset = hotkeyPreset;
            }
            if (Enum.TryParse<SpotlightHotkeyPreset>(snap.SpotlightHotkeyPreset, ignoreCase: true, out var spotPreset))
            {
                App.AltTabHook.SpotlightHotkeyPreset = spotPreset;
            }
            Use24HourClock = snap.Use24HourClock;
            UseCelsius = snap.UseCelsius;
            ShowDockWindowPreviews = snap.ShowDockWindowPreviews;
            EnableWindowSnapHotkeys = snap.EnableWindowSnapHotkeys;
            _radialRingEnabled = snap.RadialRingEnabled && snap.ShakeShelfEnabled;
            _brightnessEdgeSliderEnabled = snap.BrightnessEdgeSliderEnabled;
            _izzyPetEnabled = snap.IzzyPetEnabled;

            if (Enum.TryParse<DockVisibilityMode>(snap.DockVisibilityMode, ignoreCase: true, out var mode))
            {
                App.Dock.VisibilityMode = mode;
            }

            if (Enum.TryParse<NotchVisibilityMode>(snap.NotchVisibilityMode, ignoreCase: true, out var notchMode))
            {
                NotchVisibilityMode = notchMode;
            }
            ThinStripRestingMode = snap.ThinStripRestingMode;

            if (Enum.TryParse<DropTabStyle>(snap.DropTabStyle, ignoreCase: true, out var dropStyle))
            {
                SetDropTabStyle(dropStyle, persist: false);
            }

            if (Enum.TryParse<PhoneTabStyle>(snap.PhoneTabStyle, ignoreCase: true, out var phoneStyle))
            {
                SetPhoneTabStyle(phoneStyle, persist: false);
            }

            App.Notifications.SetSuppressNativeToasts(snap.SuppressNativeToasts);
            ExcludeNotchFromCapture = snap.ExcludeNotchFromCapture;
            App.GamingMode.ManualOverride = snap.GamingModeManualOverride;
            App.Calendar.SetFeedUrls(snap.CalendarIcsUrls ?? []);
            App.Telemetry.FanControlPath = snap.FanControlPath ?? string.Empty;
            App.Telemetry.FanControlApiUrl = snap.FanControlApiUrl ?? string.Empty;
            if (snap.HasCustomFanProfiles && snap.FanProfiles is { Count: > 0 })
            {
                App.Telemetry.SetFanProfiles(snap.FanProfiles);
            }
            else
            {
                App.Telemetry.RefreshDiscoveredFanProfiles(force: true);
            }

            if (!string.IsNullOrWhiteSpace(snap.BlueBubblesServerUrl))
            {
                bool reusePwd = ReliabilityHelpers.ShouldReuseSavedBlueBubblesPassword(
                    isStartupLoad,
                    App.BlueBubbles.ServerUrl,
                    snap.BlueBubblesServerUrl);
                string pwd = reusePwd
                    ? (!string.IsNullOrWhiteSpace(App.BlueBubbles.Password)
                        ? App.BlueBubbles.Password
                        : BlueBubblesService.LoadProtectedPassword(snap.BlueBubblesServerUrl, allowLegacyUnbound: isStartupLoad))
                    : string.Empty;
                App.BlueBubbles.Configure(snap.BlueBubblesServerUrl, pwd, snap.BlueBubblesPollSeconds, persistPassword: false);
            }
            App.IPhoneLink.CustomPath = snap.IPhoneLinkPath ?? string.Empty;
            App.IPhoneLink.AutoClickStartMirroring = snap.IPhoneLinkAutoClickMirror;
            if (!string.IsNullOrWhiteSpace(snap.SideStoreLastRefreshUtc) &&
                DateTimeOffset.TryParse(snap.SideStoreLastRefreshUtc, out var parsedSs))
                _sideStoreLastRefreshUtc = parsedSs;
            if (snap.MediaBlockedApps is { Count: > 0 })
            {
                App.Media.SetBlockedApps(snap.MediaBlockedApps);
            }
            PlayniteLibraryPath = snap.PlayniteLibraryPath ?? string.Empty;
            AdGuardHomeUrl = snap.AdGuardHomeUrl ?? string.Empty;
            AdGuardHomeUsername = snap.AdGuardHomeUsername ?? string.Empty;
            SunshineUrl = snap.SunshineUrl ?? string.Empty;
            DiscordQuickLinks = snap.DiscordQuickLinks is { Count: > 0 } ? [.. snap.DiscordQuickLinks] : [];

            // On startup, AdaptiveEngineService loads its own persisted config + trained model during Adaptive.Initialize().
            if (!isStartupLoad)
            {
                App.Adaptive.Enabled = snap.AdaptiveEnabled;
                App.Adaptive.AutoApplyEnabled = snap.AdaptiveAutoApplyEnabled;
                App.Adaptive.AutoApplyFanControl = snap.AdaptiveAutoApplyFanControl;
                App.Adaptive.CooldownSeconds = snap.AdaptiveCooldownSeconds;
                App.Adaptive.ImportMappings(snap.AdaptiveMappings);
                App.Adaptive.SaveConfiguration();
            }

            App.Updater.Channel = snap.UpdateChannel == 1 ? UpdateChannel.Prerelease : UpdateChannel.Stable;
            App.Updater.CheckIntervalHours = snap.UpdateCheckIntervalHours;
            App.AltTabHook.ReplaceWinKeyWithSpotlight = snap.ReplaceWinKeyWithSpotlight;

            App.ClipboardSync.Configure(
                snap.ClipboardSyncEnabled,
                snap.ClipboardSyncPeerUrl,
                snap.ClipboardSyncListenPort,
                sharedSecret: null,
                persistSecret: false);

            if (snap.PinnedDockOrder is { Count: > 0 })
            {
                App.Dock.ApplyPinnedOrder(snap.PinnedDockOrder);
                if (!isStartupLoad) SavePinnedDockOrder(snap.PinnedDockOrder);
            }
            if (snap.SignalRgbPresets is { Count: > 0 })
            {
                App.SignalRgb.SetPresets(snap.SignalRgbPresets);
            }
            if (snap.SignalRgbUdp is not null)
            {
                App.SignalRgb.ConfigureUdp(snap.SignalRgbUdp);
            }
            _findMyOfflinePrivacyMode = snap.FindMyOfflinePrivacyMode;
            if (snap.SunshineRtspPort is >= 1 and <= 65535) App.StreamingMode.RtspPort = snap.SunshineRtspPort;
            if (!string.IsNullOrWhiteSpace(snap.SunshineLogPath)) App.StreamingMode.SunshineLogPath = snap.SunshineLogPath;
            if (snap.SunshineDisconnectDebouncePolls is >= 1 and <= 10) App.StreamingMode.DisconnectDebouncePolls = snap.SunshineDisconnectDebouncePolls;
            App.StreamingMode.UseSessionFlag = snap.SunshineUseSessionFlag;
            App.StreamingMode.SetManualOverride(snap.SunshineManualOverride);
            App.Integrations.ImportConfigs(snap.Integrations);
            App.FocusDimmer.SetIntensity(Math.Clamp(snap.FocusDimmerIntensityPercent, 20, 90) / 100.0);
            App.ShakeShelf.IsEnabled = _radialRingEnabled;
            App.RecentFileCatcher.IsEnabled = snap.DownloadCatcherEnabled;
            App.RecentFileCatcher.AutoDeleteUsedScreenshots = snap.AutoDeleteUsedScreenshots;
            if (!string.IsNullOrWhiteSpace(snap.DictationEndpointUrl) &&
                DictationAudioMath.TryNormalizeLocalEndpoint(snap.DictationEndpointUrl, out string validDictationUrl))
            {
                App.Dictation.EndpointUrl = validDictationUrl;
            }
            App.WakeAnchor.IsEnabled = snap.WakeAnchorEnabled;
            App.HeadphoneAutoMute.IsEnabled = snap.AutoMuteOnUnplugEnabled;
            App.ClipboardHistory.CleanCopyUrlScrubEnabled = snap.CleanCopyUrlScrubEnabled;

            imported = true;
            statusMessage = "Imported settings successfully.";
            return true;
        }
        catch (Exception ex)
        {
            statusMessage = $"Import failed: {ex.Message}";
            return false;
        }
        finally
        {
            _suppressAutoSave = prevSuppress;
            if (imported && !isStartupLoad && !_suppressAutoSave)
            {
                SaveToDisk();
            }
        }
    }
}
