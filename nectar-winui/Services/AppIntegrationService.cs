namespace Nectar.WinUI.Services;

public sealed record DiscordQuickLink(string Name, string Uri);

public sealed record IntegrationHealthItem(string Name, string Prefix, bool Detected, string Detail);

/// <summary>
/// Personal desktop &amp; homelab integrations (Playnite, AdGuard Home, Sunshine, Discord,
/// Tailscale, Brave, Everything, Windows Terminal, VS Code / Antigravity / Codex)
/// with one-shot lazy health detection for Settings — zero background daemons.
/// </summary>
public static class AppIntegrationService
{
    public static string BuildBlueBubblesReplyPayload(string chatGuid, string replyText, bool usePrivateApi = true)
    {
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            chatGuid,
            message = (replyText ?? string.Empty).Trim(),
            method = usePrivateApi ? "private-api" : "apple-script",
            tempGuid = $"nectar-{Guid.NewGuid():N}"
        });
    }

    public static string NormalizeSunshineUrl(string? rawUrl)
    {
        string trimmed = (rawUrl ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return "https://localhost:47990";
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "https://" + trimmed;
        }
        return Uri.TryCreate(trimmed, UriKind.Absolute, out _) ? trimmed : "https://localhost:47990";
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

    public static string BuildAgentHookSnippet()
    {
        return """
        {
          "hooks": {
            "Stop": [
              {
                "hooks": [
                  {
                    "type": "command",
                    "command": "powershell -NoProfile -Command \"$p=New-Object System.IO.Pipes.NamedPipeClientStream('.','Nectar.AgentHook.v1','Out');$p.Connect(300);$w=New-Object System.IO.StreamWriter($p);$w.WriteLine('{\\\"agent\\\":\\\"Codex / Claude\\\",\\\"status\\\":\\\"done\\\",\\\"title\\\":\\\"Task Complete\\\",\\\"detail\\\":\\\"Ready for review\\\"}');$w.Flush();$p.Dispose()\""
                  }
                ]
              }
            ]
          }
        }
        """;
    }

    public static IReadOnlyList<IntegrationHealthItem> DetectInstalledIntegrations(
        string? customPlaynitePath = null,
        string? adGuardUrl = null,
        string? sunshineUrl = null)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        bool hasPlaynite = PlayniteService.IsDetected(customPlaynitePath);
        bool hasAdGuard = !string.IsNullOrEmpty(AdGuardHomeService.NormalizeBaseUrl(adGuardUrl));
        bool hasSunshine = Directory.Exists(Path.Combine(programFiles, "Sunshine")) ||
                           !string.IsNullOrWhiteSpace(sunshineUrl);
        bool hasDiscord = Directory.Exists(Path.Combine(localAppData, "Discord")) ||
                          Directory.Exists(Path.Combine(appData, "discord"));
        bool hasTailscale = IsExeOnPath("tailscale.exe") ||
                            File.Exists(Path.Combine(programFiles, "Tailscale", "tailscale.exe"));
        bool hasEverything = IsExeOnPath("es.exe") ||
                             File.Exists(Path.Combine(programFiles, "Everything", "es.exe"));
        bool hasTerminal = TerminalProfileService.LoadLocalProfiles(maxResults: 1).Count > 0 || IsExeOnPath("wt.exe");
        bool hasVsCode = WorkspaceJumpService.LoadVsCodeWorkspaces().Count > 0 || IsExeOnPath("code.cmd");
        bool hasBookmarks = BrowserBookmarkService.LoadAllLocalBookmarks().Count > 0;

        return
        [
            new("Playnite Library", "game", hasPlaynite, hasPlaynite ? "Library ready" : "Not detected"),
            new("AdGuard Home", "adguard / dns", hasAdGuard, hasAdGuard ? AdGuardHomeService.NormalizeBaseUrl(adGuardUrl) : "Set URL below"),
            new("Sunshine Stream", "sunshine", hasSunshine, NormalizeSunshineUrl(sunshineUrl)),
            new("Discord Channels", "dc", hasDiscord, hasDiscord ? "discord:// ready" : "Not detected"),
            new("Tailscale Mesh", "ts", hasTailscale, hasTailscale ? "CLI ready" : "Not detected"),
            new("Brave / Browser Bookmarks", "bm", hasBookmarks, hasBookmarks ? "Bookmarks ready" : "No bookmarks"),
            new("Everything IPC", "f", hasEverything, hasEverything ? "es.exe detected" : "Install es.exe"),
            new("Windows Terminal", "wt", hasTerminal, hasTerminal ? "Profiles ready" : "Not detected"),
            new("VS Code / GitHub Repos", "code / repo", hasVsCode, hasVsCode ? "Workspaces ready" : "Not detected")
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
