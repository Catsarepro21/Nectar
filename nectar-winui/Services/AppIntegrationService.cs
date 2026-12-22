namespace Nectar.WinUI.Services;

public sealed record DiscordQuickLink(string Name, string Uri);

public sealed record IntegrationHealthItem(string Name, string Prefix, bool Detected, string Detail);

/// <summary>
/// Native desktop URI deep-links (Spotify, Discord), Claude/Codex Agent Hook JSON generator,
/// and one-shot lazy integration detection for Settings — zero background daemons.
/// </summary>
public static class AppIntegrationService
{
    public static string BuildSpotifySearchUri(string? query)
    {
        string q = (query ?? string.Empty).Trim();
        return string.IsNullOrEmpty(q)
            ? "spotify:"
            : $"spotify:search:{Uri.EscapeDataString(q)}";
    }

    public static IReadOnlyList<DiscordQuickLink> ParseDiscordQuickLinks(IEnumerable<string>? lines)
    {
        var list = new List<DiscordQuickLink>();
        if (lines is null) return list;

        foreach (string raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string line = raw.Trim();
            int sep = line.IndexOf('|');
            if (sep <= 0 || sep >= line.Length - 1) continue;

            string name = line[..sep].Trim();
            string uri = line[(sep + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(uri)) continue;

            if (uri.StartsWith("https://discord.com/", StringComparison.OrdinalIgnoreCase))
            {
                uri = "discord://-/" + uri["https://discord.com/".Length..].TrimStart('/');
            }

            if (uri.StartsWith("discord://", StringComparison.OrdinalIgnoreCase) ||
                uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new DiscordQuickLink(name, uri));
            }
        }

        return list;
    }

    public static string BuildClaudeCodeHookSnippet()
    {
        return """
        {
          "hooks": {
            "Stop": [
              {
                "hooks": [
                  {
                    "type": "command",
                    "command": "powershell -NoProfile -Command \"$p=New-Object System.IO.Pipes.NamedPipeClientStream('.','Nectar.AgentHook.v1','Out');$p.Connect(300);$w=New-Object System.IO.StreamWriter($p);$w.WriteLine('{\\\"agent\\\":\\\"Claude Code\\\",\\\"status\\\":\\\"done\\\",\\\"title\\\":\\\"Task Complete\\\",\\\"detail\\\":\\\"Ready for review\\\"}');$w.Flush();$p.Dispose()\""
                  }
                ]
              }
            ]
          }
        }
        """;
    }

    public static IReadOnlyList<IntegrationHealthItem> DetectInstalledIntegrations(string? customObsidianVault = null)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        bool hasEverything = IsExeOnPath("es.exe") || File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Everything", "es.exe"));
        bool hasTailscale = IsExeOnPath("tailscale.exe") ||
                            File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe"));
        bool hasTerminal = TerminalProfileService.LoadLocalProfiles(maxResults: 1).Count > 0 || IsExeOnPath("wt.exe");
        bool hasVsCode = WorkspaceJumpService.LoadVsCodeWorkspaces().Count > 0 || IsExeOnPath("code.cmd");
        var vaults = ObsidianService.DiscoverVaults(customObsidianVault);
        bool hasSpotify = Directory.Exists(Path.Combine(appData, "Spotify")) ||
                          Directory.Exists(Path.Combine(localAppData, "Microsoft", "WindowsApps"));
        bool hasDiscord = Directory.Exists(Path.Combine(localAppData, "Discord")) ||
                          Directory.Exists(Path.Combine(appData, "discord"));
        bool hasBookmarks = BrowserBookmarkService.LoadAllLocalBookmarks().Count > 0;

        return
        [
            new("Obsidian Vaults", "obs", vaults.Count > 0, vaults.Count > 0 ? $"{vaults.Count} vault(s)" : "Not found"),
            new("Spotify Desktop", "sp", hasSpotify, hasSpotify ? "spotify: URI ready" : "Not detected"),
            new("Discord Channels", "dc", hasDiscord, hasDiscord ? "discord:// ready" : "Not detected"),
            new("Everything IPC", "f", hasEverything, hasEverything ? "es.exe detected" : "Install es.exe"),
            new("Tailscale Mesh", "ts", hasTailscale, hasTailscale ? "CLI ready" : "Not detected"),
            new("Windows Terminal", "wt", hasTerminal, hasTerminal ? "Profiles ready" : "Not detected"),
            new("VS Code Workspaces", "code", hasVsCode, hasVsCode ? "Workspaces ready" : "Not detected"),
            new("Browser Bookmarks", "bm", hasBookmarks, hasBookmarks ? "Chrome/Edge/Brave" : "No bookmarks")
        ];
    }

    private static bool IsExeOnPath(string exeName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return false;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(dir.Trim(), exeName))) return true;
            }
            catch { }
        }
        return false;
    }
}
