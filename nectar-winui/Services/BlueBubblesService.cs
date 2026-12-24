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

    private readonly object _sync = new();
    private string _serverUrl = string.Empty;
    private string _password = string.Empty;
    private int _pollSeconds; // 0 = dormant / on-demand only
    private Timer? _pollTimer;
    private int _fetchInFlight;
    private readonly Queue<string> _seenOrder = new();
    private readonly HashSet<string> _seenGuids = new(StringComparer.Ordinal);
    private bool _initialFetchDone;
    private bool _hasPersistedHistory;
    private long _lastSyncTimestampMs;
    private readonly ReliabilityHelpers.ResumableBacklogState _backlogState = new();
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

    private sealed record SeenGuidsState(string ServerUrl, List<string> Guids, long LastSyncTimestampMs = 0);

    private void LoadPersistedSeenGuidsLocked(string serverUrl)
    {
        _seenGuids.Clear();
        _seenOrder.Clear();
        _hasPersistedHistory = false;
        _lastSyncTimestampMs = 0;
        _backlogState.Reset();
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
            _lastSyncTimestampMs = state.LastSyncTimestampMs;
            if (state.Guids is null) return;
            foreach (var guid in state.Guids.TakeLast(ReliabilityHelpers.DefaultBlueBubblesMaxSeen))
            {
                if (!string.IsNullOrWhiteSpace(guid) && _seenGuids.Add(guid))
                {
                    _seenOrder.Enqueue(guid);
                }
            }
            _hasPersistedHistory = _seenGuids.Count > 0;
        }
        catch { }
    }

    private static void PersistSeenGuids(string serverUrl, List<string> orderedGuids, long lastSyncMs)
    {
        try
        {
            string path = SeenGuidsFilePath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new SeenGuidsState(serverUrl, orderedGuids, lastSyncMs)));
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
            _initialFetchDone = false;

            if (string.IsNullOrWhiteSpace(_serverUrl) || string.IsNullOrWhiteSpace(_password))
            {
                _recentMessages = [];
                _seenGuids.Clear();
                _seenOrder.Clear();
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
            lock (_sync) notifyFromPersisted = _hasPersistedHistory;
            _ = FetchRecentMessagesAsync(raiseBannerForNew: notifyFromPersisted);
        }
    }

    public async Task<bool> FetchRecentMessagesAsync(bool raiseBannerForNew = false)
    {
        long gen = Volatile.Read(ref _configGeneration);
        string url;
        string pwd;
        HashSet<string> knownGuidsSnapshot;
        bool canPaginate;
        long afterCursorMs;
        lock (_sync)
        {
            url = _serverUrl;
            pwd = _password;
            knownGuidsSnapshot = new HashSet<string>(_seenGuids, StringComparer.Ordinal);
            canPaginate = _initialFetchDone || _hasPersistedHistory;
            afterCursorMs = _lastSyncTimestampMs > 60_000 ? _lastSyncTimestampMs - 60_000 : 0;
        }
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(pwd)) return false;
        if (Interlocked.Exchange(ref _fetchInFlight, 1) != 0) return false;

        try
        {
            string endpoint = $"{url}/api/v1/message/query?password={Uri.EscapeDataString(pwd)}";
            const int pageSize = 25;
            const int maxPages = 10; // Up to 250 messages per catch-up sync; resumable across cycles if >250
            long resumeBeforeMs;
            lock (_sync) resumeBeforeMs = _backlogState.PendingBeforeTimestampMs;
            var parsed = new List<BlueBubblesMessage>();
            bool paginationComplete = true;
            bool hitKnownGuidAny = false;
            int pagesFetched = 0;
            int lastPageCount = 0;

            for (int page = 0; page < maxPages; page++)
            {
                if (gen != Volatile.Read(ref _configGeneration)) return false;

                object payload;
                if (canPaginate && resumeBeforeMs > 0 && afterCursorMs > 0)
                {
                    payload = new { limit = pageSize, offset = page * pageSize, sort = "DESC", after = afterCursorMs, before = resumeBeforeMs, with = new[] { "chat", "attachment" } };
                }
                else if (canPaginate && afterCursorMs > 0)
                {
                    payload = new { limit = pageSize, offset = page * pageSize, sort = "DESC", after = afterCursorMs, with = new[] { "chat", "attachment" } };
                }
                else
                {
                    payload = new { limit = pageSize, offset = page * pageSize, sort = "DESC", with = new[] { "chat", "attachment" } };
                }
                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var resp = await Http.PostAsync(endpoint, content);
                if (gen != Volatile.Read(ref _configGeneration)) return false;

                if (!resp.IsSuccessStatusCode)
                {
                    if (page == 0)
                    {
                        SetStatus($"BlueBubbles HTTP {(int)resp.StatusCode}");
                        return false;
                    }
                    paginationComplete = false;
                    break;
                }

                string json = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out var dataElem) || dataElem.ValueKind != JsonValueKind.Array)
                {
                    if (page == 0)
                    {
                        SetStatus("Connected (no messages returned)");
                        return true;
                    }
                    paginationComplete = false;
                    break;
                }

                pagesFetched++;
                int pageCount = 0;
                bool hitKnownGuid = false;
                foreach (var item in dataElem.EnumerateArray())
                {
                    pageCount++;
                    string msgGuid = item.TryGetProperty("guid", out var mg) ? mg.GetString() ?? string.Empty : string.Empty;
                    string rawText = item.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String ? tx.GetString() ?? string.Empty : string.Empty;
                    var (displayText, hasAttachments) = ReliabilityHelpers.ResolveBlueBubblesMessageContent(rawText, item);
                    bool isFromMe = item.TryGetProperty("isFromMe", out var fm) && fm.ValueKind == JsonValueKind.True;
                    long ms = item.TryGetProperty("dateCreated", out var dc) && dc.ValueKind == JsonValueKind.Number ? dc.GetInt64() : 0;
                    var dt = ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime() : DateTimeOffset.Now;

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

                    if (!string.IsNullOrWhiteSpace(msgGuid))
                    {
                        if (!isFromMe && knownGuidsSnapshot.Contains(msgGuid))
                        {
                            hitKnownGuid = true;
                            hitKnownGuidAny = true;
                        }
                        parsed.Add(new BlueBubblesMessage(msgGuid, chatGuid, senderName, displayText, dt, isFromMe, hasAttachments));
                    }
                }

                lastPageCount = pageCount;
                // Stop paginating if cold-start seed, partial page, or we caught up to already-seen messages
                if (!canPaginate || pageCount < pageSize || hitKnownGuid)
                {
                    break;
                }
            }

            if (gen != Volatile.Read(ref _configGeneration)) return false;

            List<BlueBubblesMessage> newlyArrived;
            List<string>? seenSnapshotToPersist = null;
            long persistTimestampMs = 0;
            lock (_sync)
            {
                if (gen != Volatile.Read(ref _configGeneration)) return false;
                _recentMessages = parsed.Take(25).ToList();
                _status = paginationComplete
                    ? $"Connected ({parsed.Count} synced)"
                    : $"Connected ({parsed.Count} synced — partial backlog)";
                int beforeSeenCount = _seenGuids.Count;
                string? beforeTail = _seenOrder.Count > 0 ? _seenOrder.Last() : null;
                bool isColdStart = !_initialFetchDone && !_hasPersistedHistory;
                bool shouldEmit = !isColdStart && raiseBannerForNew;
                newlyArrived = ReliabilityHelpers.ExtractNewIncomingMessages(
                    parsed,
                    m => m.MessageGuid,
                    m => !m.IsFromMe && (!string.IsNullOrWhiteSpace(m.Text) || m.HasAttachments),
                    _seenGuids,
                    _seenOrder,
                    emitNew: shouldEmit);
                _initialFetchDone = true;
                _hasPersistedHistory = _seenGuids.Count > 0;
                bool canAdvanceCursor = ReliabilityHelpers.ShouldAdvanceSyncCursor(
                    paginationComplete,
                    hitKnownGuidAny,
                    isColdStart,
                    pagesFetched,
                    maxPages,
                    lastPageCount,
                    pageSize);
                if (canAdvanceCursor && parsed.Count > 0)
                {
                    long newestMs = parsed.Max(m => m.DateCreated.ToUnixTimeMilliseconds());
                    long resolvedCursor = _backlogState.CompleteAndTakeHighWater(newestMs);
                    if (resolvedCursor > _lastSyncTimestampMs) _lastSyncTimestampMs = resolvedCursor;
                }
                else if (!canAdvanceCursor && parsed.Count > 0)
                {
                    long oldestMs = parsed.Min(m => m.DateCreated.ToUnixTimeMilliseconds());
                    long newestMs = parsed.Max(m => m.DateCreated.ToUnixTimeMilliseconds());
                    _backlogState.MarkTruncated(oldestMs, newestMs);
                }
                foreach (var arrived in newlyArrived)
                {
                    _unreadTracker.Increment(arrived.ChatGuid);
                }
                string? afterTail = _seenOrder.Count > 0 ? _seenOrder.Last() : null;
                if (_seenGuids.Count != beforeSeenCount || !string.Equals(beforeTail, afterTail, StringComparison.Ordinal))
                {
                    seenSnapshotToPersist = [.. _seenOrder];
                    persistTimestampMs = _lastSyncTimestampMs;
                }
            }

            if (seenSnapshotToPersist is not null)
            {
                PersistSeenGuids(url, seenSnapshotToPersist, persistTimestampMs);
            }

            MessagesChanged?.Invoke(this, EventArgs.Empty);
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

    public async Task<(bool Ok, string Message)> SendQuickReplyAsync(string chatGuid, string replyText)
    {
        if (string.IsNullOrWhiteSpace(chatGuid) || string.IsNullOrWhiteSpace(replyText))
        {
            return (false, "Missing chat or reply text.");
        }

        string url;
        string pwd;
        lock (_sync)
        {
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
            using var privContent = new StringContent(
                AppIntegrationService.BuildBlueBubblesReplyPayload(chatGuid, replyText, usePrivateApi: true),
                Encoding.UTF8,
                "application/json");
            using var privResp = await Http.PostAsync(endpoint, privContent);
            if (privResp.IsSuccessStatusCode)
            {
                SetStatus("Reply sent.");
                return (true, "Sent");
            }

            // Fallback to apple-script if Private API isn't enabled for this chat
            using var fbContent = new StringContent(
                AppIntegrationService.BuildBlueBubblesReplyPayload(chatGuid, replyText, usePrivateApi: false),
                Encoding.UTF8,
                "application/json");
            using var fbResp = await Http.PostAsync(endpoint, fbContent);
            if (fbResp.IsSuccessStatusCode)
            {
                SetStatus("Reply sent.");
                return (true, "Sent");
            }
            return (false, $"HTTP {(int)fbResp.StatusCode}");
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
