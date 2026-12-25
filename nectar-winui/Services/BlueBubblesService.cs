using System.Net.Http;
using System.Text;
using System.Text.Json;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed record BlueBubblesMessage(
    string MessageGuid,
    string ChatGuid,
    string SenderName,
    string Text,
    DateTimeOffset DateCreated,
    bool IsFromMe,
    bool HasAttachments = false);

public sealed class BlueBubblesService : IDisposable
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }) { Timeout = TimeSpan.FromSeconds(10) };

    private static readonly HttpClient ReplyHttp = new() { Timeout = TimeSpan.FromSeconds(65) };
    private readonly object _sync = new();
    private string _serverUrl = string.Empty;
    private string _password = string.Empty;
    private int _pollSeconds; // 0 = dormant / on-demand only
    private Timer? _pollTimer;
    private int _fetchInFlight;
    private readonly BlueBubblesSyncEngine _syncEngine = new();
    private bool _gamingModeSubscribed;
    private long _configGeneration;
    private readonly ReliabilityHelpers.PerConversationUnreadTracker _unreadTracker = new();
    private string _status = "Dormant (configure server URL & password in Settings)";
    private List<BlueBubblesMessage> _recentMessages = [];

    public event EventHandler<BlueBubblesMessage>? NewMessageArrived;
    public event EventHandler? MessagesChanged;

    public string ServerUrl
    {
        get { lock (_sync) return _serverUrl; }
    }

    public string Password
    {
        get { lock (_sync) return _password; }
    }

    public int PollSeconds
    {
        get { lock (_sync) return _pollSeconds; }
    }

    public bool IsConfigured
    {
        get
        {
            lock (_sync)
            {
                return !string.IsNullOrWhiteSpace(_serverUrl) && !string.IsNullOrWhiteSpace(_password);
            }
        }
    }

    public string StatusMessage
    {
        get { lock (_sync) return _status; }
    }

    public IReadOnlyList<BlueBubblesMessage> RecentMessages
    {
        get { lock (_sync) return [.. _recentMessages]; }
    }

    public int UnreadCount
    {
        get { lock (_sync) return _unreadTracker.TotalUnread; }
    }

    public int GetUnreadCountForChat(string chatGuid)
    {
        lock (_sync) return _unreadTracker.GetForChat(chatGuid);
    }

    public IReadOnlyDictionary<string, int> UnreadByChat
    {
        get { lock (_sync) return _unreadTracker.Snapshot(); }
    }

    public void ClearUnreadForChat(string chatGuid)
    {
        bool changed;
        lock (_sync) changed = _unreadTracker.ClearChat(chatGuid);
        if (changed)
        {
            MessagesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void ClearUnreadCount()
    {
        bool changed;
        lock (_sync) changed = _unreadTracker.ClearAll();
        if (changed)
        {
            MessagesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void TriggerCatchUpSync()
    {
        if (IsConfigured && !App.GamingMode.IsActive)
        {
            _ = FetchRecentMessagesAsync(raiseBannerForNew: true);
        }
    }

    private static string ProtectedPasswordFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nectar", "bluebubbles.cred");

    private static string SeenGuidsFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nectar", "bluebubbles-seen.json");

    private sealed record SeenGuidsState(
        string ServerUrl,
        List<string> Guids,
        long LastSyncTimestampMs = 0,
        BlueBubblesSyncCheckpoint? Checkpoint = null);

    private void LoadPersistedSeenGuidsLocked(string serverUrl)
    {
        _syncEngine.Reset();
        if (string.IsNullOrWhiteSpace(serverUrl)) return;
        try
        {
            string path = SeenGuidsFilePath;
            if (!File.Exists(path)) return;
            var state = JsonSerializer.Deserialize<SeenGuidsState>(File.ReadAllText(path));
            if (state is null || !ReliabilityHelpers.NormalizeServerUrl(state.ServerUrl)
                .Equals(ReliabilityHelpers.NormalizeServerUrl(serverUrl), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            var checkpoint = state.Checkpoint ?? new BlueBubblesSyncCheckpoint(LastCompletedSyncMs: state.LastSyncTimestampMs);
            _syncEngine.RestoreState(state.Guids, checkpoint);
        }
        catch { }
    }

    private static void PersistSeenGuids(string serverUrl, List<string> orderedGuids, BlueBubblesSyncCheckpoint checkpoint)
    {
        try
        {
            string path = SeenGuidsFilePath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new SeenGuidsState(serverUrl, orderedGuids, checkpoint.LastCompletedSyncMs, checkpoint)));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    private void OnGamingModeChanged(object? sender, bool isActive)
    {
        if (!isActive && IsConfigured)
        {
            _ = FetchRecentMessagesAsync(raiseBannerForNew: true);
        }
    }

    public static string LoadProtectedPassword(string? expectedServerUrl = null, bool allowLegacyUnbound = false)
    {
        try
        {
            string path = ProtectedPasswordFilePath;
            if (!File.Exists(path)) return string.Empty;
            string raw = File.ReadAllText(path);
            if (!ReliabilityHelpers.TryExtractServerBoundSecret(raw, expectedServerUrl, allowLegacyUnbound, out string b64))
            {
                return string.Empty;
            }
            string decrypted = Win32InteropHelper.UnprotectSecret(b64) ?? string.Empty;
            // Upgrade legacy unbound credential file to server-bound format on first successful startup load
            if (!string.IsNullOrWhiteSpace(decrypted) && !raw.TrimStart().StartsWith('{') && !string.IsNullOrWhiteSpace(expectedServerUrl))
            {
                PersistProtectedPassword(expectedServerUrl, decrypted);
            }
            return decrypted;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void PersistProtectedPassword(string serverUrl, string password)
    {
        try
        {
            string path = ProtectedPasswordFilePath;
            if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(password))
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            string? protectedB64 = Win32InteropHelper.ProtectSecret(password);
            if (string.IsNullOrEmpty(protectedB64)) return;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, ReliabilityHelpers.SerializeServerBoundSecret(serverUrl, protectedB64));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    public void Configure(string serverUrl, string password, int pollSeconds, bool persistPassword = true)
    {
        string cleanUrl = (serverUrl ?? string.Empty).Trim().TrimEnd('/');
        string cleanPwd = (password ?? string.Empty).Trim();
        int clampedPoll = pollSeconds <= 0 ? 0 : Math.Clamp(pollSeconds, 15, 300);

        if (persistPassword)
        {
            PersistProtectedPassword(cleanUrl, cleanPwd);
        }

        bool shouldFetch = false;
        bool subscribeGamingMode = false;
        Interlocked.Increment(ref _configGeneration);
        lock (_sync)
        {
            _unreadTracker.ClearAll();
            _serverUrl = cleanUrl;
            _password = cleanPwd;
            _pollSeconds = clampedPoll;
            _pollTimer?.Dispose();
            _pollTimer = null;
            if (string.IsNullOrWhiteSpace(_serverUrl) || string.IsNullOrWhiteSpace(_password))
            {
                _recentMessages = [];
                _syncEngine.Reset();
                _status = string.IsNullOrWhiteSpace(_serverUrl)
                    ? "Dormant (configure server URL & password in Settings)"
                    : "Credentials required (re-enter BlueBubbles password in Settings)";
            }
            else
            {
                LoadPersistedSeenGuidsLocked(_serverUrl);
                _status = clampedPoll > 0 ? $"Configured (poll {clampedPoll}s)" : "Configured (on-demand only)";
                if (clampedPoll > 0)
                {
                    _pollTimer = new Timer(_ =>
                    {
                        if (!App.GamingMode.IsActive)
                        {
                            _ = FetchRecentMessagesAsync(raiseBannerForNew: true);
                        }
                    }, null, TimeSpan.FromSeconds(clampedPoll), TimeSpan.FromSeconds(clampedPoll));
                }
                if (!_gamingModeSubscribed)
                {
                    _gamingModeSubscribed = true;
                    subscribeGamingMode = true;
                }
                shouldFetch = true;
            }
        }
        if (subscribeGamingMode)
        {
            App.GamingMode.GamingModeChanged += OnGamingModeChanged;
        }

        MessagesChanged?.Invoke(this, EventArgs.Empty);
        if (shouldFetch)
        {
            bool notifyFromPersisted;
            lock (_sync) notifyFromPersisted = _syncEngine.HasHistory;
            _ = FetchRecentMessagesAsync(raiseBannerForNew: notifyFromPersisted);
        }
    }

    public async Task<bool> FetchRecentMessagesAsync(bool raiseBannerForNew = false)
    {
        long gen;
        string url;
        string pwd;
        lock (_sync)
        {
            gen = Volatile.Read(ref _configGeneration);
            url = _serverUrl;
            pwd = _password;
        }
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(pwd)) return false;
        if (Interlocked.Exchange(ref _fetchInFlight, 1) != 0) return false;

        try
        {
            string endpoint = $"{url}/api/v1/message/query?password={Uri.EscapeDataString(pwd)}";

            async Task<BlueBubblesQueryPage> FetchPageAsync(BlueBubblesQueryRequest req, CancellationToken ct)
            {
                object payload = (req.AfterMs, req.BeforeMs) switch
                {
                    (> 0, > 0) => new { limit = req.Limit, offset = req.Offset, sort = "DESC", after = req.AfterMs.Value, before = req.BeforeMs.Value, with = new[] { "chat", "attachment", "attributedBody" } },
                    (> 0, _) => new { limit = req.Limit, offset = req.Offset, sort = "DESC", after = req.AfterMs.Value, with = new[] { "chat", "attachment", "attributedBody" } },
                    (_, > 0) => new { limit = req.Limit, offset = req.Offset, sort = "DESC", before = req.BeforeMs.Value, with = new[] { "chat", "attachment", "attributedBody" } },
                    _ => new { limit = req.Limit, offset = req.Offset, sort = "DESC", with = new[] { "chat", "attachment", "attributedBody" } }
                };

                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var resp = await Http.PostAsync(endpoint, content, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    return new BlueBubblesQueryPage(false, (int)resp.StatusCode, [], null, $"BlueBubbles HTTP {(int)resp.StatusCode}");
                }

                string json = await resp.Content.ReadAsStringAsync(ct);
                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(json);
                }
                catch (JsonException)
                {
                    return new BlueBubblesQueryPage(false, 200, [], null, "BlueBubbles response malformed (invalid JSON)");
                }
                using var ownedDoc = doc;
                if (!ownedDoc.RootElement.TryGetProperty("data", out var dataElem) || dataElem.ValueKind != JsonValueKind.Array)
                {
                    return new BlueBubblesQueryPage(false, 200, [], null, "BlueBubbles response malformed (data array missing or null)");
                }

                int? totalCount = null;
                if (ownedDoc.RootElement.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object
                    && meta.TryGetProperty("total", out var tot) && tot.ValueKind == JsonValueKind.Number)
                {
                    totalCount = tot.GetInt32();
                }

                var pageMessages = new List<BlueBubblesSyncMessage>();
                foreach (var item in dataElem.EnumerateArray())
                {
                    string msgGuid = item.TryGetProperty("guid", out var mg) ? mg.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrWhiteSpace(msgGuid)) continue;

                    string rawText = item.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String ? tx.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrEmpty(rawText) && item.TryGetProperty("attributedBody", out var parts)
                        && parts.ValueKind == JsonValueKind.Array)
                    {
                        rawText = string.Concat(parts.EnumerateArray()
                            .Where(part => part.ValueKind == JsonValueKind.Object)
                            .Select(part => part.TryGetProperty("string", out var value) && value.ValueKind == JsonValueKind.String
                                ? value.GetString() : string.Empty));
                    }
                    var (displayText, hasAttachments) = ReliabilityHelpers.ResolveBlueBubblesMessageContent(rawText, item);
                    bool isFromMe = item.TryGetProperty("isFromMe", out var fm) && fm.ValueKind == JsonValueKind.True;
                    long ms = item.TryGetProperty("dateCreated", out var dc) && dc.ValueKind == JsonValueKind.Number ? dc.GetInt64() : 0;

                    string chatGuid = string.Empty;
                    string senderName = "iMessage";
                    if (item.TryGetProperty("chats", out var chats) && chats.ValueKind == JsonValueKind.Array && chats.GetArrayLength() > 0)
                    {
                        var c0 = chats[0];
                        if (c0.TryGetProperty("guid", out var cg)) chatGuid = cg.GetString() ?? string.Empty;
                        if (c0.TryGetProperty("displayName", out var dn) && dn.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(dn.GetString()))
                        {
                            senderName = dn.GetString()!;
                        }
                        else if (c0.TryGetProperty("chatIdentifier", out var ci) && ci.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ci.GetString()))
                        {
                            senderName = ci.GetString()!;
                        }
                    }
                    if (senderName == "iMessage" && item.TryGetProperty("handle", out var handle) && handle.ValueKind == JsonValueKind.Object)
                    {
                        if (handle.TryGetProperty("address", out var addr) && addr.ValueKind == JsonValueKind.String)
                        {
                            senderName = addr.GetString() ?? "iMessage";
                        }
                    }

                    pageMessages.Add(new BlueBubblesSyncMessage(msgGuid, chatGuid, senderName, displayText, ms, isFromMe, hasAttachments));
                }

                return new BlueBubblesQueryPage(true, 200, pageMessages, totalCount, RawRowCount: dataElem.GetArrayLength());
            }

            var outcome = await _syncEngine.RunSyncCycleAsync(
                FetchPageAsync,
                () => Volatile.Read(ref _configGeneration),
                gen,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                raiseBannerForNew);

            if (outcome.AbortedByAccountSwitch || gen != Volatile.Read(ref _configGeneration))
            {
                return false;
            }

            if (!outcome.Ok)
            {
                SetStatus(outcome.StatusMessage);
                return false;
            }

            List<BlueBubblesMessage> newlyArrived;
            List<string>? seenToPersist = null;
            BlueBubblesSyncCheckpoint checkpointToPersist;
            bool shouldNotifyUi;

            lock (_sync)
            {
                if (gen != Volatile.Read(ref _configGeneration)) return false;
                bool statusTransitioned = !string.Equals(_status, outcome.StatusMessage, StringComparison.Ordinal);
                _status = outcome.StatusMessage;
                if (outcome.RecentWindowChanged || _recentMessages.Count == 0 && outcome.RecentWindow.Count > 0)
                {
                    _recentMessages = outcome.RecentWindow.Select(ToUiMessage).ToList();
                }
                newlyArrived = outcome.NewlyArrivedIncoming.Select(ToUiMessage).ToList();
                foreach (var arrived in newlyArrived)
                {
                    _unreadTracker.Increment(arrived.ChatGuid);
                }
                if (outcome.StateChanged)
                {
                    seenToPersist = [.. _syncEngine.OrderedSeenGuids];
                }
                checkpointToPersist = outcome.Checkpoint;
                shouldNotifyUi = outcome.RecentWindowChanged || newlyArrived.Count > 0 || statusTransitioned;
            }

            if (seenToPersist is not null)
            {
                PersistSeenGuids(url, seenToPersist, checkpointToPersist);
            }
            if (shouldNotifyUi)
            {
                MessagesChanged?.Invoke(this, EventArgs.Empty);
            }
            foreach (var msg in newlyArrived)
            {
                NewMessageArrived?.Invoke(this, msg);
            }
            return true;
        }
        catch (Exception ex)
        {
            if (gen == Volatile.Read(ref _configGeneration))
            {
                SetStatus($"BlueBubbles error: {RedactSecrets(ex.Message)}");
            }
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _fetchInFlight, 0);
        }
    }

    private static BlueBubblesMessage ToUiMessage(BlueBubblesSyncMessage m)
    {
        var dt = m.DateCreatedMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(m.DateCreatedMs).ToLocalTime()
            : DateTimeOffset.Now;
        return new BlueBubblesMessage(m.MessageGuid, m.ChatGuid, m.SenderName, m.Text, dt, m.IsFromMe, m.HasAttachments);
    }

    public async Task<(bool Ok, string Message)> SendQuickReplyAsync(string chatGuid, string replyText)
    {
        if (string.IsNullOrWhiteSpace(chatGuid) || string.IsNullOrWhiteSpace(replyText))
        {
            return (false, "Missing chat or reply text.");
        }

        string url;
        string pwd;
        long generation;
        lock (_sync)
        {
            generation = Volatile.Read(ref _configGeneration);
            url = _serverUrl;
            pwd = _password;
        }
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(pwd))
        {
            return (false, "BlueBubbles not configured.");
        }

        try
        {
            string endpoint = $"{url}/api/v1/message/text?password={Uri.EscapeDataString(pwd)}";
            bool usePrivateApi = false;
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                string metadata = await Http.GetStringAsync($"{url}/api/v1/server/info?password={Uri.EscapeDataString(pwd)}", deadline.Token);
                usePrivateApi = ReliabilityHelpers.HasBlueBubblesHelper(metadata);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                // Older servers may not supply metadata. Use the standard transport.
            }
            if (generation != Volatile.Read(ref _configGeneration))
                return (false, "Account changed. Reopen the chat before sending.");
            // Send exactly once. A timeout or an error response is not proof of non-delivery.
            using var content = new StringContent(
                AppIntegrationService.BuildBlueBubblesReplyPayload(chatGuid, replyText, usePrivateApi),
                Encoding.UTF8,
                "application/json");
            using var response = await ReplyHttp.PostAsync(endpoint, content);
            if (!response.IsSuccessStatusCode) return (false, $"Reply failed (HTTP {(int)response.StatusCode})");
            SetStatus("Reply sent.");
            return (true, "Sent");
        }
        catch (OperationCanceledException)
        {
            return (false, "Delivery unknown. Check the conversation before retrying.");
        }
        catch (Exception ex)
        {
            return (false, RedactSecrets(ex.Message));
        }
    }

    private static string RedactSecrets(string message) =>
        System.Text.RegularExpressions.Regex.Replace(
            message ?? string.Empty,
            @"password=[^&\s]*",
            "password=***",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private void SetStatus(string status)
    {
        lock (_sync) _status = status;
        MessagesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        bool unsub = false;
        lock (_sync)
        {
            _pollTimer?.Dispose();
            _pollTimer = null;
            if (_gamingModeSubscribed)
            {
                _gamingModeSubscribed = false;
                unsub = true;
            }
        }
        if (unsub)
        {
            App.GamingMode.GamingModeChanged -= OnGamingModeChanged;
        }
    }
}
