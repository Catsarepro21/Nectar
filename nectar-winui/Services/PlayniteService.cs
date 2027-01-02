using System.Text.Json;

namespace Nectar.WinUI.Services;

public sealed record PlayniteGame(
    string Id,
    string Name,
    bool IsInstalled,
    long PlaytimeSeconds,
    string SourceName)
{
    public string LaunchUri => $"playnite://playnite/start/{Id}";
}

/// <summary>
/// Lazily reads Playnite's local JSON game library strictly on Spotlight demand (`game <query>`).
/// Zero background polling and 0 B/s idle disk I/O.
/// </summary>
public static class PlayniteService
{
    private static readonly object CacheLock = new();
    private static DateTime _lastScanUtc = DateTime.MinValue;
    private static IReadOnlyList<PlayniteGame> _cached = Array.Empty<PlayniteGame>();

    public static string ResolveGamesDirectory(string? customLibraryPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customLibraryPath))
        {
            string trimmed = customLibraryPath.Trim();
            string nested = Path.Combine(trimmed, "games");
            if (Directory.Exists(nested)) return nested;
            if (Directory.Exists(trimmed)) return trimmed;
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string standard = Path.Combine(appData, "Playnite", "library", "games");
        if (Directory.Exists(standard)) return standard;

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string portable = Path.Combine(localAppData, "Playnite", "library", "games");
        if (Directory.Exists(portable)) return portable;

        return string.Empty;
    }

    public static bool IsDetected(string? customLibraryPath = null)
    {
        if (!string.IsNullOrEmpty(ResolveGamesDirectory(customLibraryPath))) return true;
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return File.Exists(Path.Combine(localAppData, "Playnite", "Playnite.DesktopApp.exe"));
    }

    public static IReadOnlyList<PlayniteGame> SearchGames(string? customLibraryPath, string? query, int maxResults = 8)
    {
        var games = LoadLocalGames(customLibraryPath);
        string q = (query ?? string.Empty).Trim();

        return games
            .Where(g => string.IsNullOrEmpty(q) ||
                        g.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(g => g.IsInstalled)
            .ThenByDescending(g => !string.IsNullOrEmpty(q) && g.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(g => g.PlaytimeSeconds)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();
    }

    public static IReadOnlyList<PlayniteGame> LoadLocalGames(string? customLibraryPath = null)
    {
        lock (CacheLock)
        {
            if ((DateTime.UtcNow - _lastScanUtc).TotalSeconds < 45 && _cached.Count > 0)
            {
                return _cached;
            }
        }

        string dir = ResolveGamesDirectory(customLibraryPath);
        if (string.IsNullOrEmpty(dir)) return Array.Empty<PlayniteGame>();

        var list = new List<PlayniteGame>();
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*.json").Take(1200))
            {
                try
                {
                    var game = ParseGameJson(File.ReadAllText(file));
                    if (game is not null) list.Add(game);
                }
                catch { }
            }
        }
        catch { }

        lock (CacheLock)
        {
            _cached = list;
            _lastScanUtc = DateTime.UtcNow;
        }
        return list;
    }

    public static PlayniteGame? ParseGameJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string id = root.TryGetProperty("Id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                ? (idEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            string name = root.TryGetProperty("Name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                ? (nEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) return null;

            bool isHidden = root.TryGetProperty("Hidden", out var hEl) && hEl.ValueKind == JsonValueKind.True;
            if (isHidden) return null;

            bool isInstalled = root.TryGetProperty("IsInstalled", out var instEl) && instEl.ValueKind == JsonValueKind.True;
            long playtime = root.TryGetProperty("Playtime", out var ptEl) && ptEl.TryGetInt64(out long p) ? p : 0;
            string source = root.TryGetProperty("SourceName", out var sEl) && sEl.ValueKind == JsonValueKind.String
                ? (sEl.GetString() ?? string.Empty).Trim()
                : "Playnite";

            return new PlayniteGame(id, name, isInstalled, playtime, string.IsNullOrWhiteSpace(source) ? "Playnite" : source);
        }
        catch
        {
            return null;
        }
    }
}
