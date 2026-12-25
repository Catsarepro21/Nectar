using System.Text.Json;

namespace Nectar.WinUI.Services;

public sealed record LocalFileEntry(
    string FullPath,
    string FileName,
    string ParentFolderName,
    DateTime LastWriteUtc);

public sealed class FrecencyEntry
{
    public int LaunchCount { get; set; }
    public DateTimeOffset LastLaunchedUtc { get; set; }
}

/// <summary>
/// Tracks per-item launch frequency + recency (frecency) for Windows Key Search
/// so daily apps, settings, and files automatically rank #1 after 1-2 keystrokes.
/// Pure C# with JSON persistence helpers; 100% unit-testable.
/// </summary>
public sealed class WindowsSearchFrecency
{
    private const int MaxTrackedEntries = 160;
    private readonly Dictionary<string, FrecencyEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _entries.Count;

    public void RecordLaunch(string itemId, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;

        if (_entries.TryGetValue(itemId, out var existing))
        {
            existing.LaunchCount = Math.Min(existing.LaunchCount + 1, 10_000);
            existing.LastLaunchedUtc = nowUtc;
        }
        else
        {
            _entries[itemId] = new FrecencyEntry
            {
                LaunchCount = 1,
                LastLaunchedUtc = nowUtc
            };
        }

        if (_entries.Count > MaxTrackedEntries)
        {
            string? oldestKey = _entries
                .OrderBy(kv => GetBoost(kv.Key, nowUtc))
                .Select(kv => kv.Key)
                .FirstOrDefault();
            if (oldestKey is not null)
            {
                _entries.Remove(oldestKey);
            }
        }
    }

    public int GetBoost(string itemId, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(itemId) || !_entries.TryGetValue(itemId, out var entry))
        {
            return 0;
        }

        double hoursAgo = Math.Max(0.0, (nowUtc - entry.LastLaunchedUtc).TotalHours);
        double recencyMultiplier = hoursAgo switch
        {
            <= 4 => 2.2,
            <= 24 => 1.6,
            <= 168 => 1.15,
            <= 720 => 0.75,
            _ => 0.4
        };

        // Bounded boost (max +220) so exact title matches still win over weak fuzzy matches
        double raw = (Math.Log2(entry.LaunchCount + 1) * 48.0) * recencyMultiplier;
        return (int)Math.Clamp(Math.Round(raw), 1, 220);
    }

    public IReadOnlyList<string> GetTopItemIds(DateTimeOffset nowUtc, int limit = 6)
    {
        if (limit <= 0 || _entries.Count == 0) return Array.Empty<string>();
        return _entries.Keys
            .OrderByDescending(id => GetBoost(id, nowUtc))
            .ThenByDescending(id => _entries[id].LastLaunchedUtc)
            .Take(limit)
            .ToList();
    }

    public string SerializeJson()
    {
        return JsonSerializer.Serialize(_entries, new JsonSerializerOptions { WriteIndented = false });
    }

    public void LoadFromJson(string? json)
    {
        _entries.Clear();
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, FrecencyEntry>>(json);
            if (parsed is null) return;
            foreach (var kv in parsed.Take(MaxTrackedEntries))
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null && kv.Value.LaunchCount > 0)
                {
                    _entries[kv.Key] = kv.Value;
                }
            }
        }
        catch
        {
            // Ignore malformed cache file and start clean
        }
    }
}

