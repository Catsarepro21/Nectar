using System.Text.RegularExpressions;

namespace Nectar.WinUI.Services;

public sealed record PinnedAppIdentity(
    string Key,
    string Title,
    string ExeName,
    string? Arguments = null,
    string? ShortcutAumid = null,
    string? CustomIconPath = null);

public sealed record RunningWindowIdentity(
    IntPtr Hwnd,
    string Title,
    string ExeKey,
    string? ExePath = null,
    string? WindowAumid = null,
    string? RelaunchCommand = null,
    string? RelaunchIconResource = null);

public sealed record DockPinMatchResult(
    Dictionary<string, List<RunningWindowIdentity>> MatchedByPinKey,
    List<RunningWindowIdentity> UnmatchedWindows);

/// <summary>
/// Platform-neutral Windows 11 browser-profile and PWA window matcher for DockService.
/// Uses PKEY_AppUserModel_ID, PKEY_AppUserModel_RelaunchCommand, and shortcut arguments
/// so simultaneous Brave, Chrome, and Edge profiles and installed PWAs remain distinct
/// and the first pinned browser profile never greedily consumes unrelated windows.
/// </summary>
public static partial class DockProfileMatcher
{
    private static readonly HashSet<string> ChromiumBrowsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "brave", "chrome", "msedge", "vivaldi", "chromium", "opera"
    };

    [GeneratedRegex(@"--profile-directory=(?:""([^""]+)""|([^\s""]+))", RegexOptions.IgnoreCase)]
    private static partial Regex ProfileDirectoryRegex();

    [GeneratedRegex(@"--app-id=(?:""([^""]+)""|([^\s""]+))", RegexOptions.IgnoreCase)]
    private static partial Regex AppIdRegex();

    [GeneratedRegex(@"--app=(?:""([^""]+)""|([^\s""]+))", RegexOptions.IgnoreCase)]
    private static partial Regex AppUrlRegex();

    [GeneratedRegex(@"_crx_([a-z0-9]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CrxAumidRegex();

    public static string NormalizeBrowserExe(string? value)
    {
        string key = (value ?? "").Trim().ToLowerInvariant();
        if (key.EndsWith(".exe", StringComparison.Ordinal)) key = key[..^4];
        return key.EndsWith("_proxy", StringComparison.Ordinal) && ChromiumBrowsers.Contains(key[..^6])
            ? key[..^6] : key;
    }

    public static bool IsChromiumBrowserExe(string? exeKey) =>
        ChromiumBrowsers.Contains(NormalizeBrowserExe(exeKey));

    public static string? ExtractProfileDirectory(string? argsOrCommand)
    {
        if (string.IsNullOrWhiteSpace(argsOrCommand)) return null;
        var m = ProfileDirectoryRegex().Match(argsOrCommand);
        if (!m.Success) return null;
        string raw = !string.IsNullOrEmpty(m.Groups[1].Value) ? m.Groups[1].Value : m.Groups[2].Value;
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    public static string? ExtractProfileFromAumid(string? aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return null;
        string trimmed = aumid.Trim();
        // Chromium AUMIDs follow "<BaseAppId>[.UserData].<ProfileName>" (e.g. Brave.UserData.Profile1, Chrome.Profile2)
        // Exclude PWA/crx AUMIDs from profile extraction unless a trailing profile segment is present
        string[] parts = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        string last = parts[^1];
        if (last.StartsWith("_crx_", StringComparison.OrdinalIgnoreCase)) return null;
        if (last.Equals("UserData", StringComparison.OrdinalIgnoreCase)) return null;
        if (last.Equals("Default", StringComparison.OrdinalIgnoreCase)
            || last.StartsWith("Profile", StringComparison.OrdinalIgnoreCase)
            || last.StartsWith("Guest", StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeProfileToken(last);
        }
        return null;
    }

    public static string? ExtractWebAppId(string? argsOrCommand, string? aumid = null)
    {
        if (!string.IsNullOrWhiteSpace(argsOrCommand))
        {
            var appIdMatch = AppIdRegex().Match(argsOrCommand);
            if (appIdMatch.Success)
            {
                string val = !string.IsNullOrEmpty(appIdMatch.Groups[1].Value)
                    ? appIdMatch.Groups[1].Value
                    : appIdMatch.Groups[2].Value;
                if (!string.IsNullOrWhiteSpace(val)) return val.Trim().ToLowerInvariant();
            }

            var appUrlMatch = AppUrlRegex().Match(argsOrCommand);
            if (appUrlMatch.Success)
            {
                string val = !string.IsNullOrEmpty(appUrlMatch.Groups[1].Value)
                    ? appUrlMatch.Groups[1].Value
                    : appUrlMatch.Groups[2].Value;
                if (!string.IsNullOrWhiteSpace(val)) return $"url:{val.Trim().ToLowerInvariant()}";
            }
        }

        if (!string.IsNullOrWhiteSpace(aumid))
        {
            var crx = CrxAumidRegex().Match(aumid);
            if (crx.Success && !string.IsNullOrWhiteSpace(crx.Groups[1].Value))
            {
                return crx.Groups[1].Value.Trim().ToLowerInvariant();
            }
        }

        return null;
    }

    public static string NormalizeProfileToken(string profile)
    {
        // Normalize "Profile 1" and "Profile1" to the same comparable token "profile1"
        var chars = profile.Trim().ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray();
        return new string(chars);
    }

    public static DockPinMatchResult MatchWindowsToPins(
        IReadOnlyList<PinnedAppIdentity> pins,
        IReadOnlyList<RunningWindowIdentity> runningWindows)
    {
        var matched = new Dictionary<string, List<RunningWindowIdentity>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pin in pins)
        {
            matched[pin.Key] = [];
        }

        var consumed = new HashSet<IntPtr>();

        // Precompute normalized metadata for pins and windows
        var pinMeta = pins.Select(p =>
        {
            p = p with { ExeName = NormalizeBrowserExe(p.ExeName) };
            string? appId = ExtractWebAppId(p.Arguments, p.ShortcutAumid);
            string? rawProfile = ExtractProfileDirectory(p.Arguments) ?? ExtractProfileFromAumid(p.ShortcutAumid);
            string? normProfile = rawProfile is not null ? NormalizeProfileToken(rawProfile) : null;
            bool isBrowser = IsChromiumBrowserExe(p.ExeName);
            return (Pin: p, AppId: appId, NormProfile: normProfile, IsBrowser: isBrowser);
        }).ToList();

        var winMeta = runningWindows.Select(w =>
        {
            w = w with { ExeKey = NormalizeBrowserExe(w.ExeKey) };
            string? appId = ExtractWebAppId(w.RelaunchCommand, w.WindowAumid);
            string? rawProfile = ExtractProfileDirectory(w.RelaunchCommand) ?? ExtractProfileFromAumid(w.WindowAumid);
            string? normProfile = rawProfile is not null ? NormalizeProfileToken(rawProfile) : null;
            bool isBrowser = IsChromiumBrowserExe(w.ExeKey);
            return (Win: w, AppId: appId, NormProfile: normProfile, IsBrowser: isBrowser);
        }).ToList();

        // Pass 1: Exact Window AUMID == Shortcut AUMID
        foreach (var pm in pinMeta)
        {
            if (string.IsNullOrWhiteSpace(pm.Pin.ShortcutAumid)) continue;
            foreach (var wm in winMeta)
            {
                if (consumed.Contains(wm.Win.Hwnd)) continue;
                if (!string.IsNullOrWhiteSpace(wm.Win.WindowAumid)
                    && string.Equals(wm.Win.WindowAumid.Trim(), pm.Pin.ShortcutAumid.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    matched[pm.Pin.Key].Add(wm.Win);
                    consumed.Add(wm.Win.Hwnd);
                }
            }
        }

        // Pass 2: Explicit PWA / Web App ID match (same browser exe + same app-id)
        foreach (var pm in pinMeta)
        {
            if (string.IsNullOrWhiteSpace(pm.AppId)) continue;
            foreach (var wm in winMeta)
            {
                if (consumed.Contains(wm.Win.Hwnd)) continue;
                if (string.Equals(wm.Win.ExeKey, pm.Pin.ExeName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(wm.AppId, pm.AppId, StringComparison.OrdinalIgnoreCase)
                    && (pm.NormProfile is null || wm.NormProfile is null || pm.NormProfile == wm.NormProfile))
                {
                    matched[pm.Pin.Key].Add(wm.Win);
                    consumed.Add(wm.Win.Hwnd);
                }
            }
        }

        // Pass 3: Explicit Browser Profile match (same browser exe + same normalized profile, never matching PWAs)
        foreach (var pm in pinMeta)
        {
            if (!pm.IsBrowser || !string.IsNullOrWhiteSpace(pm.AppId) || string.IsNullOrWhiteSpace(pm.NormProfile)) continue;
            foreach (var wm in winMeta)
            {
                if (consumed.Contains(wm.Win.Hwnd)) continue;
                if (!string.IsNullOrWhiteSpace(wm.AppId)) continue; // PWAs must never collapse into browser profile pins
                if (string.Equals(wm.Win.ExeKey, pm.Pin.ExeName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(wm.NormProfile, pm.NormProfile, StringComparison.OrdinalIgnoreCase))
                {
                    matched[pm.Pin.Key].Add(wm.Win);
                    consumed.Add(wm.Win.Hwnd);
                }
            }
        }

        // Count how many pins exist per browser exe so we never guess a profile when multiple pins exist
        var browserPinCounts = pinMeta
            .Where(pm => pm.IsBrowser && string.IsNullOrWhiteSpace(pm.AppId))
            .GroupBy(pm => pm.Pin.ExeName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        // Pass 4: Safe fallback for non-browsers and unambiguous default/unprofiled browser pins
        foreach (var pm in pinMeta)
        {
            if (!string.IsNullOrWhiteSpace(pm.AppId)) continue; // PWA pins never match non-PWA windows

            foreach (var wm in winMeta)
            {
                if (consumed.Contains(wm.Win.Hwnd)) continue;
                if (!string.IsNullOrWhiteSpace(wm.AppId)) continue; // Unmatched PWAs stay separate unpinned items

                if (pm.IsBrowser)
                {
                    if (!string.Equals(wm.Win.ExeKey, pm.Pin.ExeName, StringComparison.OrdinalIgnoreCase)) continue;

                    // If the window has an explicit profile that didn't match any pin in Pass 3, do NOT assign it to another profile pin
                    if (!string.IsNullOrWhiteSpace(wm.NormProfile)) continue;

                    // Only allow bare-exe fallback if this pin is explicitly unprofiled/default
                    bool pinIsDefaultOrUnprofiled = string.IsNullOrWhiteSpace(pm.NormProfile)
                        || string.Equals(pm.NormProfile, "default", StringComparison.OrdinalIgnoreCase);
                    if (!pinIsDefaultOrUnprofiled) continue;

                    // If there are multiple profile pins for this browser and this pin has no explicit profile/default marker
                    // while another pin is explicitly "default", skip guessing
                    bool multiplePins = browserPinCounts.TryGetValue(pm.Pin.ExeName, out int cnt) && cnt > 1;
                    if (multiplePins && string.IsNullOrWhiteSpace(pm.NormProfile))
                    {
                        bool hasExplicitDefaultPin = pinMeta.Any(other =>
                            string.Equals(other.Pin.ExeName, pm.Pin.ExeName, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(other.NormProfile, "default", StringComparison.OrdinalIgnoreCase));
                        if (hasExplicitDefaultPin) continue;
                    }

                    matched[pm.Pin.Key].Add(wm.Win);
                    consumed.Add(wm.Win.Hwnd);
                }
                else
                {
                    bool exeMatch = string.Equals(wm.Win.ExeKey, pm.Pin.ExeName, StringComparison.OrdinalIgnoreCase);
                    if (!exeMatch && !string.IsNullOrWhiteSpace(wm.Win.ExePath) && !string.IsNullOrWhiteSpace(pm.Pin.CustomIconPath))
                    {
                        try
                        {
                            exeMatch = string.Equals(
                                Path.GetFullPath(wm.Win.ExePath),
                                Path.GetFullPath(pm.Pin.CustomIconPath),
                                StringComparison.OrdinalIgnoreCase);
                        }
                        catch { }
                    }

                    if (exeMatch)
                    {
                        matched[pm.Pin.Key].Add(wm.Win);
                        consumed.Add(wm.Win.Hwnd);
                    }
                }
            }
        }

        var unmatched = runningWindows.Where(w => !consumed.Contains(w.Hwnd)).ToList();
        return new DockPinMatchResult(matched, unmatched);
    }

    /// <summary>
    /// Resolves the preferred icon source for a dock item so custom browser profile .ico files
    /// are never overwritten by the generic browser executable icon when running.
    /// </summary>
    public static string? ResolvePreferredIconSource(
        string? pinCustomIconPath,
        string? windowRelaunchIconResource,
        string? executablePath,
        string? launchTarget)
    {
        if (!string.IsNullOrWhiteSpace(pinCustomIconPath))
        {
            return pinCustomIconPath;
        }
        if (!string.IsNullOrWhiteSpace(windowRelaunchIconResource))
        {
            string cleaned = windowRelaunchIconResource.Trim();
            int comma = cleaned.LastIndexOf(',');
            string pathPart = comma > 0 ? cleaned[..comma].Trim() : cleaned;
            if (!string.IsNullOrWhiteSpace(pathPart)) return pathPart;
        }
        if (!string.IsNullOrWhiteSpace(executablePath)) return executablePath;
        return launchTarget;
    }
}
