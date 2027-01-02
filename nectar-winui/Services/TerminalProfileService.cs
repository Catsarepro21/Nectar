using System.Text.Json;

namespace Nectar.WinUI.Services;

public sealed record TerminalProfile(
    string Name,
    string Source,
    string CommandLine);

/// <summary>
/// Lazily parses Windows Terminal settings.json (Stable &amp; Preview) to surface configured
/// shell profiles (PowerShell, WSL distros, Git Bash, CMD) in Spotlight via `wt`.
/// </summary>
public static class TerminalProfileService
{
    public static IReadOnlyList<TerminalProfile> LoadLocalProfiles(string? filter = null, int maxResults = 8)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] paths =
        [
            Path.Combine(localAppData, "Packages", "Microsoft.WindowsTerminal_8wekyb3d8bbwe", "LocalState", "settings.json"),
            Path.Combine(localAppData, "Packages", "Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe", "LocalState", "settings.json"),
            Path.Combine(localAppData, "Microsoft", "Windows Terminal", "settings.json")
        ];

        var profiles = new List<TerminalProfile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string path in paths)
        {
            if (!File.Exists(path)) continue;
            try
            {
                string json = File.ReadAllText(path);
                foreach (var p in ParseSettingsJson(json))
                {
                    if (seen.Add(p.Name))
                    {
                        profiles.Add(p);
                    }
                }
            }
            catch { }
        }

        string q = (filter ?? string.Empty).Trim();
        return profiles
            .Where(p => string.IsNullOrEmpty(q) ||
                        p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        p.Source.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        p.CommandLine.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Take(maxResults)
            .ToList();
    }

    public static IReadOnlyList<TerminalProfile> ParseSettingsJson(string json)
    {
        var list = new List<TerminalProfile>();
        if (string.IsNullOrWhiteSpace(json)) return list;

        try
        {
            var opts = new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            };
            using var doc = JsonDocument.Parse(json, opts);
            if (!doc.RootElement.TryGetProperty("profiles", out var profilesEl))
                return list;

            JsonElement arr = default;
            if (profilesEl.ValueKind == JsonValueKind.Array)
            {
                arr = profilesEl;
            }
            else if (profilesEl.ValueKind == JsonValueKind.Object &&
                     profilesEl.TryGetProperty("list", out var listEl) &&
                     listEl.ValueKind == JsonValueKind.Array)
            {
                arr = listEl;
            }
            else
            {
                return list;
            }

            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("hidden", out var hiddenEl) && hiddenEl.ValueKind == JsonValueKind.True)
                    continue;

                string name = item.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                    ? (nEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;

                string source = item.TryGetProperty("source", out var sEl) && sEl.ValueKind == JsonValueKind.String
                    ? (sEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                string cmd = item.TryGetProperty("commandline", out var cEl) && cEl.ValueKind == JsonValueKind.String
                    ? (cEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;

                list.Add(new TerminalProfile(name, source, cmd));
            }
        }
        catch
        {
            // Malformed settings.json
        }

        return list;
    }
}
