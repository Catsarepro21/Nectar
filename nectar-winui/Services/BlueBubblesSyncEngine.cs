namespace Nectar.WinUI.Services;

public sealed record BlueBubblesSyncMessage(
    string MessageGuid,
    string ChatGuid,
    string SenderName,
    string Text,
    long DateCreatedMs,
    bool IsFromMe,
    bool HasAttachments = false);

public sealed record BlueBubblesQueryRequest(
    int Limit,
    int Offset,
    long? AfterMs,
    long? BeforeMs);

public sealed record BlueBubblesQueryPage(
    bool Ok,
    int StatusCode,
    IReadOnlyList<BlueBubblesSyncMessage> Messages,
    int? TotalCount = null,
    string? ErrorMessage = null);

public sealed record BlueBubblesSyncCheckpoint(
    long LastCompletedSyncMs = 0,
    long SnapshotBeforeMs = 0,
    long SnapshotAfterMs = 0,
    int NextOffset = 0,
    long PendingHighWaterMs = 0,
    bool BacklogInProgress = false);

public sealed record BlueBubblesSyncCycleOutcome(
    bool Ok,
    bool PaginationComplete,
    bool BacklogRemaining,
    bool AbortedByAccountSwitch,
    int PagesFetched,
    int TotalFetchedRaw,
    IReadOnlyList<BlueBubblesSyncMessage> NewlyArrivedIncoming,
    IReadOnlyList<BlueBubblesSyncMessage> RecentWindow,
    BlueBubblesSyncCheckpoint Checkpoint,
    string StatusMessage,
    bool StateChanged = false,
    bool RecentWindowChanged = false);

/// <summary>
/// Platform-neutral, fixed-snapshot offset pagination engine for BlueBubbles
/// POST /api/v1/message/query.
///
/// BlueBubbles uses inclusive SQL comparisons (dateCreated &lt;= before and &gt;= after)
/// and sorts only by dateCreated DESC without a ROWID tie-breaker. Holding the snapshot
/// window [SnapshotAfterMs, SnapshotBeforeMs] constant while advancing NextOffset += page.Count
/// and deduplicating by MessageGuid prevents both infinite boundary loops and skipped
/// identical-timestamp messages across arbitrary backlogs (250/500/1000+ messages),
/// intermediate page failures, and app restarts.
/// </summary>
public sealed class BlueBubblesSyncEngine
{
    public const int DefaultPageSize = 25;
    public const int DefaultMaxPagesPerCycle = 10;
    public const long DefaultOverlapMarginMs = 60_000;

    private readonly int _maxSeenCapacity;
    private readonly HashSet<string> _seenGuids = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private readonly List<BlueBubblesSyncMessage> _recentCache = [];
    private BlueBubblesSyncCheckpoint _checkpoint = new();
    private bool _hasPersistedOrInitialHistory;

    public BlueBubblesSyncEngine(int maxSeenCapacity = ReliabilityHelpers.DefaultBlueBubblesMaxSeen)
    {
        _maxSeenCapacity = Math.Max(256, maxSeenCapacity);
    }

    public BlueBubblesSyncCheckpoint Checkpoint => _checkpoint;
    public bool HasHistory => _hasPersistedOrInitialHistory;
    public IReadOnlyList<string> OrderedSeenGuids => [.. _seenOrder];
    public IReadOnlyList<BlueBubblesSyncMessage> RecentMessages => [.. _recentCache];

    public void Reset()
    {
        _seenGuids.Clear();
        _seenOrder.Clear();
        _recentCache.Clear();
        _checkpoint = new BlueBubblesSyncCheckpoint();
        _hasPersistedOrInitialHistory = false;
    }

    public void RestoreState(IEnumerable<string>? seenGuids, BlueBubblesSyncCheckpoint? checkpoint)
    {
        Reset();
        if (seenGuids is not null)
        {
            foreach (string guid in seenGuids.TakeLast(_maxSeenCapacity))
            {
                if (!string.IsNullOrWhiteSpace(guid) && _seenGuids.Add(guid))
                {
                    _seenOrder.Enqueue(guid);
                }
            }
        }
        _checkpoint = checkpoint ?? new BlueBubblesSyncCheckpoint();
        _hasPersistedOrInitialHistory = _seenGuids.Count > 0 || _checkpoint.LastCompletedSyncMs > 0;
    }

