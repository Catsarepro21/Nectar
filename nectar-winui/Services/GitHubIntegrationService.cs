using System.Text.RegularExpressions;

namespace Nectar.WinUI.Services;

public sealed record LocalGitHubRepo(
    string Owner,
    string Repo,
    string LocalPath,
    string WebUrl)
{
    public string FullName => $"{Owner}/{Repo}";
    public string PullsUrl => $"{WebUrl}/pulls";
    public string ActionsUrl => $"{WebUrl}/actions";
    public string IssuesUrl => $"{WebUrl}/issues";
}

/// <summary>
/// Lazily discovers GitHub repositories from local VS Code recent workspaces (and common
/// dev folders) by reading .git/config — zero API tokens, zero daemons, 0 B/s idle disk I/O.
/// </summary>
public static partial class GitHubIntegrationService
{
    [GeneratedRegex(@"github\.com[:/](?<owner>[A-Za-z0-9_.-]+)/(?<repo>[A-Za-z0-9_.-]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GitHubRemoteRegex();

    public static bool TryParseGitHubRemoteUrl(string? remoteUrl, out string owner, out string repo, out string webUrl)
    {
        owner = string.Empty;
        repo = string.Empty;
        webUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(remoteUrl)) return false;

        var m = GitHubRemoteRegex().Match(remoteUrl.Trim());
        if (!m.Success) return false;

        owner = m.Groups["owner"].Value;
        repo = m.Groups["repo"].Value;
        webUrl = $"https://github.com/{owner}/{repo}";
        return true;
    }

    public static bool TryParseGitConfig(string gitConfigText, out string owner, out string repo, out string webUrl)
    {
        owner = string.Empty;
        repo = string.Empty;
        webUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(gitConfigText)) return false;

        bool inOrigin = false;
        string? fallbackUrl = null;

        foreach (string rawLine in gitConfigText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.StartsWith('['))
            {
                inOrigin = line.Equals("[remote \"origin\"]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (line.StartsWith("url", StringComparison.OrdinalIgnoreCase))
            {
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string url = line[(eq + 1)..].Trim();
                if (inOrigin && TryParseGitHubRemoteUrl(url, out owner, out repo, out webUrl))
                {
                    return true;
                }
                fallbackUrl ??= url;
            }
        }

        return fallbackUrl is not null && TryParseGitHubRemoteUrl(fallbackUrl, out owner, out repo, out webUrl);
    }

    public static IReadOnlyList<LocalGitHubRepo> DiscoverLocalRepos(string? query = null, int maxResults = 8)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ws in WorkspaceJumpService.LoadVsCodeWorkspaces())
        {
            if (!string.IsNullOrWhiteSpace(ws.FullPath))
                candidates.Add(ws.FullPath);
        }

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (string rootName in new[] { "source\\repos", "Projects", "dev", "GitHub" })
        {
            string dir = Path.Combine(profile, rootName);
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (string sub in Directory.EnumerateDirectories(dir).Take(40))
                {
                    candidates.Add(sub);
                }
            }
            catch { }
        }

        var repos = new List<LocalGitHubRepo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string path in candidates)
        {
            string cfgPath = Path.Combine(path, ".git", "config");
            if (!File.Exists(cfgPath)) continue;
            try
            {
                string content = File.ReadAllText(cfgPath);
                if (TryParseGitConfig(content, out string owner, out string repo, out string webUrl))
                {
                    string key = $"{owner}/{repo}";
                    if (seen.Add(key))
                    {
                        repos.Add(new LocalGitHubRepo(owner, repo, path, webUrl));
                    }
                }
            }
            catch { }
        }

        string q = (query ?? string.Empty).Trim();
        return repos
            .Where(r => string.IsNullOrEmpty(q) ||
                        r.FullName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        r.LocalPath.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Repo.StartsWith(q, StringComparison.OrdinalIgnoreCase))
            .ThenBy(r => r.Repo, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();
    }
}
