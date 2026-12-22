using System.Text.Json;

namespace Nectar.WinUI.Services;

public sealed record BrowserBookmark(
    string Title,
    string Url,
    string Browser,
    string Folder);

/// <summary>
/// Lazily parses Chromium-family (Chrome, Edge, Brave) Bookmarks JSON files strictly
/// on Spotlight demand (0 B/s idle disk I/O). Cached by file last-write timestamp.
/// </summary>
public static class BrowserBookmarkService
{
    private static readonly object CacheLock = new();
    private static DateTime _lastScanUtc = DateTime.MinValue;
    private static List<BrowserBookmark> _cached = [];

    public static IReadOnlyList<BrowserBookmark> Search(string? query, int maxResults = 8)
    {
        var all = LoadAllLocalBookmarks();
        string q = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(q))
        {
            return all.Take(maxResults).ToList();
        }

        return all
            .Select(b => (Bookmark: b, Score: ScoreBookmark(b, q)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Bookmark.Title.Length)
            .Take(maxResults)
            .Select(x => x.Bookmark)
            .ToList();
    }

    public static IReadOnlyList<BrowserBookmark> LoadAllLocalBookmarks()
    {
        lock (CacheLock)
        {
            if ((DateTime.UtcNow - _lastScanUtc).TotalSeconds < 30 && _cached.Count > 0)
            {
                return _cached;
            }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var sources = new (string Browser, string Path)[]
        {
            ("Brave", Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data", "Default", "Bookmarks")),
            ("Chrome", Path.Combine(localAppData, "Google", "Chrome", "User Data", "Default", "Bookmarks")),
            ("Edge", Path.Combine(localAppData, "Microsoft", "Edge", "User Data", "Default", "Bookmarks"))
        };

        var results = new List<BrowserBookmark>(64);
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (browser, path) in sources)
        {
            if (!File.Exists(path)) continue;
            try
            {
                string json = File.ReadAllText(path);
                foreach (var bm in ParseChromiumBookmarksJson(json, browser))
                {
                    if (seenUrls.Add(bm.Url))
                    {
                        results.Add(bm);
                    }
                }
            }
            catch
            {
                // Ignore locked or malformed browser profile files
            }
        }

        lock (CacheLock)
        {
            _cached = results;
            _lastScanUtc = DateTime.UtcNow;
        }
        return results;
    }

    public static IReadOnlyList<BrowserBookmark> ParseChromiumBookmarksJson(string json, string browserName)
    {
        var list = new List<BrowserBookmark>();
        if (string.IsNullOrWhiteSpace(json)) return list;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("roots", out var roots) || roots.ValueKind != JsonValueKind.Object)
                return list;

            foreach (var rootProp in roots.EnumerateObject())
            {
                if (rootProp.Value.ValueKind == JsonValueKind.Object)
                {
                    WalkNode(rootProp.Value, browserName, string.Empty, list);
                }
            }
        }
        catch
        {
            // Invalid JSON
        }

        return list;
    }

    private static void WalkNode(JsonElement node, string browser, string folder, List<BrowserBookmark> output)
    {
        if (output.Count >= 500) return;

        string? type = node.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String
            ? tEl.GetString()
            : null;
        string name = node.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
            ? (nEl.GetString() ?? string.Empty).Trim()
            : string.Empty;

        if (string.Equals(type, "url", StringComparison.OrdinalIgnoreCase))
        {
            string? url = node.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String
                ? uEl.GetString()?.Trim()
                : null;
            if (!string.IsNullOrWhiteSpace(url) &&
                (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                 url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
            {
                output.Add(new BrowserBookmark(
                    string.IsNullOrWhiteSpace(name) ? url : name,
                    url,
                    browser,
                    folder));
            }
            return;
        }

        if (node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            string nextFolder = string.IsNullOrWhiteSpace(name)
                ? folder
                : (string.IsNullOrWhiteSpace(folder) ? name : $"{folder}/{name}");
            foreach (var child in children.EnumerateArray())
            {
                if (child.ValueKind == JsonValueKind.Object)
                {
                    WalkNode(child, browser, nextFolder, output);
                }
            }
        }
    }

    private static int ScoreBookmark(BrowserBookmark bm, string query)
    {
        if (bm.Title.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 100;
        if (bm.Title.Contains(query, StringComparison.OrdinalIgnoreCase)) return 70;
        if (bm.Url.Contains(query, StringComparison.OrdinalIgnoreCase)) return 50;
        if (bm.Folder.Contains(query, StringComparison.OrdinalIgnoreCase)) return 35;
        return 0;
    }
}
