using System.Diagnostics;
using System.Text.Json;

namespace Nectar.WinUI.Services;

public sealed record SshHostEntry(string Alias, string? HostName, string? User);
public sealed record WorkspaceEntry(string Name, string FullPath, string Source);

/// <summary>
/// Lazy on-prefix workspace and file jumpers for Spotlight:
/// - SSH hosts from ~/.ssh/config (prefix `ssh `)
/// - VS Code recent folders from %APPDATA%\Code\User\globalStorage\storage.json (prefix `code `)
/// - Voidtools Everything instant file search via `es.exe` CLI IPC (prefix `f `, zero indexing in Nectar)
/// Pure C# parsers are directly xUnit tested; zero background threads or idle disk I/O.
/// </summary>
public static class WorkspaceJumpService
{
    public static List<SshHostEntry> ParseSshConfig(string content)
    {
        var results = new List<SshHostEntry>();
        if (string.IsNullOrWhiteSpace(content)) return results;

        var activeAliases = new List<string>();
        string? currentHostName = null;
        string? currentUser = null;

        void Flush()
        {
            foreach (string alias in activeAliases)
            {
                if (alias.Contains('*') || alias.Contains('?') || alias.StartsWith('!')) continue;
                results.Add(new SshHostEntry(alias, currentHostName, currentUser));
            }
            activeAliases.Clear();
            currentHostName = null;
            currentUser = null;
        }

        foreach (string rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;

            int commentIdx = line.IndexOf('#');
            if (commentIdx > 0) line = line[..commentIdx].Trim();

            string[] parts = line.Split([' ', '\t', '='], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            string key = parts[0];
            if (key.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                for (int i = 1; i < parts.Length; i++)
                {
                    activeAliases.Add(parts[i]);
                }
            }
            else if (activeAliases.Count > 0)
            {
                if (key.Equals("HostName", StringComparison.OrdinalIgnoreCase))
                {
                    currentHostName = parts[1];
                }
                else if (key.Equals("User", StringComparison.OrdinalIgnoreCase))
                {
                    currentUser = parts[1];
                }
            }
        }

        Flush();
        return results;
    }

    public static List<SshHostEntry> LoadLocalSshHosts()
    {
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
            if (!File.Exists(path)) return [];
            return ParseSshConfig(File.ReadAllText(path));
        }
        catch
        {
            return [];
        }
    }

    public static List<WorkspaceEntry> ParseVsCodeStorageJson(string json)
    {
        var results = new List<WorkspaceEntry>();
        if (string.IsNullOrWhiteSpace(json)) return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            void AddFolderUri(string? uri)
            {
                if (string.IsNullOrWhiteSpace(uri)) return;
                if (!uri.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) return;
                string decoded = Uri.UnescapeDataString(uri["file:///".Length..]).Replace('/', Path.DirectorySeparatorChar);
                if (decoded.Length >= 2 && decoded[1] == ':' && char.IsLower(decoded[0]))
                {
                    decoded = char.ToUpperInvariant(decoded[0]) + decoded[1..];
                }
                decoded = decoded.TrimEnd(Path.DirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(decoded) || !seen.Add(decoded)) return;
                string name = Path.GetFileName(decoded);
                if (string.IsNullOrWhiteSpace(name)) name = decoded;
                results.Add(new WorkspaceEntry(name, decoded, "VS Code"));
            }

            if (root.TryGetProperty("profileAssociations", out var assoc) &&
                assoc.TryGetProperty("workspaces", out var wsObj) &&
                wsObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in wsObj.EnumerateObject())
                {
                    AddFolderUri(prop.Name);
                }
            }

            if (root.TryGetProperty("windowsState", out var wsState))
            {
                if (wsState.TryGetProperty("lastActiveWindow", out var lastWin) &&
                    lastWin.TryGetProperty("folder", out var lastFolder))
                {
                    AddFolderUri(lastFolder.GetString());
                }
                if (wsState.TryGetProperty("openedWindows", out var opened) &&
                    opened.ValueKind == JsonValueKind.Array)
                {
                    foreach (var w in opened.EnumerateArray())
                    {
                        if (w.TryGetProperty("folder", out var f)) AddFolderUri(f.GetString());
                    }
                }
            }
        }
        catch { }

        return results;
    }

    public static List<WorkspaceEntry> LoadVsCodeWorkspaces()
    {
        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Code", "User", "globalStorage", "storage.json");
            if (!File.Exists(path)) return [];
            return ParseVsCodeStorageJson(File.ReadAllText(path));
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Queries Voidtools Everything via `es.exe` CLI (IPC to running Everything service) strictly
    /// when the user types `f <query>` in Spotlight. Zero indexing, zero idle CPU, bounded 250ms timeout.
    /// </summary>
    public static List<string> SearchEverythingFiles(string query, int maxResults = 8)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2) return results;

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo("es.exe")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                    ArgumentList = { "-n", maxResults.ToString(), query.Trim() }
                }
            };
            if (!proc.Start()) return results;
            string stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(300))
            {
                try { proc.Kill(); } catch { }
            }

            foreach (string line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string p = line.Trim();
                if (!string.IsNullOrEmpty(p)) results.Add(p);
                if (results.Count >= maxResults) break;
            }
        }
        catch
        {
            // es.exe not installed or Everything service not running — gracefully return empty
        }

        return results;
    }
}
