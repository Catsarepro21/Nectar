namespace Nectar.WinUI.Services;

/// <summary>
/// Pure SMTC media source blacklist and noisy background browser session filter.
/// </summary>
public static class MediaSourceFilter
{
    private static readonly string[] BrowserSourceTokens =
    [
        "chrome", "msedge", "edge", "brave", "firefox", "opera", "vivaldi", "arc"
    ];

    public static bool IsBrowserSource(string? sourceAppId)
    {
        if (string.IsNullOrWhiteSpace(sourceAppId)) return false;
        foreach (string token in BrowserSourceTokens)
        {
            if (sourceAppId.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns true if an SMTC source should be ignored because it matches the user's
    /// blacklist OR is a noisy/muted/empty-title idle background browser session.
    /// </summary>
    public static bool ShouldIgnoreSource(
        string? sourceAppId,
        IEnumerable<string> blockedApps,
        bool isPlaying = true,
        string? title = null,
        bool ignoreMutedOrIdleBrowsers = true,
        bool isMutedSession = false)
    {
        if (!string.IsNullOrWhiteSpace(sourceAppId))
        {
            foreach (string pattern in blockedApps)
            {
                if (!string.IsNullOrWhiteSpace(pattern) &&
                    sourceAppId.Contains(pattern.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (ignoreMutedOrIdleBrowsers && IsBrowserSource(sourceAppId))
        {
            if (isMutedSession) return true;
            if (!isPlaying && string.IsNullOrWhiteSpace(title)) return true;
        }

        return false;
    }
}
