using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;

namespace Nectar.WinUI.Services;

public sealed record CalendarEventItem(
    string Summary,
    DateTimeOffset StartLocal,
    DateTimeOffset EndLocal,
    bool IsAllDay,
    string Location,
    string? JoinUrl);

/// <summary>
/// Pure-C# RFC 5545 .ics calendar parser with RRULE fast-forward expansion, DURATION support,
/// single-pass unescaping, and conferencing URL extraction. Zero WinUI/WinRT dependencies so
/// it compiles and runs directly under net8.0 xUnit tests.
/// </summary>
public static partial class IcsParser
{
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
        string directConferenceUrl = string.Empty;
        bool isCancelled = false;
        DateTimeOffset? dtStart = null;
        DateTimeOffset? dtEnd = null;
        TimeSpan? parsedDuration = null;
        bool isAllDay = false;

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                summary = location = description = rrule = conferenceUrl = directConferenceUrl = string.Empty;
                isCancelled = false;
                dtStart = dtEnd = null;
                parsedDuration = null;
                isAllDay = false;
                continue;
            }

            if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (inEvent && dtStart.HasValue && !isCancelled)
                {
                    var start = dtStart.Value;
                    var end = dtEnd
                              ?? (parsedDuration.HasValue && parsedDuration.Value > TimeSpan.Zero
                                  ? start + parsedDuration.Value
                                  : (isAllDay ? start.AddDays(1) : start.AddHours(1)));
                    string cleanSummary = UnescapeIcs(string.IsNullOrWhiteSpace(summary) ? "Untitled Event" : summary);
                    string cleanLoc = UnescapeIcs(location);
                    string cleanDesc = UnescapeIcs(description);
                    string? joinUrl = NormalizeDirectConferenceUrl(directConferenceUrl)
                                      ?? ExtractMeetingUrl(conferenceUrl)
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
                case "X-GOOGLE-CONFERENCE":
                    if (string.IsNullOrWhiteSpace(directConferenceUrl)) directConferenceUrl = value.Trim();
                    break;
                case "URL":
                    if (string.IsNullOrWhiteSpace(conferenceUrl)) conferenceUrl = value.Trim();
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
                case "DURATION":
                    try
                    {
                        parsedDuration = XmlConvert.ToTimeSpan(value.Trim());
                    }
                    catch { }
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
        int cnt = 0;
        bool hasExplicitCount = parts.TryGetValue("COUNT", out string? cStr) && int.TryParse(cStr, out cnt) && cnt > 0;
        int maxCount = hasExplicitCount ? Math.Min(cnt, 500) : 500;
        DateTimeOffset until = windowEnd;
        if (parts.TryGetValue("UNTIL", out string? uStr) && TryParseIcsDate("UNTIL", uStr, out var uDt, out bool uAllDay))
        {
            if (uAllDay)
            {
                // Date-only UNTIL includes the entire end date
                uDt = uDt.AddDays(1).AddTicks(-1);
            }
            if (uDt < until)
            {
                until = uDt;
            }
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
            DateTime curLocalDate = firstStart.Date;
            TimeSpan tod = firstStart.TimeOfDay;

            // Fast-forward far-past daily series when COUNT is absent so >500-day-old rules don't vanish
            if (!hasExplicitCount && firstStart + duration < windowStart)
            {
                int daysBehind = (int)((windowStart.Date - curLocalDate).TotalDays);
                int steps = Math.Max(0, (daysBehind / interval) - 1);
                curLocalDate = curLocalDate.AddDays((long)steps * interval);
            }

            int iterations = 0;
            while (iterations < maxCount)
            {
                DateTime localWall = curLocalDate + tod;
                var cur = new DateTimeOffset(localWall, TimeZoneInfo.Local.GetUtcOffset(localWall));
                if (cur > until) break;

                if (cur + duration >= windowStart && cur <= windowEnd)
                {
                    output.Add(new CalendarEventItem(summary, cur, cur + duration, isAllDay, location, joinUrl));
                }

                iterations++;
                curLocalDate = curLocalDate.AddDays(interval);
            }
        }
        else if (freq == "WEEKLY")
        {
            var days = (byDay is { Count: > 0 }) ? byDay : [firstStart.DayOfWeek];
            var weekStart = firstStart.Date.AddDays(-(int)firstStart.DayOfWeek);
            var tod = firstStart.TimeOfDay;

            // Fast-forward week anchor when COUNT is absent so multi-year weekly series don't vanish
            if (!hasExplicitCount && weekStart.AddDays(7) < windowStart.Date)
            {
                int daysBehind = (int)((windowStart.Date - weekStart).TotalDays);
                int weekStride = 7 * interval;
                int steps = Math.Max(0, (daysBehind / weekStride) - 1);
                weekStart = weekStart.AddDays((long)steps * weekStride);
            }

            int emitted = 0;
            for (int w = 0; w < 260 && emitted < maxCount; w++)
            {
                var baseDate = weekStart.AddDays((long)w * 7 * interval);
                if (baseDate > until.Date) break;

                for (int d = 0; d < 7; d++)
                {
                    var candidateDate = baseDate.AddDays(d);
                    if (!days.Contains(candidateDate.DayOfWeek)) continue;
                    DateTime wall = candidateDate + tod;
                    var candidate = new DateTimeOffset(wall, TimeZoneInfo.Local.GetUtcOffset(wall));
                    if (candidate < firstStart) continue;
                    if (candidate > until) return;

                    emitted++;
                    if (hasExplicitCount && emitted > maxCount) return;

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

    [GeneratedRegex(@"\\([nN,;\\])")]
    private static partial Regex IcsEscapeRegex();

    public static string UnescapeIcs(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        return IcsEscapeRegex().Replace(s, m => m.Groups[1].Value switch
        {
            "n" or "N" => " ",
            "," => ",",
            ";" => ";",
            "\\" => "\\",
            _ => m.Value
        }).Trim();
    }

    private static string? NormalizeDirectConferenceUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            return uri.ToString();
        }
        return null;
    }

    [GeneratedRegex(@"https?://(?:meet\.google\.com|[\w.-]*zoom\.us|[\w.-]*zoom\.gov|teams\.microsoft\.com|teams\.live\.com|[\w.-]*webex\.com|discord\.gg|discord\.com/events|whereby\.com|meet\.jit\.si|chime\.aws|app\.slack\.com/huddle|cal\.com)/[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex MeetingUrlRegex();

    public static string? ExtractMeetingUrl(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = MeetingUrlRegex().Match(text);
        return m.Success ? m.Value.TrimEnd('.', ',', ';', ')') : null;
    }
}
