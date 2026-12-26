using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nectar.WinUI.Services;

public sealed record SyncedLyricLine(TimeSpan Timestamp, string Text);

public sealed record TrackLyricsResult(
    string TrackKey,
    IReadOnlyList<SyncedLyricLine> SyncedLines,
    string? PlainLyrics,
    bool IsInstrumental,
    DateTimeOffset FetchedAtUtc)
{
    public bool HasSyncedLyrics => SyncedLines.Count > 0;
}

/// <summary>
/// Zero-auth synced lyrics engine backed by LRCLIB (https://lrclib.net/docs)
/// with LRC [mm:ss.xx] parsing, positive + negative 404 caching, binary-search
/// active-line lookup, and 180Hz-smooth SMTC timeline extrapolation.
/// </summary>
public sealed partial class LyricsService : IDisposable
{
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan PositiveCacheTtl = TimeSpan.FromDays(7);
    private const int MaxCacheEntries = 200;

    private readonly object _sync = new();
    private readonly Dictionary<string, TrackLyricsResult?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _cacheTimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private volatile bool _disposed;

    public LyricsService(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Nectar/1.0 (+https://github.com/Catsarepro21/Nectar)");
            _http.DefaultRequestHeaders.TryAddWithoutValidation("Lrclib-App-Id", "Nectar/1.0");
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            _ownsHttp = true;
        }
    }

    public static string BuildTrackKey(string? artist, string? title, double durationSeconds)
    {
        string a = (artist ?? string.Empty).Trim().ToLowerInvariant();
        string t = (title ?? string.Empty).Trim().ToLowerInvariant();
        int durBucket = Math.Max(0, (int)Math.Round(durationSeconds));
        return $"{a}|{t}|{durBucket}";
    }

    /// <summary>
    /// Extrapolates smooth playback position between coarse SMTC timeline updates.
    /// </summary>
    public static TimeSpan ExtrapolatePosition(
        TimeSpan lastPosition,
        DateTimeOffset lastUpdatedUtc,
        DateTimeOffset nowUtc,
        bool isPlaying,
        double playbackRate = 1.0,
        TimeSpan? endTime = null)
    {
        if (!isPlaying || playbackRate <= 0.0 || lastUpdatedUtc == default)
        {
            return ClampPosition(lastPosition, endTime);
        }

        double elapsedSec = Math.Max(0.0, (nowUtc - lastUpdatedUtc).TotalSeconds);
        // Guard against stale SMTC sessions that haven't refreshed in hours
        if (elapsedSec > 600.0) elapsedSec = 0.0;
        var extrapolated = lastPosition + TimeSpan.FromSeconds(elapsedSec * playbackRate);
        return ClampPosition(extrapolated, endTime);
    }

    private static TimeSpan ClampPosition(TimeSpan pos, TimeSpan? endTime)
    {
        if (pos < TimeSpan.Zero) return TimeSpan.Zero;
        if (endTime.HasValue && endTime.Value > TimeSpan.Zero && pos > endTime.Value)
        {
            return endTime.Value;
        }
        return pos;
    }

