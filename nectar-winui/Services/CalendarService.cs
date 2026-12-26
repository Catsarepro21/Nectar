using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed class CalendarService : IDisposable
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    private readonly object _sync = new();
    private List<string> _feedUrls = [];
    private List<CalendarEventItem> _events = [];
    private Timer? _refreshTimer;
    private string _status = "Add an .ics calendar feed URL in Settings";

    public event EventHandler? CalendarChanged;

    public IReadOnlyList<string> FeedUrls
    {
        get { lock (_sync) return [.. _feedUrls]; }
    }

    public IReadOnlyList<CalendarEventItem> UpcomingEvents
    {
        get { lock (_sync) return [.. _events]; }
    }

    public string StatusMessage
    {
        get { lock (_sync) return _status; }
    }

    public bool HasFeeds
    {
        get { lock (_sync) return _feedUrls.Count > 0; }
    }

    public void SetFeedUrls(IEnumerable<string> urls)
    {
        var clean = urls
            .Select(u => u.Trim())
            .Select(u =>
            {
                if (u.StartsWith("webcals://", StringComparison.OrdinalIgnoreCase))
                    return "https://" + u["webcals://".Length..];
                if (u.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase))
                    return "https://" + u["webcal://".Length..];
                return u;
            })
            .Where(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                     || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        bool cleared;
        lock (_sync)
        {
            _feedUrls = clean;
            _refreshTimer?.Dispose();
            _refreshTimer = null;

            if (_feedUrls.Count == 0)
            {
                _events = [];
                _status = "Add an .ics calendar feed URL in Settings";
                cleared = true;
            }
            else
            {
                cleared = false;
                // Lazy 30-minute refresh strictly in RAM (zero disk writes)
                _refreshTimer = new Timer(_ => _ = RefreshAsync(), null, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30));
            }
        }

        if (cleared)
        {
            CalendarChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        List<string> urls;
        lock (_sync)
        {
            if (_feedUrls.Count == 0) return;
            urls = [.. _feedUrls];
        }

        var now = DateTimeOffset.Now;
        var windowStart = now.Date;
        var windowEnd = windowStart.AddDays(14);
        var collected = new List<CalendarEventItem>();
        int okCount = 0;

        foreach (string url in urls)
        {
            try
            {
                string ics = await Http.GetStringAsync(url);
                collected.AddRange(IcsParser.ParseIcsEvents(ics, windowStart, windowEnd));
                okCount++;
            }
            catch (Exception ex)
            {
                Win32InteropHelper.Log($"CalendarService.RefreshAsync failed for feed: {ex.Message}");
            }
        }

        var ordered = collected
            .Where(e => e.EndLocal >= now.AddMinutes(-15))
            .OrderBy(e => e.StartLocal)
            .Take(24)
            .ToList();

        lock (_sync)
        {
            if (okCount == 0)
            {
                // Preserve cached events in RAM during transient offline/sleep wake failures
                _status = _events.Count > 0
                    ? "Offline — showing cached events"
                    : "Unable to reach calendar feed";
            }
            else
            {
                _events = ordered;
                _status = ordered.Count == 0
                    ? "No upcoming events in the next 14 days"
                    : $"{ordered.Count} upcoming event{(ordered.Count == 1 ? "" : "s")}";
            }
        }

        CalendarChanged?.Invoke(this, EventArgs.Empty);
    }

    public static List<CalendarEventItem> ParseIcsEvents(string rawIcs, DateTimeOffset windowStart, DateTimeOffset windowEnd) =>
        IcsParser.ParseIcsEvents(rawIcs, windowStart, windowEnd);

    public void Dispose()
    {
        lock (_sync)
        {
            _refreshTimer?.Dispose();
            _refreshTimer = null;
        }
    }
}
