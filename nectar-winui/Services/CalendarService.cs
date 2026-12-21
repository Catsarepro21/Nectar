using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed record CalendarEventItem(
    string Summary,
    DateTimeOffset StartLocal,
    DateTimeOffset EndLocal,
    bool IsAllDay,
    string Location,
    string? JoinUrl);

public sealed partial class CalendarService : IDisposable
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
                collected.AddRange(ParseIcsEvents(ics, windowStart, windowEnd));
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
            _events = ordered;
            _status = okCount == 0
                ? "Unable to reach calendar feed"
                : ordered.Count == 0
                    ? "No upcoming events in the next 14 days"
                    : $"{ordered.Count} upcoming event{(ordered.Count == 1 ? "" : "s")}";
        }

        CalendarChanged?.Invoke(this, EventArgs.Empty);
    }

    public static List<CalendarEventItem> ParseIcsEvents(string rawIcs, DateTimeOffset windowStart, DateTimeOffset windowEnd)
    {
        var results = new List<CalendarEventItem>();
        if (string.IsNullOrWhiteSpace(rawIcs)) return results;

        // RFC 5545 line unfolding (CRLF or LF followed by space/tab)
        string unfolded = rawIcs.Replace("\r\n ", "").Replace("\r\n\t", "").Replace("\n ", "").Replace("\n\t", "");
        string[] lines = unfolded.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        bool inEvent = false;
        string summary = string.Empty;
        string location = string.Empty;
        string description = string.Empty;
        string rrule = string.Empty;
        string conferenceUrl = string.Empty;
        bool isCancelled = false;
        DateTimeOffset? dtStart = null;
        DateTimeOffset? dtEnd = null;
        bool isAllDay = false;

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                summary = location = description = rrule = conferenceUrl = string.Empty;
                isCancelled = false;
                dtStart = dtEnd = null;
                isAllDay = false;
                continue;
            }

            if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (inEvent && dtStart.HasValue && !isCancelled)
                {
                    var start = dtStart.Value;
                    var end = dtEnd ?? (isAllDay ? start.AddDays(1) : start.AddHours(1));
                    string cleanSummary = UnescapeIcs(string.IsNullOrWhiteSpace(summary) ? "Untitled Event" : summary);
                    string cleanLoc = UnescapeIcs(location);
                    string cleanDesc = UnescapeIcs(description);
                    string? joinUrl = ExtractMeetingUrl(conferenceUrl)
                                      ?? ExtractMeetingUrl(cleanLoc)
                                      ?? ExtractMeetingUrl(cleanDesc);

                    if (string.IsNullOrWhiteSpace(rrule))
                    {
                        if (end >= windowStart && start <= windowEnd)
                        {
                            results.Add(new CalendarEventItem(cleanSummary, start, end, isAllDay, cleanLoc, joinUrl));
                        }
                    }
                    else
                    {
                        ExpandRRule(results, cleanSummary, start, end - start, isAllDay, cleanLoc, joinUrl, rrule, windowStart, windowEnd);
                    }
                }
                inEvent = false;
                continue;
            }

            if (!inEvent) continue;

            int colon = line.IndexOf(':');
            if (colon <= 0) continue;

            string keyPart = line[..colon];
            string value = line[(colon + 1)..];
            string key = keyPart.Split(';')[0].ToUpperInvariant();

            switch (key)
            {
                case "SUMMARY":
                    summary = value;
                    break;
                case "LOCATION":
                    location = value;
                    break;
                case "DESCRIPTION":
                    description = value;
                    break;
                case "RRULE":
                    rrule = value;
                    break;
                case "URL":
                case "X-GOOGLE-CONFERENCE":
                    if (string.IsNullOrWhiteSpace(conferenceUrl)) conferenceUrl = value;
                    break;
                case "STATUS":
                    isCancelled = value.Trim().Equals("CANCELLED", StringComparison.OrdinalIgnoreCase);
                    break;
                case "DTSTART":
                    if (TryParseIcsDate(keyPart, value, out var s, out bool sAllDay))
                    {
                        dtStart = s;
                        isAllDay = sAllDay;
                    }
                    break;
                case "DTEND":
                    if (TryParseIcsDate(keyPart, value, out var e, out _))
                    {
                        dtEnd = e;
                    }
                    break;
            }
        }

        return results;
    }

    private static void ExpandRRule(
        List<CalendarEventItem> output,
        string summary,
        DateTimeOffset firstStart,
        TimeSpan duration,
        bool isAllDay,
        string location,
        string? joinUrl,
        string rrule,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd)
    {
        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string token in rrule.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = token.Split('=', 2);
            if (kv.Length == 2)
            {
                parts[kv[0].Trim().ToUpperInvariant()] = kv[1].Trim().ToUpperInvariant();
            }
        }

        if (!parts.TryGetValue("FREQ", out string? freq)) return;
        int interval = parts.TryGetValue("INTERVAL", out string? ivStr) && int.TryParse(ivStr, out int iv) && iv > 0 ? iv : 1;
        int maxCount = parts.TryGetValue("COUNT", out string? cStr) && int.TryParse(cStr, out int cnt) && cnt > 0 ? Math.Min(cnt, 500) : 500;
        DateTimeOffset until = windowEnd;
        if (parts.TryGetValue("UNTIL", out string? uStr) && TryParseIcsDate("UNTIL", uStr, out var uDt, out _) && uDt < until)
        {
            until = uDt;
        }

        HashSet<DayOfWeek>? byDay = null;
        if (parts.TryGetValue("BYDAY", out string? byDayStr))
        {
            byDay = [];
            foreach (string token in byDayStr.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string code = token.Length >= 2 ? token[^2..] : token;
                DayOfWeek? dow = code switch
                {
                    "SU" => DayOfWeek.Sunday,
                    "MO" => DayOfWeek.Monday,
                    "TU" => DayOfWeek.Tuesday,
                    "WE" => DayOfWeek.Wednesday,
                    "TH" => DayOfWeek.Thursday,
                    "FR" => DayOfWeek.Friday,
                    "SA" => DayOfWeek.Saturday,
                    _ => null
                };
                if (dow.HasValue) byDay.Add(dow.Value);
            }
        }

        if (freq == "DAILY")
        {
            var cur = firstStart;
            int emitted = 0;
            while (cur <= until && emitted < maxCount)
            {
                if (cur + duration >= windowStart && cur <= windowEnd)
                {
                    output.Add(new CalendarEventItem(summary, cur, cur + duration, isAllDay, location, joinUrl));
                }
                emitted++;
                cur = cur.AddDays(interval);
            }
        }
        else if (freq == "WEEKLY")
        {
            var days = (byDay is { Count: > 0 }) ? byDay : [firstStart.DayOfWeek];
            // Fast-forward week anchor close to windowStart if far in the past
            var weekStart = firstStart.Date.AddDays(-(int)firstStart.DayOfWeek);
            var tod = firstStart.TimeOfDay;
            int emitted = 0;

            for (int w = 0; w < 260 && emitted < maxCount; w++)
            {
                var baseDate = weekStart.AddDays(w * 7 * interval);
                if (baseDate > until.Date) break;

                for (int d = 0; d < 7; d++)
                {
                    var candidateDate = baseDate.AddDays(d);
                    if (!days.Contains(candidateDate.DayOfWeek)) continue;
                    var candidate = new DateTimeOffset(candidateDate + tod, TimeZoneInfo.Local.GetUtcOffset(candidateDate + tod));
                    if (candidate < firstStart) continue;
                    if (candidate > until) return;

                    emitted++;
                    if (emitted > maxCount) return;

                    if (candidate + duration >= windowStart && candidate <= windowEnd)
                    {
                        output.Add(new CalendarEventItem(summary, candidate, candidate + duration, isAllDay, location, joinUrl));
                    }
                }
            }
        }
    }

    private static bool TryParseIcsDate(string keyPart, string value, out DateTimeOffset result, out bool isAllDay)
    {
        result = default;
        isAllDay = keyPart.Contains("VALUE=DATE", StringComparison.OrdinalIgnoreCase) || value.Length == 8;

        if (isAllDay && DateTime.TryParseExact(value[..Math.Min(8, value.Length)], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            result = new DateTimeOffset(d, TimeZoneInfo.Local.GetUtcOffset(d));
            return true;
        }

        if (value.EndsWith('Z') && DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc))
        {
            result = new DateTimeOffset(utc, TimeSpan.Zero).ToLocalTime();
            return true;
        }

        if (DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            TimeZoneInfo tz = TimeZoneInfo.Local;
            int tzIdx = keyPart.IndexOf("TZID=", StringComparison.OrdinalIgnoreCase);
            if (tzIdx >= 0)
            {
                string rawTz = keyPart[(tzIdx + 5)..].Split(';')[0].Trim().Trim('"');
                if (TimeZoneInfo.TryFindSystemTimeZoneById(rawTz, out var parsedTz))
                {
                    tz = parsedTz;
                }
            }
            result = new DateTimeOffset(local, tz.GetUtcOffset(local)).ToLocalTime();
            return true;
        }

        return false;
    }

    private static string UnescapeIcs(string s) => s
        .Replace("\\n", " ")
        .Replace("\\N", " ")
        .Replace("\\,", ",")
        .Replace("\\;", ";")
        .Replace("\\\\", "\\")
        .Trim();

    [GeneratedRegex(@"https?://(?:meet\.google\.com|[\w.-]*zoom\.us|[\w.-]*zoom\.gov|teams\.microsoft\.com|teams\.live\.com|[\w.-]*webex\.com|discord\.gg|discord\.com/events|whereby\.com|meet\.jit\.si|chime\.aws|app\.slack\.com/huddle|cal\.com)/[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex MeetingUrlRegex();

    private static string? ExtractMeetingUrl(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = MeetingUrlRegex().Match(text);
        return m.Success ? m.Value.TrimEnd('.', ',', ';', ')') : null;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _refreshTimer?.Dispose();
            _refreshTimer = null;
        }
    }
}
