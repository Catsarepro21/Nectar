using System.Diagnostics;
using System.Text.Json;

namespace Nectar.WinUI.Services;

public sealed record LocalScriptCommand(
    string Name,
    string Description,
    string FilePath,
    string Extension,
    string? Arg1Prompt);

public sealed record TextSnippetItem(
    string Keyword,
    string Title,
    string Template);

public sealed record QuicklinkItem(
    string Keyword,
    string Title,
    string UrlTemplate);

public sealed class SnippetsStoreData
{
    public List<TextSnippetItem> Snippets { get; set; } = [];
    public List<QuicklinkItem> Quicklinks { get; set; } = [];
}

/// <summary>
/// Zero-daemon local Script Commands, Snippets (with dynamic placeholder expansion), and
/// parameterized Quicklinks. Lazily scans %APPDATA%\Nectar\Scripts and %LOCALAPPDATA%\Nectar\snippets.json
/// strictly when Spotlight opens — 0 B/s idle disk I/O and 0% idle CPU.
/// Pure C# (net8.0) so all parsing and expansion logic is directly xUnit tested.
/// </summary>
public sealed class ScriptAndSnippetService
{
    private static readonly HashSet<string> SupportedScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ps1", ".py", ".bat", ".cmd"
    };

    private static readonly IReadOnlyList<TextSnippetItem> DefaultSnippets =
    [
        new("date", "ISO Date Stamp", "{date}"),
        new("now", "Date & Time Stamp", "{date} {time}"),
        new("uuid", "Random UUID", "{uuid}"),
        new("pr", "PR Checklist Template", "## Summary\n- {clipboard}\n\n## Verification\n- [ ] Build green (0 warnings)\n- [ ] Tests passing")
    ];

    private static readonly IReadOnlyList<QuicklinkItem> DefaultQuicklinks =
    [
        new("ghrepo", "Open GitHub Repo", "https://github.com/{arg}"),
        new("rfc", "Look up IETF RFC", "https://datatracker.ietf.org/doc/html/rfc{arg}"),
        new("caniuse", "Can I Use Feature", "https://caniuse.com/?search={arg}")
    ];

    private DateTimeOffset _lastScriptScanUtc = DateTimeOffset.MinValue;
    private List<LocalScriptCommand> _cachedScripts = [];
    private DateTimeOffset _lastSnippetScanUtc = DateTimeOffset.MinValue;
    private SnippetsStoreData _cachedStore = new();

    public static string ScriptsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nectar", "Scripts");

    public static string SnippetsFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nectar", "snippets.json");

    public IReadOnlyList<LocalScriptCommand> GetScripts(bool forceRefresh = false)
    {
        if (!forceRefresh && (DateTimeOffset.UtcNow - _lastScriptScanUtc).TotalSeconds < 10)
        {
            return _cachedScripts;
        }

        _lastScriptScanUtc = DateTimeOffset.UtcNow;
        var list = new List<LocalScriptCommand>();
        try
        {
            string dir = ScriptsDirectory;
            if (!Directory.Exists(dir))
            {
                _cachedScripts = list;
                return _cachedScripts;
            }

            foreach (string file in Directory.EnumerateFiles(dir).Take(64))
            {
                string ext = Path.GetExtension(file);
                if (!SupportedScriptExtensions.Contains(ext)) continue;
                try
                {
                    var lines = File.ReadLines(file).Take(16).ToArray();
                    list.Add(ParseScriptMetadata(file, lines));
                }
                catch { }
            }
        }
        catch { }

        _cachedScripts = list;
        return _cachedScripts;
    }

    public static LocalScriptCommand ParseScriptMetadata(string filePath, IEnumerable<string> headerLines)
    {
        string fallbackName = Path.GetFileNameWithoutExtension(filePath);
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        string name = fallbackName;
        string description = $"Run local {ext} script";
        string? arg1 = null;

        foreach (string raw in headerLines)
        {
            string line = raw.Trim();
            if (line.StartsWith('#')) line = line[1..].Trim();
            else if (line.StartsWith("::", StringComparison.Ordinal)) line = line[2..].Trim();
            else if (line.StartsWith("REM ", StringComparison.OrdinalIgnoreCase)) line = line[4..].Trim();
            else continue;

            if (line.StartsWith("@name", StringComparison.OrdinalIgnoreCase))
            {
                string v = line[5..].Trim().TrimStart(':').Trim();
                if (!string.IsNullOrWhiteSpace(v)) name = v;
            }
            else if (line.StartsWith("@description", StringComparison.OrdinalIgnoreCase))
            {
                string v = line[12..].Trim().TrimStart(':').Trim();
                if (!string.IsNullOrWhiteSpace(v)) description = v;
            }
            else if (line.StartsWith("@arg1", StringComparison.OrdinalIgnoreCase))
            {
                string v = line[5..].Trim().TrimStart(':').Trim();
                if (!string.IsNullOrWhiteSpace(v)) arg1 = v;
            }
        }

        return new LocalScriptCommand(name, description, filePath, ext, arg1);
    }

    public (IReadOnlyList<TextSnippetItem> Snippets, IReadOnlyList<QuicklinkItem> Quicklinks) GetSnippetsAndQuicklinks(bool forceRefresh = false)
    {
        if (!forceRefresh && (DateTimeOffset.UtcNow - _lastSnippetScanUtc).TotalSeconds < 10)
        {
            return (_cachedStore.Snippets, _cachedStore.Quicklinks);
        }

        _lastSnippetScanUtc = DateTimeOffset.UtcNow;
        var mergedSnippets = new List<TextSnippetItem>(DefaultSnippets);
        var mergedLinks = new List<QuicklinkItem>(DefaultQuicklinks);

        try
        {
            if (File.Exists(SnippetsFilePath))
            {
                string json = File.ReadAllText(SnippetsFilePath);
                var parsed = JsonSerializer.Deserialize<SnippetsStoreData>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (parsed?.Snippets is { Count: > 0 })
                {
                    foreach (var s in parsed.Snippets.Where(s => !string.IsNullOrWhiteSpace(s.Keyword) && !string.IsNullOrWhiteSpace(s.Template)))
                    {
                        mergedSnippets.RemoveAll(x => x.Keyword.Equals(s.Keyword, StringComparison.OrdinalIgnoreCase));
                        mergedSnippets.Add(s);
                    }
                }
                if (parsed?.Quicklinks is { Count: > 0 })
                {
                    foreach (var q in parsed.Quicklinks.Where(q => !string.IsNullOrWhiteSpace(q.Keyword) && !string.IsNullOrWhiteSpace(q.UrlTemplate)))
                    {
                        mergedLinks.RemoveAll(x => x.Keyword.Equals(q.Keyword, StringComparison.OrdinalIgnoreCase));
                        mergedLinks.Add(q);
                    }
                }
            }
        }
        catch { }

        _cachedStore = new SnippetsStoreData { Snippets = mergedSnippets, Quicklinks = mergedLinks };
        return (_cachedStore.Snippets, _cachedStore.Quicklinks);
    }

    public static string ExpandSnippetTemplate(
        string template,
        string clipboardText,
        string arg = "",
        DateTimeOffset? nowOverride = null,
        Func<string>? guidFactory = null)
    {
        if (string.IsNullOrEmpty(template)) return string.Empty;
        var now = nowOverride ?? DateTimeOffset.Now;
        string expanded = template
            .Replace("{date}", now.ToString("yyyy-MM-dd"), StringComparison.OrdinalIgnoreCase)
            .Replace("{time}", now.ToString("HH:mm"), StringComparison.OrdinalIgnoreCase)
            .Replace("{clipboard}", clipboardText ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("{arg}", arg ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        if (expanded.Contains("{uuid}", StringComparison.OrdinalIgnoreCase))
        {
            string id = guidFactory is not null ? guidFactory() : Guid.NewGuid().ToString("D");
            expanded = expanded.Replace("{uuid}", id, StringComparison.OrdinalIgnoreCase);
        }

        return expanded;
    }

    public static string BuildQuicklinkUrl(string urlTemplate, string arg)
    {
        if (string.IsNullOrWhiteSpace(urlTemplate)) return string.Empty;
        string encoded = Uri.EscapeDataString((arg ?? string.Empty).Trim());
        return urlTemplate.Replace("{arg}", encoded, StringComparison.OrdinalIgnoreCase);
    }

    public static (bool Ok, string Message) ExecuteScript(LocalScriptCommand script, string? arg1 = null)
    {
        if (script is null || !File.Exists(script.FilePath))
        {
            return (false, "Script file not found.");
        }

        try
        {
            ProcessStartInfo psi = script.Extension switch
            {
                ".ps1" => new ProcessStartInfo("powershell.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script.FilePath }
                },
                ".py" => new ProcessStartInfo("python.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    ArgumentList = { script.FilePath }
                },
                _ => new ProcessStartInfo("cmd.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    ArgumentList = { "/c", script.FilePath }
                }
            };

            if (!string.IsNullOrWhiteSpace(arg1))
            {
                psi.ArgumentList.Add(arg1.Trim());
            }

            using var _ = Process.Start(psi);
            return (true, $"Ran {script.Name}");
        }
        catch (Exception ex)
        {
            return (false, $"Script failed: {ex.Message}");
        }
    }
}