    /// <summary>
    /// Parses standard LRC format ([mm:ss.xx] or [mm:ss.xxx] with optional multi-timestamps per line).
    /// </summary>
    public static IReadOnlyList<SyncedLyricLine> ParseLrc(string? lrcText)
    {
        if (string.IsNullOrWhiteSpace(lrcText)) return Array.Empty<SyncedLyricLine>();

        var result = new List<SyncedLyricLine>();
        var lines = lrcText.Split('\n');
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;

            var matches = LrcTimestampRegex().Matches(line);
            if (matches.Count == 0) continue;

            string text = LrcTimestampRegex().Replace(line, string.Empty).Trim();
            foreach (Match m in matches)
            {
                if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int min)) continue;
                if (!int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sec)) continue;
                string fracRaw = m.Groups[3].Value;
                int ms = 0;
                if (fracRaw.Length == 2 && int.TryParse(fracRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cs))
                {
                    ms = cs * 10;
                }
                else if (fracRaw.Length >= 3 && int.TryParse(fracRaw[..3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int millis))
                {
                    ms = millis;
                }

                var ts = new TimeSpan(0, 0, min, sec, ms);
                result.Add(new SyncedLyricLine(ts, text));
            }
        }

        result.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        return result;
    }

    /// <summary>
    /// Binary-searches the active lyric line for a given playback position.
    /// Returns null before the first timestamped line.
    /// </summary>
    public static SyncedLyricLine? GetActiveLine(IReadOnlyList<SyncedLyricLine>? lines, TimeSpan position)
    {
        if (lines is null || lines.Count == 0) return null;
        if (position < lines[0].Timestamp) return null;

        int lo = 0;
        int hi = lines.Count - 1;
        int best = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (lines[mid].Timestamp <= position)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return lines[best];
    }

    public async Task<TrackLyricsResult?> FetchLyricsAsync(
        string artist,
        string title,
        string? album = null,
        double durationSeconds = 0,
        CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(title)) return null;

        string key = BuildTrackKey(artist, title, durationSeconds);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        lock (_sync)
        {
            if (_cache.TryGetValue(key, out var cached) && _cacheTimes.TryGetValue(key, out var ts))
            {
                TimeSpan ttl = cached is null ? NegativeCacheTtl : PositiveCacheTtl;
                if (now - ts < ttl) return cached;
            }
        }

        var getOutcome = await QueryLrclibGetAsync(key, artist, title, album, durationSeconds, ct);
        TrackLyricsResult? fetched = getOutcome.Result;
        bool definitiveNotFound = getOutcome.IsDefinitiveNotFound;

        if (fetched is null)
        {
            var searchOutcome = await QueryLrclibSearchAsync(key, artist, title, durationSeconds, ct);
            fetched = searchOutcome.Result;
            definitiveNotFound = definitiveNotFound && searchOutcome.IsDefinitiveNotFound;
        }

        // Only populate the 6-hour negative cache when LRCLIB definitively reported no lyrics (404 + empty search).
        // Transient timeouts, offline errors, or 5xx responses are left uncached so the next check retries.
        if (fetched is not null || definitiveNotFound)
        {
            lock (_sync)
            {
                if (_cache.Count >= MaxCacheEntries)
                {
                    string? oldestKey = _cacheTimes.OrderBy(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault();
                    if (oldestKey is not null)
                    {
                        _cache.Remove(oldestKey);
                        _cacheTimes.Remove(oldestKey);
                    }
                }
                _cache[key] = fetched;
                _cacheTimes[key] = now;
            }
        }

        return fetched;
    }

    private readonly record struct LrclibQueryOutcome(TrackLyricsResult? Result, bool IsDefinitiveNotFound);

    private async Task<LrclibQueryOutcome> QueryLrclibGetAsync(
        string key,
        string artist,
        string title,
        string? album,
        double durationSeconds,
        CancellationToken ct)
    {
        try
        {
            var qs = new List<string>
            {
                $"track_name={Uri.EscapeDataString(title.Trim())}",
                $"artist_name={Uri.EscapeDataString((artist ?? string.Empty).Trim())}"
            };
            if (!string.IsNullOrWhiteSpace(album))
            {
                qs.Add($"album_name={Uri.EscapeDataString(album.Trim())}");
            }
            if (durationSeconds > 1.0)
            {
                qs.Add($"duration={(int)Math.Round(durationSeconds)}");
            }

            string url = $"https://lrclib.net/api/get?{string.Join("&", qs)}";
            using var resp = await _http.GetAsync(url, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound) return new(null, true);
            if (!resp.IsSuccessStatusCode) return new(null, false);
            if (resp.Content.Headers.ContentType?.MediaType is string mt && !mt.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                return new(null, false);
            }

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var parsed = ParseLrclibElement(key, doc.RootElement);
            return new(parsed, parsed is null);
        }
        catch
        {
            return new(null, false);
        }
    }

    private async Task<LrclibQueryOutcome> QueryLrclibSearchAsync(
        string key,
        string artist,
        string title,
        double durationSeconds,
        CancellationToken ct)
    {
        try
        {
            string query = string.IsNullOrWhiteSpace(artist) ? title.Trim() : $"{artist.Trim()} {title.Trim()}";
            string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(query)}";
            using var resp = await _http.GetAsync(url, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound) return new(null, true);
            if (!resp.IsSuccessStatusCode) return new(null, false);
            if (resp.Content.Headers.ContentType?.MediaType is string mt && !mt.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                return new(null, false);
            }

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return new(null, false);

            TrackLyricsResult? bestSynced = null;
            TrackLyricsResult? bestPlain = null;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (durationSeconds > 1.0 && item.TryGetProperty("duration", out var durEl) && durEl.TryGetDouble(out double d))
                {
                    if (Math.Abs(d - durationSeconds) > 5.0) continue;
                }
                var parsed = ParseLrclibElement(key, item);
                if (parsed is null) continue;
                if (parsed.HasSyncedLyrics)
                {
                    bestSynced = parsed;
                    break;
                }
                bestPlain ??= parsed;
            }
            var best = bestSynced ?? bestPlain;
            return new(best, best is null);
        }
        catch
        {
            return new(null, false);
        }
    }

    private static TrackLyricsResult? ParseLrclibElement(string key, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        bool instrumental = root.TryGetProperty("instrumental", out var instEl) && instEl.ValueKind == JsonValueKind.True;
        string? synced = root.TryGetProperty("syncedLyrics", out var syncEl) && syncEl.ValueKind == JsonValueKind.String
            ? syncEl.GetString()
            : null;
        string? plain = root.TryGetProperty("plainLyrics", out var plainEl) && plainEl.ValueKind == JsonValueKind.String
            ? plainEl.GetString()
            : null;

        var lines = ParseLrc(synced);
        if (!instrumental && lines.Count == 0 && string.IsNullOrWhiteSpace(plain)) return null;
        return new TrackLyricsResult(key, lines, plain, instrumental, DateTimeOffset.UtcNow);
    }

    [GeneratedRegex(@"\[(\d{1,3}):(\d{2})(?:\.(\d{1,3}))?\]")]
    private static partial Regex LrcTimestampRegex();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsHttp) _http.Dispose();
    }
}