    public async Task<BlueBubblesSyncCycleOutcome> RunSyncCycleAsync(
        Func<BlueBubblesQueryRequest, CancellationToken, Task<BlueBubblesQueryPage>> fetchPage,
        Func<long> getGeneration,
        long expectedGeneration,
        long nowUnixMs,
        bool raiseBannerForNew,
        int pageSize = DefaultPageSize,
        int maxPagesPerCycle = DefaultMaxPagesPerCycle,
        CancellationToken ct = default)
    {
        pageSize = Math.Clamp(pageSize, 1, 1000);
        maxPagesPerCycle = Math.Clamp(maxPagesPerCycle, 1, 100);

        bool isColdStart = !_hasPersistedOrInitialHistory;
        bool resumingBacklog = !isColdStart && _checkpoint.BacklogInProgress && _checkpoint.SnapshotBeforeMs > 0;

        long snapshotBeforeMs;
        long? snapshotAfterMs;
        int currentOffset;
        long highWaterMs;

        if (isColdStart)
        {
            snapshotBeforeMs = nowUnixMs;
            snapshotAfterMs = null;
            currentOffset = 0;
            highWaterMs = 0;
        }
        else if (resumingBacklog)
        {
            snapshotBeforeMs = _checkpoint.SnapshotBeforeMs;
            snapshotAfterMs = _checkpoint.SnapshotAfterMs > 0 ? _checkpoint.SnapshotAfterMs : null;
            currentOffset = Math.Max(0, _checkpoint.NextOffset);
            highWaterMs = _checkpoint.PendingHighWaterMs;
        }
        else
        {
            snapshotBeforeMs = nowUnixMs;
            snapshotAfterMs = _checkpoint.LastCompletedSyncMs > DefaultOverlapMarginMs
                ? _checkpoint.LastCompletedSyncMs - DefaultOverlapMarginMs
                : (_checkpoint.LastCompletedSyncMs > 0 ? 1L : null);
            currentOffset = 0;
            highWaterMs = _checkpoint.LastCompletedSyncMs;
        }

        int effectiveMaxPages = isColdStart ? 1 : maxPagesPerCycle;
        var fetchedThisCycle = new List<BlueBubblesSyncMessage>();
        var cycleGuids = new HashSet<string>(StringComparer.Ordinal);
        int pagesFetched = 0;
        bool paginationComplete = true;
        bool backlogRemaining = false;

        for (int p = 0; p < effectiveMaxPages; p++)
        {
            if (ct.IsCancellationRequested || getGeneration() != expectedGeneration)
            {
                return new BlueBubblesSyncCycleOutcome(
                    Ok: false,
                    PaginationComplete: false,
                    BacklogRemaining: _checkpoint.BacklogInProgress,
                    AbortedByAccountSwitch: true,
                    PagesFetched: pagesFetched,
                    TotalFetchedRaw: fetchedThisCycle.Count,
                    NewlyArrivedIncoming: [],
                    RecentWindow: [.. _recentCache],
                    Checkpoint: _checkpoint,
                    StatusMessage: "Sync aborted (account changed)");
            }

            var req = new BlueBubblesQueryRequest(
                Limit: pageSize,
                Offset: currentOffset,
                AfterMs: snapshotAfterMs,
                BeforeMs: isColdStart ? null : snapshotBeforeMs);

            BlueBubblesQueryPage page = await fetchPage(req, ct);

            if (ct.IsCancellationRequested || getGeneration() != expectedGeneration)
            {
                return new BlueBubblesSyncCycleOutcome(
                    Ok: false,
                    PaginationComplete: false,
                    BacklogRemaining: _checkpoint.BacklogInProgress,
                    AbortedByAccountSwitch: true,
                    PagesFetched: pagesFetched,
                    TotalFetchedRaw: fetchedThisCycle.Count,
                    NewlyArrivedIncoming: [],
                    RecentWindow: [.. _recentCache],
                    Checkpoint: _checkpoint,
                    StatusMessage: "Sync aborted (account changed)");
            }

            if (!page.Ok)
            {
                if (pagesFetched == 0 && !resumingBacklog)
                {
                    return new BlueBubblesSyncCycleOutcome(
                        Ok: false,
                        PaginationComplete: false,
                        BacklogRemaining: _checkpoint.BacklogInProgress,
                        AbortedByAccountSwitch: false,
                        PagesFetched: 0,
                        TotalFetchedRaw: 0,
                        NewlyArrivedIncoming: [],
                        RecentWindow: [.. _recentCache],
                        Checkpoint: _checkpoint,
                        StatusMessage: page.ErrorMessage ?? $"BlueBubbles HTTP {page.StatusCode}");
                }

                // Intermediate page failure: preserve exact resume offset & snapshot window!
                paginationComplete = false;
                backlogRemaining = true;
                break;
            }

            pagesFetched++;
            int rawCount = page.Messages.Count;
            bool allKnownAndOlderThanCompleted = rawCount > 0 && !isColdStart && _checkpoint.LastCompletedSyncMs > 0;

            foreach (var msg in page.Messages)
            {
                if (string.IsNullOrWhiteSpace(msg.MessageGuid)) continue;
                if (msg.DateCreatedMs > highWaterMs) highWaterMs = msg.DateCreatedMs;
                if (cycleGuids.Add(msg.MessageGuid))
                {
                    fetchedThisCycle.Add(msg);
                }

                if (allKnownAndOlderThanCompleted)
                {
                    bool known = _seenGuids.Contains(msg.MessageGuid);
                    bool strictlyOlder = msg.DateCreatedMs < _checkpoint.LastCompletedSyncMs;
                    if (!known || !strictlyOlder)
                    {
                        allKnownAndOlderThanCompleted = false;
                    }
                }
            }

            currentOffset += rawCount;

            if (isColdStart)
            {
                paginationComplete = true;
                backlogRemaining = false;
                break;
            }

            bool reachedTotal = page.TotalCount.HasValue && currentOffset >= page.TotalCount.Value;
            if (rawCount < pageSize || reachedTotal || allKnownAndOlderThanCompleted)
            {
                paginationComplete = true;
                backlogRemaining = false;
                break;
            }

            if (p == effectiveMaxPages - 1)
            {
                // Hit per-cycle page cap (e.g. 250 messages): persist exact next offset to resume cleanly
                paginationComplete = false;
                backlogRemaining = true;
            }
        }

        var prevCheckpoint = _checkpoint;
        bool anyNewSeenGuid = false;
        foreach (var msg in fetchedThisCycle)
        {
            if (!_seenGuids.Contains(msg.MessageGuid))
            {
                anyNewSeenGuid = true;
                break;
            }
        }

        bool shouldEmit = !isColdStart && raiseBannerForNew;
        var newlyArrived = ReliabilityHelpers.ExtractNewIncomingMessages(
            fetchedThisCycle,
            m => m.MessageGuid,
            m => !m.IsFromMe && (!string.IsNullOrWhiteSpace(m.Text) || m.HasAttachments),
            _seenGuids,
            _seenOrder,
            emitNew: shouldEmit,
            maxSeen: _maxSeenCapacity);

        // Also record outgoing/empty GUIDs in seen set so we never re-scan them
        foreach (var msg in fetchedThisCycle)
        {
            if (_seenGuids.Add(msg.MessageGuid))
            {
                anyNewSeenGuid = true;
                _seenOrder.Enqueue(msg.MessageGuid);
                while (_seenOrder.Count > _maxSeenCapacity)
                {
                    string oldest = _seenOrder.Dequeue();
                    _seenGuids.Remove(oldest);
                }
            }
        }

        // Merge recent messages so fetching older historical pages never evicts newer messages
        bool recentWindowChanged = MergeRecentMessages(fetchedThisCycle);
        _hasPersistedOrInitialHistory = _seenGuids.Count > 0 || highWaterMs > 0;

        if (paginationComplete && !backlogRemaining)
        {
            long newCompleted = Math.Max(_checkpoint.LastCompletedSyncMs, highWaterMs);
            _checkpoint = new BlueBubblesSyncCheckpoint(
                LastCompletedSyncMs: newCompleted,
                SnapshotBeforeMs: 0,
                SnapshotAfterMs: 0,
                NextOffset: 0,
                PendingHighWaterMs: 0,
                BacklogInProgress: false);
        }
        else
        {
            _checkpoint = new BlueBubblesSyncCheckpoint(
                LastCompletedSyncMs: _checkpoint.LastCompletedSyncMs,
                SnapshotBeforeMs: snapshotBeforeMs,
                SnapshotAfterMs: snapshotAfterMs ?? 0,
                NextOffset: currentOffset,
                PendingHighWaterMs: Math.Max(_checkpoint.PendingHighWaterMs, highWaterMs),
                BacklogInProgress: true);
        }

        bool checkpointChanged = _checkpoint != prevCheckpoint;
        bool stateChanged = anyNewSeenGuid || checkpointChanged;

        string status = backlogRemaining
            ? $"Connected ({fetchedThisCycle.Count} synced — resuming backlog at offset {currentOffset})"
            : $"Connected ({fetchedThisCycle.Count} synced)";

        return new BlueBubblesSyncCycleOutcome(
            Ok: true,
            PaginationComplete: paginationComplete,
            BacklogRemaining: backlogRemaining,
            AbortedByAccountSwitch: false,
            PagesFetched: pagesFetched,
            TotalFetchedRaw: fetchedThisCycle.Count,
            NewlyArrivedIncoming: newlyArrived,
            RecentWindow: [.. _recentCache],
            Checkpoint: _checkpoint,
            StatusMessage: status,
            StateChanged: stateChanged,
            RecentWindowChanged: recentWindowChanged);
    }

    private bool MergeRecentMessages(IEnumerable<BlueBubblesSyncMessage> incoming)
    {
        var byGuid = new Dictionary<string, BlueBubblesSyncMessage>(StringComparer.Ordinal);
        foreach (var existing in _recentCache)
        {
            byGuid[existing.MessageGuid] = existing;
        }
        foreach (var msg in incoming)
        {
            byGuid[msg.MessageGuid] = msg;
        }
        var merged = byGuid.Values
            .OrderByDescending(m => m.DateCreatedMs)
            .Take(25)
            .ToList();

        bool changed = merged.Count != _recentCache.Count;
        if (!changed)
        {
            for (int i = 0; i < merged.Count; i++)
            {
                if (merged[i] != _recentCache[i])
                {
                    changed = true;
                    break;
                }
            }
        }

        if (changed)
        {
            _recentCache.Clear();
            _recentCache.AddRange(merged);
        }
        return changed;
    }
}
