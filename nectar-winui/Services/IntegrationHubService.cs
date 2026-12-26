using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services.Integrations;

namespace Nectar.WinUI.Services;

/// <summary>
/// Runtime coordinator for all 31 opt-in Nectar app integrations.
/// Runs zero background timers until at least one polling Notch/Alerts integration is enabled.
/// </summary>
public sealed class IntegrationHubService : IDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<string, IntegrationConfigEntry> _configs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };

    private readonly Dictionary<string, SteamDownloadState> _lastSteamStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EpicManifestItem> _lastEpicStates = new(StringComparer.OrdinalIgnoreCase);
    private OctoPrintJobStatus? _lastOctoPrintStatus;
    private bool _zoomMutedState;

    private System.Threading.Timer? _pollTimer;
    private int _pollInFlight;
    private bool _disposed;

    public IReadOnlyList<LiveIntegrationActivity> LiveActivities { get; private set; } = [];
    public IReadOnlyList<IntegrationAlertItem> ActiveAlerts { get; private set; } = [];
    public IReadOnlyList<SpotifyConnectDevice> SpotifyDevices { get; private set; } = [];
    public IReadOnlyList<XboxInstallProgress> XboxInstalls { get; private set; } = [];

    public event EventHandler? StateChanged;
    public event EventHandler<IntegrationAlertItem>? AlertRaised;

    public IntegrationHubService()
    {
        foreach (var desc in IntegrationCatalog.All)
        {
            _configs[desc.Id] = new IntegrationConfigEntry
            {
                Enabled = false,
                HasSavedSecret = HasSecretOnDisk(desc.Id)
            };
        }
    }

    public IReadOnlyDictionary<string, IntegrationConfigEntry> GetConfigsSnapshot()
    {
        lock (_sync)
        {
            return _configs.ToDictionary(
                kvp => kvp.Key,
                kvp => new IntegrationConfigEntry
                {
                    Enabled = kvp.Value.Enabled,
                    EndpointUrl = kvp.Value.EndpointUrl,
                    TargetPathOrId = kvp.Value.TargetPathOrId,
                    ExtraOption = kvp.Value.ExtraOption,
                    HasSavedSecret = HasSecretOnDisk(kvp.Key)
                },
                StringComparer.OrdinalIgnoreCase);
        }
    }

    public IntegrationConfigEntry GetConfig(string integrationId)
    {
        lock (_sync)
        {
            if (_configs.TryGetValue(integrationId, out var existing))
            {
                existing.HasSavedSecret = HasSecretOnDisk(integrationId);
                return existing;
            }
            var created = new IntegrationConfigEntry { Enabled = false, HasSavedSecret = HasSecretOnDisk(integrationId) };
            _configs[integrationId] = created;
            return created;
        }
    }

    public bool IsEnabled(string integrationId)
    {
        lock (_sync)
        {
            return _configs.TryGetValue(integrationId, out var cfg) && cfg.Enabled;
        }
    }

    public void UpdateConfig(
        string integrationId,
        bool enabled,
        string? endpointUrl,
        string? targetPathOrId,
        string? extraOption,
        string? newSecret = null,
        bool clearSecret = false)
    {
        if (IntegrationCatalog.FindById(integrationId) is null) return;

        lock (_sync)
        {
            if (!_configs.TryGetValue(integrationId, out var cfg))
            {
                cfg = new IntegrationConfigEntry();
                _configs[integrationId] = cfg;
            }
            cfg.Enabled = enabled;
            cfg.EndpointUrl = (endpointUrl ?? string.Empty).Trim();
            cfg.TargetPathOrId = (targetPathOrId ?? string.Empty).Trim();
            cfg.ExtraOption = (extraOption ?? string.Empty).Trim();

            if (clearSecret)
            {
                SaveSecret(integrationId, string.Empty);
            }
            else if (!string.IsNullOrEmpty(newSecret))
            {
                SaveSecret(integrationId, newSecret);
            }
            cfg.HasSavedSecret = HasSecretOnDisk(integrationId);
        }

        ReconcilePollingTimer();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetEnabled(string integrationId, bool enabled)
    {
        var cfg = GetConfig(integrationId);
        UpdateConfig(integrationId, enabled, cfg.EndpointUrl, cfg.TargetPathOrId, cfg.ExtraOption);
    }

    public Dictionary<string, IntegrationConfigEntry> ExportConfigs()
    {
        lock (_sync)
        {
            var exported = new Dictionary<string, IntegrationConfigEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in _configs)
            {
                if (!kvp.Value.Enabled &&
                    string.IsNullOrWhiteSpace(kvp.Value.EndpointUrl) &&
                    string.IsNullOrWhiteSpace(kvp.Value.TargetPathOrId) &&
                    string.IsNullOrWhiteSpace(kvp.Value.ExtraOption))
                {
                    continue;
                }
                exported[kvp.Key] = new IntegrationConfigEntry
                {
                    Enabled = kvp.Value.Enabled,
                    EndpointUrl = kvp.Value.EndpointUrl,
                    TargetPathOrId = kvp.Value.TargetPathOrId,
                    ExtraOption = kvp.Value.ExtraOption
                };
            }
            return exported;
        }
    }

    public void ImportConfigs(Dictionary<string, IntegrationConfigEntry>? imported)
    {
        lock (_sync)
        {
            foreach (var desc in IntegrationCatalog.All)
            {
                _configs[desc.Id] = new IntegrationConfigEntry
                {
                    Enabled = false,
                    HasSavedSecret = HasSecretOnDisk(desc.Id)
                };
            }
            if (imported is not null)
            {
                foreach (var kvp in imported)
                {
                    if (IntegrationCatalog.FindById(kvp.Key) is null || kvp.Value is null) continue;
                    _configs[kvp.Key] = new IntegrationConfigEntry
                    {
                        Enabled = kvp.Value.Enabled,
                        EndpointUrl = (kvp.Value.EndpointUrl ?? string.Empty).Trim(),
                        TargetPathOrId = (kvp.Value.TargetPathOrId ?? string.Empty).Trim(),
                        ExtraOption = (kvp.Value.ExtraOption ?? string.Empty).Trim(),
                        HasSavedSecret = HasSecretOnDisk(kvp.Key)
                    };
                }
            }
        }
        ReconcilePollingTimer();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ReconcilePollingTimer()
    {
        System.Threading.Timer? timerToDispose = null;
        lock (_sync)
        {
            if (_disposed) return;
            bool needsPolling = IntegrationCatalog.All.Any(d =>
                (d.Surface is IntegrationSurface.Notch or IntegrationSurface.Alerts or IntegrationSurface.Dock) &&
                _configs.TryGetValue(d.Id, out var c) && c.Enabled);

            if (needsPolling)
            {
                _pollTimer ??= new System.Threading.Timer(_ => _ = PollEnabledIntegrationsAsync(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(15));
            }
            else
            {
                timerToDispose = _pollTimer;
                _pollTimer = null;
                LiveActivities = [];
                ActiveAlerts = [];
                XboxInstalls = [];
            }
        }
        timerToDispose?.Dispose();
    }

    public async Task PollEnabledIntegrationsAsync()
    {
        if (_disposed || Interlocked.Exchange(ref _pollInFlight, 1) == 1) return;
        try
        {
            var activities = new List<LiveIntegrationActivity>();
            var alerts = new List<IntegrationAlertItem>();
            var nowUtc = DateTimeOffset.UtcNow;

            // 1. Zoom Workplace (window title check — zero network, disposes all OS Process handles)
            if (IsEnabled("zoom"))
            {
                var titles = new List<string>();
                Process[] procs = Process.GetProcesses();
                try
                {
                    foreach (var p in procs)
                    {
                        try
                        {
                            string title = p.MainWindowTitle;
                            if (!string.IsNullOrWhiteSpace(title)) titles.Add(title);
                        }
                        catch { }
                    }
                }
                finally
                {
                    foreach (var p in procs)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
                var zoomState = ZoomWorkplaceEngine.EvaluateFromWindowTitles(titles, _zoomMutedState);
                var act = ZoomWorkplaceEngine.BuildNotchActivity(zoomState);
                if (act is not null) activities.Add(act);
            }

            // 2. Steam Downloads (local appmanifest_*.acf)
            if (IsEnabled("steam"))
            {
                string steamApps = ResolveSteamAppsDir(GetConfig("steam").TargetPathOrId);
                if (Directory.Exists(steamApps))
                {
                    var states = new List<SteamDownloadState>();
                    foreach (string acf in Directory.EnumerateFiles(steamApps, "appmanifest_*.acf"))
                    {
                        try
                        {
                            var parsed = SteamDownloadEngine.ParseAppManifestAcf(File.ReadAllText(acf));
                            if (parsed is not null) states.Add(parsed);
                        }
                        catch { }
                    }
                    var newlyReady = SteamDownloadEngine.DetectNewlyReadyGames(_lastSteamStates, states);
                    foreach (var ready in newlyReady)
                    {
                        var alert = new IntegrationAlertItem(
                            $"steam:ready:{ready.AppId}",
                            "steam",
                            "Steam",
                            $"Ready to Play · {ready.Name}",
                            "Download finished.",
                            nowUtc,
                            ActionPayload: $"url:steam://rungameid/{ready.AppId}",
                            ActionLabel: "Play");
                        alerts.Add(alert);
                        AlertRaised?.Invoke(this, alert);
                    }
                    _lastSteamStates.Clear();
                    foreach (var s in states) _lastSteamStates[s.AppId] = s;
                    var act = SteamDownloadEngine.BuildNotchActivity(states);
                    if (act is not null) activities.Add(act);
                }
            }

            // 3. Blender Render (local log / status file)
            if (IsEnabled("blender"))
            {
                string logPath = GetConfig("blender").TargetPathOrId;
                if (!string.IsNullOrWhiteSpace(logPath) && File.Exists(logPath))
                {
                    try
                    {
                        var st = BlenderRenderEngine.ParseRenderLog(File.ReadAllText(logPath));
                        var act = BlenderRenderEngine.BuildNotchActivity(st);
                        if (act is not null) activities.Add(act);
                    }
                    catch { }
                }
            }

            // 4. DaVinci Resolve (local render status JSON)
            if (IsEnabled("davinci_resolve"))
            {
                string statusPath = GetConfig("davinci_resolve").TargetPathOrId;
                if (!string.IsNullOrWhiteSpace(statusPath) && File.Exists(statusPath))
                {
                    try
                    {
                        var st = DaVinciResolveEngine.ParseStatusJson(File.ReadAllText(statusPath));
                        var act = DaVinciResolveEngine.BuildNotchActivity(st);
                        if (act is not null) activities.Add(act);
                    }
                    catch { }
                }
            }

            // 5. Jellyfin (HTTP /Sessions)
            if (IsEnabled("jellyfin"))
            {
                var cfg = GetConfig("jellyfin");
                string token = LoadSecret("jellyfin");
                if (!string.IsNullOrWhiteSpace(cfg.EndpointUrl) && !string.IsNullOrWhiteSpace(token))
                {
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, $"{cfg.EndpointUrl.TrimEnd('/')}/Sessions");
                        req.Headers.TryAddWithoutValidation("X-Emby-Token", token);
                        using var resp = await _http.SendAsync(req);
                        if (resp.IsSuccessStatusCode)
                        {
                            var sessions = JellyfinSessionEngine.ParseSessionsJson(await resp.Content.ReadAsStringAsync());
                            var act = JellyfinSessionEngine.BuildNotchActivity(sessions);
                            if (act is not null) activities.Add(act);
                        }
                    }
                    catch { }
                }
            }

            // 6. Pi-hole (HTTP v6 / v5)
            if (IsEnabled("pihole"))
            {
                var cfg = GetConfig("pihole");
                if (!string.IsNullOrWhiteSpace(cfg.EndpointUrl))
                {
                    try
                    {
                        string baseUrl = cfg.EndpointUrl.TrimEnd('/');
                        string mode = (cfg.ExtraOption ?? "auto").Trim().ToLowerInvariant();
                        string? summaryJson = null;
                        string? topJson = null;
                        if (mode != "v5")
                        {
                            using var resp = await _http.GetAsync($"{baseUrl}/api/stats/summary");
                            if (resp.IsSuccessStatusCode) summaryJson = await resp.Content.ReadAsStringAsync();
                            using var topResp = await _http.GetAsync($"{baseUrl}/api/stats/top_domains");
                            if (topResp.IsSuccessStatusCode) topJson = await topResp.Content.ReadAsStringAsync();
                        }
                        if (string.IsNullOrWhiteSpace(summaryJson))
                        {
                            string key = LoadSecret("pihole");
                            string auth = string.IsNullOrWhiteSpace(key) ? string.Empty : $"&auth={Uri.EscapeDataString(key)}";
                            using var resp = await _http.GetAsync($"{baseUrl}/admin/api.php?summaryRaw{auth}");
                            if (resp.IsSuccessStatusCode) summaryJson = await resp.Content.ReadAsStringAsync();
                            using var topResp = await _http.GetAsync($"{baseUrl}/admin/api.php?topItems=3{auth}");
                            if (topResp.IsSuccessStatusCode) topJson = await topResp.Content.ReadAsStringAsync();
                        }
                        var parsed = PiHoleEngine.ParseSummaryJson(summaryJson, topJson);
                        var act = PiHoleEngine.BuildNotchActivity(parsed);
                        if (act is not null) activities.Add(act);
                    }
                    catch { }
                }
            }

            // 7. OctoPrint (HTTP /api/job)
            if (IsEnabled("octoprint"))
            {
                var cfg = GetConfig("octoprint");
                string apiKey = LoadSecret("octoprint");
                if (!string.IsNullOrWhiteSpace(cfg.EndpointUrl) && !string.IsNullOrWhiteSpace(apiKey))
                {
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, $"{cfg.EndpointUrl.TrimEnd('/')}/api/job");
                        req.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
                        using var resp = await _http.SendAsync(req);
                        if (resp.IsSuccessStatusCode)
                        {
                            var st = OctoPrintEngine.ParseJobJson(await resp.Content.ReadAsStringAsync());
                            var transAlert = OctoPrintEngine.DetectStateTransitionAlert(_lastOctoPrintStatus, st, nowUtc);
                            if (transAlert is not null)
                            {
                                alerts.Add(transAlert);
                                AlertRaised?.Invoke(this, transAlert);
                            }
                            _lastOctoPrintStatus = st;
                            var act = OctoPrintEngine.BuildNotchActivity(st);
                            if (act is not null) activities.Add(act);
                        }
                    }
                    catch { }
                }
            }

            // 8. Microsoft To Do (Graph My Day)
            if (IsEnabled("ms_todo"))
            {
                var cfg = GetConfig("ms_todo");
                string token = LoadSecret("ms_todo");
                if (!string.IsNullOrWhiteSpace(token))
                {
                    try
                    {
                        string graphBase = string.IsNullOrWhiteSpace(cfg.EndpointUrl) ? "https://graph.microsoft.com/v1.0" : cfg.EndpointUrl.TrimEnd('/');
                        string listId = string.IsNullOrWhiteSpace(cfg.TargetPathOrId) ? "tasks" : cfg.TargetPathOrId.Trim();
                        using var req = new HttpRequestMessage(HttpMethod.Get, $"{graphBase}/me/todo/lists/{Uri.EscapeDataString(listId)}/tasks?$filter=status ne 'completed'");
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        using var resp = await _http.SendAsync(req);
                        if (resp.IsSuccessStatusCode)
                        {
                            var tasks = MicrosoftTodoEngine.ParseTasksJson(await resp.Content.ReadAsStringAsync(), listId);
                            var act = MicrosoftTodoEngine.BuildNotchActivity(tasks);
                            if (act is not null) activities.Add(act);
                        }
                    }
                    catch { }
                }
            }

            // 9. Moodle Alerts
            if (IsEnabled("moodle"))
            {
                var cfg = GetConfig("moodle");
                string token = LoadSecret("moodle");
                int hours = int.TryParse(cfg.ExtraOption, out int h) ? h : 24;
                if (!string.IsNullOrWhiteSpace(cfg.EndpointUrl) && !string.IsNullOrWhiteSpace(token))
                {
                    try
                    {
                        long fromTs = nowUtc.ToUnixTimeSeconds();
                        string url = $"{cfg.EndpointUrl.TrimEnd('/')}/webservice/rest/server.php?wstoken={Uri.EscapeDataString(token)}&wsfunction=core_calendar_get_action_events_by_timesort&moodlewsrestformat=json&timesortfrom={fromTs}";
                        using var resp = await _http.GetAsync(url);
                        if (resp.IsSuccessStatusCode)
                        {
                            var quizzes = MoodleAlertsEngine.ParseActionEventsJson(await resp.Content.ReadAsStringAsync());
                            alerts.AddRange(MoodleAlertsEngine.BuildClosingWindowAlerts(quizzes, nowUtc, hours));
                        }
                    }
                    catch { }
                }
            }

            // 10. Outlook Flagged Emails
            if (IsEnabled("outlook"))
            {
                var cfg = GetConfig("outlook");
                string token = LoadSecret("outlook");
                if (!string.IsNullOrWhiteSpace(token))
                {
                    try
                    {
                        string graphBase = string.IsNullOrWhiteSpace(cfg.EndpointUrl) ? "https://graph.microsoft.com/v1.0" : cfg.EndpointUrl.TrimEnd('/');
                        using var req = new HttpRequestMessage(HttpMethod.Get, $"{graphBase}/me/messages?$filter=flag/flagStatus eq 'flagged'&$top=5");
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        using var resp = await _http.SendAsync(req);
                        if (resp.IsSuccessStatusCode)
                        {
                            var flagged = OutlookFlaggedEngine.ParseFlaggedMessagesJson(await resp.Content.ReadAsStringAsync());
                            alerts.AddRange(OutlookFlaggedEngine.BuildReminderAlerts(flagged, nowUtc));
                        }
                    }
                    catch { }
                }
            }

            // 11. Epic Games Launcher Updates
            if (IsEnabled("epic_games"))
            {
                var cfg = GetConfig("epic_games");
                string manifestDir = string.IsNullOrWhiteSpace(cfg.TargetPathOrId)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests")
                    : cfg.TargetPathOrId;
                if (Directory.Exists(manifestDir))
                {
                    var items = new List<EpicManifestItem>();
                    foreach (string f in Directory.EnumerateFiles(manifestDir, "*.item"))
                    {
                        try
                        {
                            var m = EpicGamesUpdateEngine.ParseManifestJson(File.ReadAllText(f));
                            if (m is not null) items.Add(m);
                        }
                        catch { }
                    }
                    var favs = (cfg.ExtraOption ?? string.Empty).Split([',', ';'], StringSplitOptions.RemoveEmptyEntries);
                    var epicAlerts = EpicGamesUpdateEngine.DetectFavoriteUpdatesFinished(_lastEpicStates, items, favs, nowUtc);
                    foreach (var ea in epicAlerts)
                    {
                        alerts.Add(ea);
                        AlertRaised?.Invoke(this, ea);
                    }
                    _lastEpicStates.Clear();
                    foreach (var it in items) _lastEpicStates[it.AppName] = it;
                }
            }

            // 12. Adobe Media Encoder Failed Exports
            if (IsEnabled("media_encoder"))
            {
                string logPath = ResolveAmeLogPath(GetConfig("media_encoder").TargetPathOrId);
                if (File.Exists(logPath))
                {
                    try
                    {
                        var entries = AdobeMediaEncoderEngine.ParseEncodingLog(File.ReadAllText(logPath));
                        alerts.AddRange(AdobeMediaEncoderEngine.BuildFailedExportAlerts(entries, nowUtc));
                    }
                    catch { }
                }
            }

            // 13. IntelliJ IDEA / Gradle Build Failures
            if (IsEnabled("intellij"))
            {
                string path = GetConfig("intellij").TargetPathOrId;
                if (!string.IsNullOrWhiteSpace(path))
                {
                    try
                    {
                        string? xmlFile = File.Exists(path)
                            ? path
                            : (Directory.Exists(path)
                                ? Directory.EnumerateFiles(path, "TEST-*.xml", SearchOption.AllDirectories)
                                    .OrderByDescending(File.GetLastWriteTimeUtc)
                                    .FirstOrDefault()
                                : null);
                        if (!string.IsNullOrWhiteSpace(xmlFile))
                        {
                            var summary = IntelliJGradleEngine.ParseJUnitXml(File.ReadAllText(xmlFile), Directory.Exists(path) ? path : null);
                            var alert = IntelliJGradleEngine.BuildAlert(summary, nowUtc);
                            if (alert is not null) alerts.Add(alert);
                        }
                    }
                    catch { }
                }
            }

            // 14. Xbox App Dock Install Progress
            if (IsEnabled("xbox"))
            {
                string path = GetConfig("xbox").TargetPathOrId;
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    try
                    {
                        XboxInstalls = XboxDockEngine.ParseInstallStatusJson(File.ReadAllText(path));
                    }
                    catch { }
                }
            }

            LiveActivities = activities;
            ActiveAlerts = IntegrationCatalog.DedupeAndCapAlerts(alerts);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            Interlocked.Exchange(ref _pollInFlight, 0);
        }
    }

    // ── Media: Spotify Connect ──────────────────────────────────────────────

    public async Task<IReadOnlyList<SpotifyConnectDevice>> RefreshSpotifyDevicesAsync()
    {
        if (!IsEnabled("spotify")) return [];
        string token = LoadSecret("spotify");
        if (string.IsNullOrWhiteSpace(token)) return [];
        try
        {
            string apiBase = string.IsNullOrWhiteSpace(GetConfig("spotify").EndpointUrl)
                ? "https://api.spotify.com"
                : GetConfig("spotify").EndpointUrl.TrimEnd('/');
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{apiBase}/v1/me/player/devices");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return [];
            SpotifyDevices = SpotifyConnectEngine.ParseDevicesJson(await resp.Content.ReadAsStringAsync());
            return SpotifyDevices;
        }
        catch { return []; }
    }

    public async Task<(bool Ok, string Message)> TransferSpotifyPlaybackAsync(string deviceId, string deviceName)
    {
        string token = LoadSecret("spotify");
        if (string.IsNullOrWhiteSpace(token)) return (false, "Add Spotify OAuth token in Settings → Integrations.");
        try
        {
            string apiBase = string.IsNullOrWhiteSpace(GetConfig("spotify").EndpointUrl)
                ? "https://api.spotify.com"
                : GetConfig("spotify").EndpointUrl.TrimEnd('/');
            using var req = new HttpRequestMessage(HttpMethod.Put, $"{apiBase}/v1/me/player");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(SpotifyConnectEngine.BuildTransferPlaybackPayload(deviceId, true), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req);
            return resp.IsSuccessStatusCode
                ? (true, $"Transferred Spotify playback to {deviceName}")
                : (false, $"Spotify transfer failed ({(int)resp.StatusCode})");
        }
        catch (Exception ex) { return (false, $"Spotify error: {ex.Message}"); }
    }

    // ── Controls: Slack Focus Sync, OBS Replay, Premiere Marker, Godot Run ──

    public async Task<(bool Ok, string Message)> SetSlackFocusStatusAsync(DateTimeOffset timerEndsAtUtc)
    {
        if (!IsEnabled("slack")) return (false, "Slack integration disabled.");
        string token = LoadSecret("slack");
        if (string.IsNullOrWhiteSpace(token)) return (false, "Add Slack user token (users.profile:write) in Settings.");
        var cfg = GetConfig("slack");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://slack.com/api/users.profile.set");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(
                SlackFocusStatusEngine.BuildSetFocusStatusPayload(cfg.TargetPathOrId, cfg.ExtraOption, timerEndsAtUtc),
                Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, $"Slack status update failed ({(int)resp.StatusCode})");
            }
            string body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
            {
                string err = doc.RootElement.TryGetProperty("error", out var errEl) ? errEl.GetString() ?? "unknown_error" : "unknown_error";
                return (false, $"Slack API rejected update: {err}");
            }
            return (true, "Slack focus status set until timer ends");
        }
        catch (Exception ex) { return (false, $"Slack error: {ex.Message}"); }
    }

    public async Task ClearSlackFocusStatusAsync()
    {
        if (!IsEnabled("slack")) return;
        string token = LoadSecret("slack");
        if (string.IsNullOrWhiteSpace(token)) return;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://slack.com/api/users.profile.set");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(SlackFocusStatusEngine.BuildClearFocusStatusPayload(), Encoding.UTF8, "application/json");
            using var _ = await _http.SendAsync(req);
        }
        catch { }
    }

    public async Task<(bool Ok, string Message)> SaveObsReplayBufferAsync()
    {
        var cfg = GetConfig("obs");
        string wsUrl = string.IsNullOrWhiteSpace(cfg.EndpointUrl) ? "ws://127.0.0.1:4455" : cfg.EndpointUrl.Trim();
        string password = LoadSecret("obs");
        try
        {
            using var ws = new ClientWebSocket();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await ws.ConnectAsync(new Uri(wsUrl), cts.Token);

            static async Task<string> ReceiveTextFrameAsync(ClientWebSocket socket, CancellationToken token)
            {
                var buffer = new byte[8192];
                using var ms = new MemoryStream();
                while (true)
                {
                    var res = await socket.ReceiveAsync(buffer, token);
                    if (res.MessageType == WebSocketMessageType.Close) return string.Empty;
                    if (res.Count > 0) ms.Write(buffer, 0, res.Count);
                    if (res.EndOfMessage || ms.Length > 262_144) break;
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }

            string helloJson = await ReceiveTextFrameAsync(ws, cts.Token);

            string? authStr = null;
            using (var doc = JsonDocument.Parse(helloJson))
            {
                if (doc.RootElement.TryGetProperty("d", out var d) &&
                    d.TryGetProperty("authentication", out var auth) &&
                    auth.TryGetProperty("salt", out var saltEl) &&
                    auth.TryGetProperty("challenge", out var chalEl))
                {
                    authStr = ObsReplayBufferEngine.ComputeAuthResponse(password, saltEl.GetString() ?? "", chalEl.GetString() ?? "");
                }
            }

            string identify = authStr is null
                ? "{\"op\":1,\"d\":{\"rpcVersion\":1}}"
                : JsonSerializer.Serialize(new { op = 1, d = new { rpcVersion = 1, authentication = authStr } });
            await ws.SendAsync(Encoding.UTF8.GetBytes(identify), WebSocketMessageType.Text, true, cts.Token);
            _ = await ReceiveTextFrameAsync(ws, cts.Token); // Identified

            await ws.SendAsync(Encoding.UTF8.GetBytes(ObsReplayBufferEngine.BuildSaveReplayBufferRequest("nectar-save")), WebSocketMessageType.Text, true, cts.Token);
            _ = await ReceiveTextFrameAsync(ws, cts.Token);

            await ws.SendAsync(Encoding.UTF8.GetBytes(ObsReplayBufferEngine.BuildGetLastReplayPathRequest("nectar-last")), WebSocketMessageType.Text, true, cts.Token);
            string lastJson = await ReceiveTextFrameAsync(ws, cts.Token);
            string? fileName = ObsReplayBufferEngine.ParseSavedReplayFilename(lastJson);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", cts.Token);

            return (true, string.IsNullOrEmpty(fileName) ? "OBS replay buffer saved" : $"Saved replay: {fileName}");
        }
        catch (Exception ex)
        {
            return (false, $"OBS WebSocket unreachable: {ex.Message}");
        }
    }

    public async Task<(bool Ok, string Message)> AddPremiereTimelineMarkerAsync(string? customLabel = null)
    {
        var cfg = GetConfig("premiere_pro");
        string label = string.IsNullOrWhiteSpace(customLabel)
            ? (string.IsNullOrWhiteSpace(cfg.TargetPathOrId) ? "Nectar Marker" : cfg.TargetPathOrId)
            : customLabel.Trim();
        string jsx = PremiereMarkerEngine.BuildMarkerExtendScript(label, cfg.ExtraOption);
        try
        {
            if (cfg.EndpointUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                cfg.EndpointUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                using var resp = await _http.PostAsync(cfg.EndpointUrl, new StringContent(jsx, Encoding.UTF8, "text/plain"));
                return resp.IsSuccessStatusCode ? (true, $"Premiere marker added: {label}") : (false, $"Premiere bridge HTTP {(int)resp.StatusCode}");
            }

            string dropDir = string.IsNullOrWhiteSpace(cfg.EndpointUrl)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nectar", "premiere-bridge")
                : cfg.EndpointUrl;
            Directory.CreateDirectory(dropDir);
            string scriptPath = Path.Combine(dropDir, "nectar-marker.jsx");
            File.WriteAllText(scriptPath, jsx, Encoding.UTF8);
            return (true, $"Premiere marker queued: {label}");
        }
        catch (Exception ex) { return (false, $"Premiere marker error: {ex.Message}"); }
    }

    public async Task<(bool Ok, string Message)> RunGodotCurrentSceneAsync()
    {
        var cfg = GetConfig("godot");
        string url = string.IsNullOrWhiteSpace(cfg.EndpointUrl) ? "http://127.0.0.1:6017/run" : cfg.EndpointUrl.Trim();
        try
        {
            using var resp = await _http.PostAsync(url, new StringContent(GodotControlEngine.BuildRunCurrentScenePayload(), Encoding.UTF8, "application/json"));
            var parsed = GodotControlEngine.ParsePluginResponseJson(await resp.Content.ReadAsStringAsync());
            if (!parsed.Ok && parsed.ScriptErrors.Count > 0)
            {
                var alert = new IntegrationAlertItem(
                    $"godot:err:{parsed.ScriptErrors[0]}",
                    "godot",
                    "Godot",
                    "Godot Script Error",
                    parsed.ScriptErrors[0],
                    DateTimeOffset.UtcNow,
                    IsUrgent: true);
                AlertRaised?.Invoke(this, alert);
                return (false, $"Godot error: {parsed.ScriptErrors[0]}");
            }
            return parsed.Ok
                ? (true, string.IsNullOrEmpty(parsed.ScenePath) ? "Running Godot scene" : $"Running {parsed.ScenePath}")
                : (false, "Godot editor plugin did not confirm scene launch");
        }
        catch (Exception ex) { return (false, $"Godot plugin bridge unreachable: {ex.Message}"); }
    }

    // ── Spotlight Actions ───────────────────────────────────────────────────

    public async Task<(bool Ok, string Message)> TriggerGoogleMeetActionAsync(string action)
    {
        var cfg = GetConfig("google_meet");
        string url = string.IsNullOrWhiteSpace(cfg.EndpointUrl) ? "http://127.0.0.1:6124/command" : cfg.EndpointUrl.Trim();
        try
        {
            using var resp = await _http.PostAsync(url, new StringContent(GoogleMeetSpotlightEngine.BuildExtensionCommandPayload(action), Encoding.UTF8, "application/json"));
            if (resp.IsSuccessStatusCode)
            {
                return (true, action == "raise_hand" ? "Toggled Raise Hand in Google Meet" : "Jumped to active Google Meet tab");
            }
        }
        catch { }

        try { Process.Start(new ProcessStartInfo("https://meet.google.com/") { UseShellExecute = true }); } catch { }
        return (true, "Opened Google Meet (configure extension bridge URL for tab jump / raise hand)");
    }

    public ObsidianAppendResult AppendObsidianDailyNote(string thought)
    {
        var cfg = GetConfig("obsidian");
        return ObsidianDailyNoteEngine.AppendTimestampedThought(cfg.TargetPathOrId, cfg.ExtraOption, thought, DateTimeOffset.Now);
    }

    public async Task<(bool Ok, string Message)> CaptureTodoistTaskAsync(string oneLineInput)
    {
        var parsed = TodoistQuickCaptureEngine.ParseOneLine(oneLineInput);
        if (string.IsNullOrWhiteSpace(parsed.Content)) return (false, "Enter a task to capture.");
        string token = LoadSecret("todoist");
        if (string.IsNullOrWhiteSpace(token)) return (false, "Add Todoist API token in Settings → Integrations.");
        try
        {
            string? projectId = string.IsNullOrWhiteSpace(GetConfig("todoist").TargetPathOrId) ? null : GetConfig("todoist").TargetPathOrId;
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.todoist.com/rest/v2/tasks");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(TodoistQuickCaptureEngine.BuildCreateTaskJson(parsed, projectId), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req);
            return resp.IsSuccessStatusCode
                ? (true, $"Added to Todoist: {parsed.Content}")
                : (false, $"Todoist API returned {(int)resp.StatusCode}");
        }
        catch (Exception ex) { return (false, $"Todoist error: {ex.Message}"); }
    }

    public async Task<(bool Ok, string Message)> CaptureGoogleTaskAsync(string input, string? highlightedText)
    {
        var cfg = GetConfig("google_tasks");
        var parsed = GoogleTasksSpotlightEngine.ParseCapture(input, highlightedText, cfg.TargetPathOrId);
        if (string.IsNullOrWhiteSpace(parsed.Title)) return (false, "Enter or highlight text for Google Tasks.");
        string token = LoadSecret("google_tasks");
        if (string.IsNullOrWhiteSpace(token)) return (false, "Add Google Tasks OAuth token in Settings → Integrations.");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://tasks.googleapis.com/tasks/v1/lists/{Uri.EscapeDataString(parsed.ListNameOrId)}/tasks");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(GoogleTasksSpotlightEngine.BuildTaskPayloadJson(parsed), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req);
            return resp.IsSuccessStatusCode
                ? (true, $"Added to Google Tasks: {parsed.Title}")
                : (false, $"Google Tasks API returned {(int)resp.StatusCode}");
        }
        catch (Exception ex) { return (false, $"Google Tasks error: {ex.Message}"); }
    }

    public async Task<(bool Ok, string Message)> CreateGoogleCalendarEventAsync(string commandInput)
    {
        var cfg = GetConfig("google_calendar");
        int duration = int.TryParse(cfg.ExtraOption, out int mins) ? mins : 60;
        var parsed = GoogleCalendarSpotlightEngine.ParseEventCommand(commandInput, DateTimeOffset.Now, duration);
        string token = LoadSecret("google_calendar");
        if (!string.IsNullOrWhiteSpace(token))
        {
            try
            {
                string calId = string.IsNullOrWhiteSpace(cfg.TargetPathOrId) ? "primary" : cfg.TargetPathOrId;
                using var req = new HttpRequestMessage(HttpMethod.Post, $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(calId)}/events?sendUpdates=all");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Content = new StringContent(GoogleCalendarSpotlightEngine.BuildApiEventJson(parsed), Encoding.UTF8, "application/json");
                using var resp = await _http.SendAsync(req);
                if (resp.IsSuccessStatusCode) return (true, $"Created event: {parsed.Title}");
            }
            catch { }
        }

        string templateUrl = GoogleCalendarSpotlightEngine.BuildWebTemplateUrl(parsed);
        try { Process.Start(new ProcessStartInfo(templateUrl) { UseShellExecute = true }); } catch { }
        return (true, $"Opened Google Calendar draft: {parsed.Title}");
    }

    public IReadOnlyList<UnityProjectEntry> LoadUnityProjects()
    {
        var cfg = GetConfig("unity_hub");
        string projectsFile = string.IsNullOrWhiteSpace(cfg.ExtraOption)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UnityHub", "projects-v1.json")
            : cfg.ExtraOption;
        if (!File.Exists(projectsFile)) return [];

        string editorsRoot = string.IsNullOrWhiteSpace(cfg.TargetPathOrId)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Unity", "Hub", "Editor")
            : cfg.TargetPathOrId;

        var editors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(editorsRoot))
        {
            foreach (string dir in Directory.EnumerateDirectories(editorsRoot))
            {
                string ver = Path.GetFileName(dir);
                string exe = Path.Combine(dir, "Editor", "Unity.exe");
                if (File.Exists(exe)) editors[ver] = exe;
            }
        }

        try { return UnityHubSpotlightEngine.ParseProjectsJson(File.ReadAllText(projectsFile), editors); }
        catch { return []; }
    }

    // ── Drop Actions (Notion & Non-Destructive Photoshop) ───────────────────

    public async Task<(bool Ok, string Message)> SendToNotionDatabaseAsync(string text, string? sourceUrl = null)
    {
        var cfg = GetConfig("notion");
        string token = LoadSecret("notion");
        if (string.IsNullOrWhiteSpace(cfg.TargetPathOrId) || string.IsNullOrWhiteSpace(token))
        {
            return (false, "Configure Notion Database ID and Integration Secret in Settings.");
        }
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.notion.com/v1/pages");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.TryAddWithoutValidation("Notion-Version", "2022-06-28");
            req.Content = new StringContent(
                NotionDropEngine.BuildCreateDatabasePageJson(cfg.TargetPathOrId, text, sourceUrl, cfg.ExtraOption),
                Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req);
            return resp.IsSuccessStatusCode
                ? (true, "Saved entry to Notion database")
                : (false, $"Notion API returned {(int)resp.StatusCode}");
        }
        catch (Exception ex) { return (false, $"Notion error: {ex.Message}"); }
    }

    public (bool Ok, string Message) RunPhotoshopActionOnImage(string imagePath)
    {
        if (!PhotoshopDropEngine.IsSupportedImageFile(imagePath) || !File.Exists(imagePath))
        {
            return (false, "Drop a valid image file to run a Photoshop action.");
        }
        var cfg = GetConfig("photoshop");
        string actionName = string.IsNullOrWhiteSpace(cfg.TargetPathOrId) ? "Auto Tone" : cfg.TargetPathOrId;
        string actionSet = string.IsNullOrWhiteSpace(cfg.ExtraOption) ? "Default Actions" : cfg.ExtraOption;
        try
        {
            var plan = PhotoshopDropEngine.BuildNonDestructiveActionPlan(imagePath, actionName, actionSet);
            File.Copy(plan.OriginalFilePath, plan.NonDestructiveCopyPath, overwrite: true);
            string jsxPath = Path.Combine(Path.GetTempPath(), $"nectar-ps-{Guid.NewGuid():N}.jsx");
            File.WriteAllText(jsxPath, plan.ExtendScriptContent, Encoding.UTF8);
            Process.Start(new ProcessStartInfo(jsxPath) { UseShellExecute = true });
            return (true, $"Running '{actionName}' on copy: {Path.GetFileName(plan.NonDestructiveCopyPath)} (original kept intact)");
        }
        catch (Exception ex) { return (false, $"Photoshop action failed: {ex.Message}"); }
    }

    // ── Notch Action Execution ──────────────────────────────────────────────

    public async Task<(bool Ok, string Message)> ExecuteIntegrationActionAsync(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return (false, string.Empty);

        if (payload.Equals("integration:zoom:toggle_mute", StringComparison.OrdinalIgnoreCase))
        {
            _zoomMutedState = !_zoomMutedState;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return (true, _zoomMutedState ? "Zoom marked muted (Alt+A)" : "Zoom marked unmuted (Alt+A)");
        }

        if (payload.StartsWith("integration:ms_todo:complete:", StringComparison.OrdinalIgnoreCase))
        {
            string rest = payload["integration:ms_todo:complete:".Length..];
            string[] parts = rest.Split('|');
            if (parts.Length == 2)
            {
                string token = LoadSecret("ms_todo");
                if (string.IsNullOrWhiteSpace(token)) return (false, "Configure MS To Do token in Settings.");
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Patch, $"https://graph.microsoft.com/v1.0/me/todo/lists/{Uri.EscapeDataString(parts[0])}/tasks/{Uri.EscapeDataString(parts[1])}");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    req.Content = new StringContent(MicrosoftTodoEngine.BuildCompleteTaskPayload(), Encoding.UTF8, "application/json");
                    using var resp = await _http.SendAsync(req);
                    if (resp.IsSuccessStatusCode)
                    {
                        _ = PollEnabledIntegrationsAsync();
                        return (true, "Checked off Microsoft To Do task");
                    }
                }
                catch { }
            }
            return (false, "Could not complete Microsoft To Do task.");
        }

        if (payload.StartsWith("openfile:", StringComparison.OrdinalIgnoreCase))
        {
            string filePath = payload["openfile:".Length..];
            if (File.Exists(filePath))
            {
                try { Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true }); return (true, $"Opened {Path.GetFileName(filePath)}"); }
                catch (Exception ex) { return (false, ex.Message); }
            }
            return (false, "Rendered file not found on disk.");
        }

        if (payload.StartsWith("url:", StringComparison.OrdinalIgnoreCase))
        {
            string url = payload["url:".Length..];
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); return (true, "Opened link"); }
            catch (Exception ex) { return (false, ex.Message); }
        }

        return (false, "Unknown integration action.");
    }

    // ── Dock Helpers ────────────────────────────────────────────────────────

    public QuizletPinnedSet? GetPinnedQuizletSet()
    {
        if (!IsEnabled("quizlet")) return null;
        var cfg = GetConfig("quizlet");
        return QuizletDockEngine.BuildPinnedSet(cfg.EndpointUrl, cfg.TargetPathOrId, cfg.ExtraOption);
    }

    // ── DPAPI Secret Storage ────────────────────────────────────────────────

    private static string GetSecretPath(string integrationId)
    {
        string safe = new string(integrationId.Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-').ToArray());
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Nectar",
            "secrets",
            $"{safe}.key");
    }

    private static bool HasSecretOnDisk(string integrationId)
    {
        try { return File.Exists(GetSecretPath(integrationId)); }
        catch { return false; }
    }

    public static string LoadSecret(string integrationId)
    {
        try
        {
            string path = GetSecretPath(integrationId);
            if (!File.Exists(path)) return string.Empty;
            return Win32InteropHelper.UnprotectSecret(File.ReadAllText(path)) ?? string.Empty;
        }
        catch { return string.Empty; }
    }

    public static void SaveSecret(string integrationId, string? secret)
    {
        try
        {
            string path = GetSecretPath(integrationId);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (string.IsNullOrEmpty(secret))
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            string? enc = Win32InteropHelper.ProtectSecret(secret);
            if (!string.IsNullOrEmpty(enc)) File.WriteAllText(path, enc);
        }
        catch { }
    }

    private static string ResolveSteamAppsDir(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        return Path.Combine(pf86, "Steam", "steamapps");
    }

    private static string ResolveAmeLogPath(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return Path.Combine(docs, "Adobe", "Adobe Media Encoder", "24.0", "AMEEncodingLog.txt");
    }

    public void Dispose()
    {
        System.Threading.Timer? timerToDispose;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            timerToDispose = _pollTimer;
            _pollTimer = null;
        }
        timerToDispose?.Dispose();
        _http.Dispose();
    }
}