/// <summary>
/// Pure-C# Enhanced Windows Key Search engine:
/// - Curated 45+ Windows 11 Settings (ms-settings:) & System Admin tools (zero Bing clutter)
/// - Direct local path, %ENV% variable, UNC share, and URL launcher (built-in Win+R)
/// - Fast bounded user-folder file indexer & prefix-free local file matcher
/// - Frecency-boosted unified ranking for empty-state & live typing
/// </summary>
public static class WindowsSearchEngine
{
    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", ".idea", "node_modules", "bin", "obj", "packages",
        "__pycache__", ".venv", "venv", "dist", "build", "target", "$RECYCLE.BIN",
        "System Volume Information", "AppData"
    };

    private static readonly HashSet<string> IgnoredFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp", ".bak", ".ini", ".db", ".lock", ".log", ".cache", ".part", ".crdownload"
    };

    public static IReadOnlyList<PaletteItem> BuildWindowsSettingsCatalog()
    {
        return
        [
            // Core Windows 11 Settings (ms-settings:)
            new("winset:settings", "Windows Settings", "Open Windows 11 Settings home", "\uE713", PaletteItemKind.Action, "Settings", "uri:ms-settings:"),
            new("winset:wifi", "Wi-Fi Settings", "Wireless networks, saved hotspots & adapter properties", "\uE701", PaletteItemKind.Action, "Settings", "uri:ms-settings:network-wifi"),
            new("winset:ethernet", "Ethernet & Network Settings", "Wired LAN, IPv4/DNS & network status", "\uE839", PaletteItemKind.Action, "Settings", "uri:ms-settings:network-ethernet"),
            new("winset:vpn", "VPN Settings", "Manage Windows VPN connections & profiles", "\uE705", PaletteItemKind.Action, "Settings", "uri:ms-settings:network-vpn"),
            new("winset:proxy", "Proxy Settings", "System HTTP/SOCKS proxy configuration", "\uE774", PaletteItemKind.Action, "Settings", "uri:ms-settings:network-proxy"),
            new("winset:bluetooth", "Bluetooth & Devices", "Pair headphones, controllers, mice & keyboards", "\uE702", PaletteItemKind.Action, "Settings", "uri:ms-settings:bluetooth"),
            new("winset:printers", "Printers & Scanners", "Add or troubleshoot local and network printers", "\uE749", PaletteItemKind.Action, "Settings", "uri:ms-settings:printers"),
            new("winset:display", "Display Settings", "Resolution, refresh rate, HDR, scaling & multi-monitor layout", "\uE7F4", PaletteItemKind.Action, "Settings", "uri:ms-settings:display"),
            new("winset:nightlight", "Night Light Settings", "Blue-light warmth schedule & strength", "\uE708", PaletteItemKind.Action, "Settings", "uri:ms-settings:nightlight"),
            new("winset:sound", "Sound & Volume Mixer Settings", "Output devices, input mics & spatial audio", "\uE767", PaletteItemKind.Action, "Settings", "uri:ms-settings:sound"),
            new("winset:notifications", "Notifications & Do Not Disturb", "App notification permissions & focus schedule", "\uEA8F", PaletteItemKind.Action, "Settings", "uri:ms-settings:notifications"),
            new("winset:power", "Power & Battery Settings", "Sleep timeout, screen-off timer & power mode", "\uE83F", PaletteItemKind.Action, "Settings", "uri:ms-settings:powersleep"),
            new("winset:storage", "Storage & Disk Cleanup", "Storage Sense, temporary files & drive usage", "\uEDA2", PaletteItemKind.Action, "Settings", "uri:ms-settings:storagesense"),
            new("winset:apps", "Installed Apps (Add / Uninstall)", "Uninstall, repair or reset installed applications", "\uE71D", PaletteItemKind.Action, "Settings", "uri:ms-settings:appsfeatures"),
            new("winset:defaultapps", "Default Apps", "Change default browser, PDF viewer & file associations", "\uE74C", PaletteItemKind.Action, "Settings", "uri:ms-settings:defaultapps"),
            new("winset:startup", "Startup Apps", "Enable or disable apps that launch at Windows sign-in", "\uE7E8", PaletteItemKind.Action, "Settings", "uri:ms-settings:startupapps"),
            new("winset:update", "Windows Update", "Check for Windows updates, drivers & security patches", "\uE895", PaletteItemKind.Action, "Settings", "uri:ms-settings:windowsupdate"),
            new("winset:defender", "Windows Security (Defender)", "Virus protection, firewall & device security", "\uE83D", PaletteItemKind.Action, "Settings", "uri:windowsdefender:"),
            new("winset:personalization", "Personalization & Wallpaper", "Desktop background, accent colors & themes", "\uE790", PaletteItemKind.Action, "Settings", "uri:ms-settings:personalization"),
            new("winset:taskbar", "Taskbar Settings", "Windows taskbar alignment, auto-hide & system tray icons", "\uE75B", PaletteItemKind.Action, "Settings", "uri:ms-settings:taskbar"),
            new("winset:mouse", "Mouse & Pointer Settings", "Pointer speed, scroll wheel & primary button", "\uE962", PaletteItemKind.Action, "Settings", "uri:ms-settings:mousetouchpad"),
            new("winset:keyboard", "Typing & Keyboard Settings", "Keyboard layout, autocorrect & input languages", "\uE765", PaletteItemKind.Action, "Settings", "uri:ms-settings:typing"),
            new("winset:datetime", "Date & Time Settings", "Time zone, clock sync & regional format", "\uE823", PaletteItemKind.Action, "Settings", "uri:ms-settings:dateandtime"),
            new("winset:privacy_mic", "Microphone Privacy Permissions", "Control which apps can access your microphone", "\uE720", PaletteItemKind.Action, "Settings", "uri:ms-settings:privacy-microphone"),
            new("winset:privacy_cam", "Camera Privacy Permissions", "Control which apps can access your webcam", "\uE714", PaletteItemKind.Action, "Settings", "uri:ms-settings:privacy-webcam"),
            new("winset:accounts", "Accounts & Sign-In Options", "Windows Hello PIN, fingerprint & Microsoft account", "\uE77B", PaletteItemKind.Action, "Settings", "uri:ms-settings:signinoptions"),
            new("winset:gaming", "Gaming & Game Mode Settings", "Windows Game Mode, Game Bar & captures", "\uE7FC", PaletteItemKind.Action, "Settings", "uri:ms-settings:gaming-gamemode"),
            new("winset:about", "About This PC (System Specs)", "CPU, RAM, Windows version & device name", "\uE946", PaletteItemKind.Action, "Settings", "uri:ms-settings:about"),
            new("winset:clipboard", "Windows Clipboard Settings", "Clipboard history & cross-device sync", "\uE8C8", PaletteItemKind.Action, "Settings", "uri:ms-settings:clipboard"),
            new("winset:developer", "For Developers Settings", "Developer Mode, sudo, terminal & file extensions", "\uE943", PaletteItemKind.Action, "Settings", "uri:ms-settings:developers"),

            // Classic Windows Admin & Power Tools (zero Bing latency)
            new("wintool:explorer", "File Explorer", "Open Windows File Explorer", "\uE8B7", PaletteItemKind.Action, "Tool", "launch:explorer.exe"),
            new("wintool:terminal", "Windows Terminal", "Open Windows Terminal (wt.exe)", "\uE756", PaletteItemKind.Action, "Tool", "launch:wt.exe"),
            new("wintool:cmd", "Command Prompt (cmd)", "Open Windows Command Prompt", "\uE756", PaletteItemKind.Action, "Tool", "launch:cmd.exe"),
            new("wintool:powershell", "PowerShell", "Open Windows PowerShell console", "\uE756", PaletteItemKind.Action, "Tool", "launch:powershell.exe"),
            new("wintool:devmgmt", "Device Manager", "Inspect hardware drivers, USB ports & GPUs (devmgmt.msc)", "\uE950", PaletteItemKind.Action, "Admin", "launch:devmgmt.msc"),
            new("wintool:diskmgmt", "Disk Management", "Partition drives, format volumes & assign drive letters (diskmgmt.msc)", "\uEDA2", PaletteItemKind.Action, "Admin", "launch:diskmgmt.msc"),
            new("wintool:services", "Windows Services", "Start, stop or inspect background services (services.msc)", "\uE9D9", PaletteItemKind.Action, "Admin", "launch:services.msc"),
            new("wintool:env", "Environment Variables", "Edit Windows PATH and system environment variables", "\uE943", PaletteItemKind.Action, "Admin", "launch:rundll32.exe|sysdm.cpl,EditEnvironmentVariables"),
            new("wintool:regedit", "Registry Editor (regedit)", "Open Windows Registry Editor", "\uE713", PaletteItemKind.Action, "Admin", "launch:regedit.exe"),
            new("wintool:control", "Control Panel", "Open classic Windows Control Panel", "\uE713", PaletteItemKind.Action, "Tool", "launch:control.exe"),
            new("wintool:ncpa", "Network Connections (ncpa.cpl)", "Classic adapter list for Ethernet, Wi-Fi & Tailscale", "\uE839", PaletteItemKind.Action, "Admin", "launch:ncpa.cpl"),
            new("wintool:appwiz", "Programs and Features (appwiz.cpl)", "Classic desktop app uninstaller", "\uE71D", PaletteItemKind.Action, "Admin", "launch:appwiz.cpl"),
            new("wintool:resmon", "Resource Monitor (resmon)", "Live CPU, disk I/O, network sockets & memory monitor", "\uE9D9", PaletteItemKind.Action, "Admin", "launch:resmon.exe"),
            new("wintool:eventvwr", "Event Viewer (eventvwr.msc)", "Inspect Windows application & system crash logs", "\uE7BA", PaletteItemKind.Action, "Admin", "launch:eventvwr.msc"),

            // Power & Shell Actions
            new("winpwr:sleep", "Sleep PC", "Put Windows into low-power sleep immediately", "\uE708", PaletteItemKind.Action, "Power", "power_action:sleep"),
            new("winpwr:restart", "Restart PC", "Restart Windows cleanly", "\uE777", PaletteItemKind.Action, "Power", "power_action:restart"),
            new("winpwr:shutdown", "Shut Down PC", "Power off Windows cleanly", "\uE7E8", PaletteItemKind.Action, "Power", "power_action:shutdown"),
            new("winpwr:signout", "Sign Out of Windows", "Log off the current Windows user session", "\uE77B", PaletteItemKind.Action, "Power", "power_action:signout"),
            new("winpwr:startmenu", "Open Native Windows Start Menu", "Show the built-in Windows Start Menu (or press Ctrl+Esc)", "\uE700", PaletteItemKind.Action, "System", "power_action:startmenu")
        ];
    }

    /// <summary>
    /// Detects direct local filesystem paths, %ENV% paths, UNC shares, ms-settings: URIs,
    /// or domain URLs so Windows Key Search doubles as an instant Win+R runner.
    /// </summary>
    public static PaletteItem? TryResolveDirectTarget(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery)) return null;
        string q = rawQuery.Trim();
        if (q.Length < 3) return null;

        // 1. ms-settings: URI
        if (q.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
        {
            return new PaletteItem(
                Id: $"direct:uri:{q}",
                Title: $"Open {q}",
                Subtitle: "Launch Windows Settings page directly",
                Glyph: "\uE713",
                Kind: PaletteItemKind.Action,
                Badge: "Run",
                Payload: $"uri:{q}");
        }

        // 2. Environment variable path (%LOCALAPPDATA%, %APPDATA%, %TEMP%, etc.)
        if (q.StartsWith('%') && q.IndexOf('%', 1) > 1)
        {
            string expanded = Environment.ExpandEnvironmentVariables(q);
            if (!string.Equals(expanded, q, StringComparison.Ordinal))
            {
                return new PaletteItem(
                    Id: $"direct:env:{expanded}",
                    Title: $"Open {q}",
                    Subtitle: expanded,
                    Glyph: "\uE8B7",
                    Kind: PaletteItemKind.Action,
                    Badge: "Path",
                    Payload: $"openpath:{expanded}");
            }
        }

        // 3. Drive path (C:\...) or UNC path (\\server\share)
        bool isDrivePath = q.Length >= 3 && char.IsLetter(q[0]) && q[1] == ':' && (q[2] == '\\' || q[2] == '/');
        bool isUncPath = q.StartsWith(@"\\", StringComparison.Ordinal) && q.Length >= 5;
        if (isDrivePath || isUncPath)
        {
            string normalized = q.Replace('/', '\\');
            return new PaletteItem(
                Id: $"direct:path:{normalized}",
                Title: $"Open {normalized}",
                Subtitle: "Open path directly in File Explorer or default app",
                Glyph: "\uE8B7",
                Kind: PaletteItemKind.Action,
                Badge: "Path",
                Payload: $"openpath:{normalized}");
        }

        // 4. Explicit http:// or https:// URL
        if ((q.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
             q.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) &&
            !q.Contains(' ') &&
            Uri.TryCreate(q, UriKind.Absolute, out _))
        {
            return new PaletteItem(
                Id: $"direct:url:{q}",
                Title: $"Open {q}",
                Subtitle: "Launch URL in default browser",
                Glyph: "\uE774",
                Kind: PaletteItemKind.Action,
                Badge: "Web",
                Payload: $"web:{q}");
        }

        // 5. Bare domain like github.com, docs.microsoft.com, localhost:3000
        if (!q.Contains(' ') && q.Contains('.') && !q.StartsWith('.') && !q.EndsWith('.'))
        {
            string[] hostParts = q.Split('/')[0].Split('.');
            string tld = hostParts[^1];
            bool commonTld = tld.Equals("com", StringComparison.OrdinalIgnoreCase) ||
                             tld.Equals("org", StringComparison.OrdinalIgnoreCase) ||
                             tld.Equals("net", StringComparison.OrdinalIgnoreCase) ||
                             tld.Equals("io", StringComparison.OrdinalIgnoreCase) ||
                             tld.Equals("dev", StringComparison.OrdinalIgnoreCase) ||
                             tld.Equals("ai", StringComparison.OrdinalIgnoreCase) ||
                             tld.Equals("app", StringComparison.OrdinalIgnoreCase) ||
                             tld.Equals("edu", StringComparison.OrdinalIgnoreCase) ||
                             tld.Equals("gov", StringComparison.OrdinalIgnoreCase);
            if (commonTld && hostParts.Length >= 2 && hostParts[0].Length >= 1 &&
                hostParts.All(p => p.Length > 0 && p.All(c => char.IsLetterOrDigit(c) || c == '-')))
            {
                string url = $"https://{q}";
                return new PaletteItem(
                    Id: $"direct:url:{url}",
                    Title: $"Open {q}",
                    Subtitle: $"Launch {url} in default browser",
                    Glyph: "\uE774",
                    Kind: PaletteItemKind.Action,
                    Badge: "Web",
                    Payload: $"web:{url}");
            }
        }

        return null;
    }

    /// <summary>
    /// Fast, bounded local file indexer across user folders (Desktop, Downloads, Documents,
    /// Pictures, Videos, OneDrive). Capped depth and count for sub-30ms lazy refreshes.
    /// </summary>
    public static List<LocalFileEntry> IndexLocalFiles(
        IEnumerable<string> rootDirs,
        int maxDepth = 2,
        int maxFiles = 600)
    {
        var results = new List<LocalFileEntry>(Math.Min(maxFiles, 256));
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawRoot in rootDirs)
        {
            if (results.Count >= maxFiles) break;
            if (string.IsNullOrWhiteSpace(rawRoot) || !Directory.Exists(rawRoot)) continue;

            var queue = new Queue<(string Dir, int Depth)>();
            queue.Enqueue((rawRoot, 0));

            while (queue.Count > 0 && results.Count < maxFiles)
            {
                var (dir, depth) = queue.Dequeue();
                string parentName = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(parentName)) parentName = dir;

                try
                {
                    foreach (string file in Directory.EnumerateFiles(dir))
                    {
                        if (results.Count >= maxFiles) break;
                        string fileName = Path.GetFileName(file);
                        if (string.IsNullOrWhiteSpace(fileName) || fileName.StartsWith('.') || fileName.StartsWith("~$", StringComparison.Ordinal))
                        {
                            continue;
                        }
                        string ext = Path.GetExtension(fileName);
                        if (IgnoredFileExtensions.Contains(ext)) continue;
                        if (!seenPaths.Add(file)) continue;

                        DateTime lastWrite = DateTime.MinValue;
                        try { lastWrite = File.GetLastWriteTimeUtc(file); } catch { }

                        results.Add(new LocalFileEntry(file, fileName, parentName, lastWrite));
                    }
                }
                catch { }

                if (depth >= maxDepth) continue;

                try
                {
                    foreach (string subDir in Directory.EnumerateDirectories(dir))
                    {
                        string subName = Path.GetFileName(subDir);
                        if (string.IsNullOrWhiteSpace(subName) || subName.StartsWith('.') || IgnoredDirectoryNames.Contains(subName))
                        {
                            continue;
                        }
                        queue.Enqueue((subDir, depth + 1));
                    }
                }
                catch { }
            }
        }

        return results;
    }

    public static IReadOnlyList<PaletteItem> SearchLocalFiles(
        string? rawQuery,
        IReadOnlyList<LocalFileEntry> indexedFiles,
        int maxResults = 3)
    {
        if (string.IsNullOrWhiteSpace(rawQuery) || indexedFiles.Count == 0 || maxResults <= 0)
        {
            return Array.Empty<PaletteItem>();
        }

        string query = rawQuery.Trim();
        if (query.Length < 2) return Array.Empty<PaletteItem>();

        var scored = new List<(LocalFileEntry File, int Score)>();
        foreach (var file in indexedFiles)
        {
            int score = CommandPaletteEngine.ScoreMatch(query, file.FileName, file.ParentFolderName);
            if (score <= 0) continue;
            scored.Add((file, score));
        }

        if (scored.Count == 0) return Array.Empty<PaletteItem>();

        return scored
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.File.LastWriteUtc)
            .Take(maxResults)
            .Select(x => new PaletteItem(
                Id: $"localfile:{x.File.FullPath}",
                Title: x.File.FileName,
                Subtitle: $"{x.File.ParentFolderName} · {x.File.FullPath}",
                Glyph: "\uE8A5",
                Kind: PaletteItemKind.Action,
                Badge: "File",
                Payload: $"openpath:{x.File.FullPath}"))
            .ToList();
    }

    /// <summary>
    /// Unified Windows Key Search ranking:
    /// - Empty query: Frecency top items -> Running Windows -> Curated Quick Actions
    /// - Typed query: Direct target (path/URL) + Calculator/Utilities + Frecency-boosted catalog + Local files
    /// </summary>
    public static IReadOnlyList<PaletteItem> SearchUnified(
        string? rawQuery,
        IReadOnlyList<PaletteItem> catalog,
        IReadOnlyList<LocalFileEntry> localFiles,
        WindowsSearchFrecency frecency,
        DateTimeOffset nowUtc,
        int maxResults = 8)
    {
        if (maxResults <= 0) return Array.Empty<PaletteItem>();

        string query = (rawQuery ?? string.Empty).Trim();

        // Empty query -> Smart Start view: Frequent/Recent items first, then active windows & quick actions
        if (string.IsNullOrEmpty(query))
        {
            var results = new List<PaletteItem>(maxResults);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var byId = new Dictionary<string, PaletteItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in catalog)
            {
                byId.TryAdd(item.Id, item);
            }

            foreach (string topId in frecency.GetTopItemIds(nowUtc, Math.Min(4, maxResults)))
            {
                if (byId.TryGetValue(topId, out var frequent) && seen.Add(frequent.Id))
                {
                    results.Add(frequent with { Badge = "Recent" });
                    if (results.Count >= maxResults) return results;
                }
            }

            foreach (var item in catalog
                         .OrderBy(i => i.Kind switch
                         {
                             PaletteItemKind.Window => 0,
                             PaletteItemKind.Action => 1,
                             PaletteItemKind.App => 2,
                             PaletteItemKind.Clipboard => 3,
                             _ => 4
                         }))
            {
                if (seen.Add(item.Id))
                {
                    results.Add(item);
                    if (results.Count >= maxResults) break;
                }
            }

            return results;
        }

        // Typed query -> Let CommandPaletteEngine compute calculators, converters, bangs, and base matches
        var baseResults = CommandPaletteEngine.Search(query, catalog, maxResults + 4);
        var directTarget = TryResolveDirectTarget(query);
        var fileMatches = query.Length >= 2
            ? SearchLocalFiles(query, localFiles, maxResults: 3)
            : Array.Empty<PaletteItem>();

        var merged = new List<(PaletteItem Item, int RankScore)>(baseResults.Count + fileMatches.Count + 1);
        var dedupe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (directTarget is not null && dedupe.Add(directTarget.Id))
        {
            merged.Add((directTarget, 20_000));
        }

        foreach (var item in baseResults)
        {
            if (!dedupe.Add(item.Id)) continue;

            // Calculators, unit converters, color pickers, and web bangs stay at the very top
            bool isInstantComputed = item.Kind == PaletteItemKind.Calculator ||
                                     item.Id.StartsWith("bang:", StringComparison.OrdinalIgnoreCase) ||
                                     item.Id.StartsWith("calc:", StringComparison.OrdinalIgnoreCase);

            int baseScore = isInstantComputed
                ? 15_000
                : CommandPaletteEngine.ScoreMatch(query, item.Title, item.Subtitle);

            int kindBias = item.Kind switch
            {
                PaletteItemKind.App => 35,
                PaletteItemKind.Window => 25,
                PaletteItemKind.Action => 15,
                _ => 0
            };

            int frecencyBoost = frecency.GetBoost(item.Id, nowUtc);
            merged.Add((item, baseScore + kindBias + frecencyBoost));
        }

        foreach (var fileItem in fileMatches)
        {
            if (!dedupe.Add(fileItem.Id)) continue;
            int fileScore = CommandPaletteEngine.ScoreMatch(query, fileItem.Title, fileItem.Subtitle);
            int frecencyBoost = frecency.GetBoost(fileItem.Id, nowUtc);
            merged.Add((fileItem, fileScore + frecencyBoost));
        }

        return merged
            .OrderByDescending(x => x.RankScore)
            .ThenBy(x => x.Item.Title.Length)
            .Take(maxResults)
            .Select(x => x.Item)
            .ToList();
    }
}
