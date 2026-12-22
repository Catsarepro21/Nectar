using System.Text.Json;

namespace Nectar.WinUI.Services;

public sealed record ObsidianVault(string Name, string Path, bool IsOpen);

public sealed record ObsidianNote(string Title, string VaultName, string RelativePath, string FullPath)
{
    public string OpenUri => $"obsidian://open?path={Uri.EscapeDataString(FullPath)}";
}

/// <summary>
/// Lazily discovers Obsidian vaults from %APPDATA%\obsidian\obsidian.json (plus optional
/// Settings override) and searches Markdown notes on demand via Spotlight `obs` — 0 B/s idle I/O.
/// </summary>
public static class ObsidianService
{
    public static IReadOnlyList<ObsidianVault> DiscoverVaults(string? customVaultPath = null)
    {
        var list = new List<ObsidianVault>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(customVaultPath) && Directory.Exists(customVaultPath.Trim()))
        {
            string clean = customVaultPath.Trim();
            string name = Path.GetFileName(clean.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (seen.Add(clean))
            {
                list.Add(new ObsidianVault(string.IsNullOrWhiteSpace(name) ? "Vault" : name, clean, true));
            }
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string configPath = Path.Combine(appData, "obsidian", "obsidian.json");
        if (File.Exists(configPath))
        {
            try
            {
                string json = File.ReadAllText(configPath);
                foreach (var v in ParseObsidianConfigJson(json))
                {
                    if (Directory.Exists(v.Path) && seen.Add(v.Path))
                    {
                        list.Add(v);
                    }
                }
            }
            catch { }
        }

        return list;
    }

    public static IReadOnlyList<ObsidianVault> ParseObsidianConfigJson(string json)
    {
        var vaults = new List<ObsidianVault>();
        if (string.IsNullOrWhiteSpace(json)) return vaults;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("vaults", out var vaultsEl) || vaultsEl.ValueKind != JsonValueKind.Object)
                return vaults;

            foreach (var prop in vaultsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                string? path = prop.Value.TryGetProperty("path", out var pEl) && pEl.ValueKind == JsonValueKind.String
                    ? pEl.GetString()?.Trim()
                    : null;
                if (string.IsNullOrWhiteSpace(path)) continue;

                bool isOpen = prop.Value.TryGetProperty("open", out var oEl) && oEl.ValueKind == JsonValueKind.True;
                string name = Path.GetFileName(path.TrimEnd('\\', '/'));
                if (string.IsNullOrWhiteSpace(name)) name = "Vault";
                vaults.Add(new ObsidianVault(name, path, isOpen));
            }
        }
        catch { }

        return vaults.OrderByDescending(v => v.IsOpen).ToList();
    }

    public static IReadOnlyList<ObsidianNote> SearchNotes(string? customVaultPath, string? query, int maxResults = 8)
    {
        var vaults = DiscoverVaults(customVaultPath);
        if (vaults.Count == 0) return Array.Empty<ObsidianNote>();

        string q = (query ?? string.Empty).Trim();
        var matches = new List<(ObsidianNote Note, int Score, DateTime LastWrite)>();

        foreach (var vault in vaults)
        {
            foreach (var note in EnumerateVaultNotes(vault, maxFiles: 600))
            {
                int score = string.IsNullOrEmpty(q) ? 50 : ScoreNote(note, q);
                if (score <= 0) continue;
                DateTime mtime = DateTime.MinValue;
                try { mtime = File.GetLastWriteTimeUtc(note.FullPath); } catch { }
                matches.Add((note, score, mtime));
            }
        }

        return matches
            .OrderByDescending(m => m.Score)
            .ThenByDescending(m => m.LastWrite)
            .Take(maxResults)
            .Select(m => m.Note)
            .ToList();
    }

    public static string BuildNewNoteUri(string vaultName, string noteTitle)
    {
        string safeVault = Uri.EscapeDataString(string.IsNullOrWhiteSpace(vaultName) ? "Vault" : vaultName.Trim());
        string safeTitle = Uri.EscapeDataString(string.IsNullOrWhiteSpace(noteTitle) ? $"Note {DateTime.Now:yyyy-MM-dd HHmm}" : noteTitle.Trim());
        return $"obsidian://new?vault={safeVault}&name={safeTitle}";
    }

    private static IEnumerable<ObsidianNote> EnumerateVaultNotes(ObsidianVault vault, int maxFiles)
    {
        int count = 0;
        var stack = new Stack<string>();
        stack.Push(vault.Path);

        while (stack.Count > 0 && count < maxFiles)
        {
            string dir = stack.Pop();
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.md"); }
            catch { continue; }

            foreach (string file in files)
            {
                if (count >= maxFiles) yield break;
                count++;
                string rel = Path.GetRelativePath(vault.Path, file);
                string title = Path.GetFileNameWithoutExtension(file);
                yield return new ObsidianNote(title, vault.Name, rel, file);
            }

            try
            {
                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    string folderName = Path.GetFileName(sub);
                    if (folderName.StartsWith('.')) continue; // skip .obsidian, .git, .trash
                    stack.Push(sub);
                }
            }
            catch { }
        }
    }

    private static int ScoreNote(ObsidianNote note, string query)
    {
        if (note.Title.Equals(query, StringComparison.OrdinalIgnoreCase)) return 120;
        if (note.Title.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 100;
        if (note.Title.Contains(query, StringComparison.OrdinalIgnoreCase)) return 75;
        if (note.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase)) return 45;
        return 0;
    }
}
