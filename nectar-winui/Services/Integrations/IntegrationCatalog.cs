using System.Text.Json.Serialization;

namespace Nectar.WinUI.Services.Integrations;

public enum IntegrationSurface
{
    Media,
    Notch,
    Controls,
    Spotlight,
    Drop,
    Alerts,
    Dock
}

public enum IntegrationCategory
{
    MediaAndStreaming,
    MeetingsAndComms,
    ProductivityAndNotes,
    StudyAndMail,
    Gaming,
    CreativeAndVideo,
    HomelabAndDev
}

public sealed record IntegrationDescriptor(
    string Id,
    string DisplayName,
    IntegrationSurface Surface,
    IntegrationCategory Category,
    string Summary,
    string SpotlightPrefix,
    string EndpointLabel,
    string TargetLabel,
    string ExtraOptionLabel,
    bool RequiresSecret,
    bool AutoSurfaceOnlyWhenActive);

public sealed class IntegrationConfigEntry
{
    public bool Enabled { get; set; }
    public string EndpointUrl { get; set; } = string.Empty;
    public string TargetPathOrId { get; set; } = string.Empty;
    public string ExtraOption { get; set; } = string.Empty;

    [JsonIgnore]
    public bool HasSavedSecret { get; set; }
}

public sealed record LiveIntegrationActivity(
    string IntegrationId,
    string Title,
    string Detail,
    IntegrationSurface Surface,
    int Priority,
    bool IsWarning = false,
    string? ActionPayload = null,
    string? ActionLabel = null);

public sealed record IntegrationAlertItem(
    string Key,
    string IntegrationId,
    string SourceName,
    string Title,
    string Body,
    DateTimeOffset Timestamp,
    bool IsUrgent = false,
    string? ActionPayload = null,
    string? ActionLabel = null);

public sealed record BudgetedNotchActivities(
    IReadOnlyList<LiveIntegrationActivity> Visible,
    IReadOnlyList<LiveIntegrationActivity> Overflow);

/// <summary>
/// Central registry and zero-clutter surface budgeting for all 31 opt-in Nectar integrations.
/// Every integration is disabled by default so idle CPU, disk I/O, and UI footprint stay at zero.
/// </summary>
public static class IntegrationCatalog
{
    public const int DefaultMaxVisibleNotchChips = 3;
    public const int DefaultMaxAlertsPerIntegration = 3;

    public static readonly IReadOnlyList<IntegrationDescriptor> All =
    [
        // Media (1)
        new("spotify", "Spotify", IntegrationSurface.Media, IntegrationCategory.MediaAndStreaming,
            "Move playback between phone, PC, or speaker via Spotify Connect.",
            string.Empty, "API Base (optional)", "Preferred Device Name (optional)", "", true, true),

        // Notch (8)
        new("jellyfin", "Jellyfin", IntegrationSurface.Notch, IntegrationCategory.MediaAndStreaming,
            "Show active server streams and flag transcoding sessions.",
            string.Empty, "Jellyfin Server URL", "", "", true, true),
        new("zoom", "Zoom Workplace", IntegrationSurface.Notch, IntegrationCategory.MeetingsAndComms,
            "Live mute control and separate screen-sharing indicator during calls.",
            string.Empty, "", "Mute Shortcut (default Alt+A)", "", false, true),
        new("ms_todo", "Microsoft To Do", IntegrationSurface.Notch, IntegrationCategory.ProductivityAndNotes,
            "View My Day and check off tasks directly in the Notch.",
            string.Empty, "Graph API Base (optional)", "List ID (blank = My Day)", "", true, false),
        new("steam", "Steam", IntegrationSurface.Notch, IntegrationCategory.Gaming,
            "Track game downloads, remaining bytes, and Ready to Play state.",
            string.Empty, "", "Steamapps Folder (auto-detected if blank)", "", false, true),
        new("blender", "Blender", IntegrationSurface.Notch, IntegrationCategory.CreativeAndVideo,
            "Show current render frame, elapsed time, and ETA.",
            string.Empty, "", "Render Log / Status File Path", "", false, true),
        new("davinci_resolve", "DaVinci Resolve", IntegrationSurface.Notch, IntegrationCategory.CreativeAndVideo,
            "Show render progress and open finished video for review.",
            string.Empty, "", "Resolve Render Status JSON Path", "", false, true),
        new("pihole", "Pi-hole", IntegrationSurface.Notch, IntegrationCategory.HomelabAndDev,
            "Show blocked-query count and top blocked domains for your server.",
            string.Empty, "Pi-hole Server URL", "", "API Version (auto / v5 / v6)", true, false),
        new("octoprint", "OctoPrint", IntegrationSurface.Notch, IntegrationCategory.HomelabAndDev,
            "Track 3D prints by layer and alert on pause or completion.",
            string.Empty, "OctoPrint Server URL", "", "", true, true),

        // Controls (4)
        new("slack", "Slack", IntegrationSurface.Controls, IntegrationCategory.MeetingsAndComms,
            "Set temporary focus status that clears automatically when Nectar's Focus Timer ends.",
            string.Empty, "", "Focus Status Text (default Focusing)", "Emoji (default :dart:)", true, false),
        new("obs", "OBS Studio", IntegrationSurface.Controls, IntegrationCategory.CreativeAndVideo,
            "Save the replay buffer without leaving a game and show the saved clip filename.",
            string.Empty, "OBS WebSocket URL (ws://127.0.0.1:4455)", "", "", true, false),
        new("premiere_pro", "Adobe Premiere Pro", IntegrationSurface.Controls, IntegrationCategory.CreativeAndVideo,
            "Add a labeled timeline marker at the current playhead from a Nectar action.",
            string.Empty, "Bridge Endpoint or Script Drop Path", "Default Marker Label", "Marker Color (Green/Cyan/Red)", false, false),
        new("godot", "Godot", IntegrationSurface.Controls, IntegrationCategory.HomelabAndDev,
            "Run the current scene through an editor plug-in and surface script errors.",
            string.Empty, "Godot Plugin Bridge URL (http://127.0.0.1:6017)", "Project Folder (optional)", "", false, false),

        // Spotlight (7)
        new("google_meet", "Google Meet", IntegrationSurface.Spotlight, IntegrationCategory.MeetingsAndComms,
            "Jump straight to your active Meet tab and raise your hand via browser extension bridge.",
            "meet", "Extension Bridge URL (http://127.0.0.1:6124)", "", "", false, false),
        new("obsidian", "Obsidian", IntegrationSurface.Spotlight, IntegrationCategory.ProductivityAndNotes,
            "Append a timestamped thought to today's daily note in a chosen vault.",
            "obs", "", "Vault Root Path", "Daily Notes Subfolder (optional)", false, false),
        new("todoist", "Todoist", IntegrationSurface.Spotlight, IntegrationCategory.ProductivityAndNotes,
            "Capture a task with #project, due date, and p1-p4 priority in one line.",
            "todo", "", "Default Project ID (optional)", "", true, false),
        new("google_tasks", "Google Tasks", IntegrationSurface.Spotlight, IntegrationCategory.ProductivityAndNotes,
            "Add a follow-up to the right task list from highlighted or typed text.",
            "gtask", "", "Default Task List ID (@default)", "", true, false),
        new("google_calendar", "Google Calendar", IntegrationSurface.Spotlight, IntegrationCategory.StudyAndMail,
            "Create an event and invite guests directly from Spotlight search.",
            "cal", "", "Calendar ID (primary)", "Default Duration Minutes (60)", true, false),
        new("figma", "Figma", IntegrationSurface.Spotlight, IntegrationCategory.CreativeAndVideo,
            "Search recent design files and jump to a pinned frame by name.",
            "fig", "", "Pinned Frames (Name | URL, semicolon-separated)", "", true, false),
        new("unity_hub", "Unity Hub", IntegrationSurface.Spotlight, IntegrationCategory.HomelabAndDev,
            "Open a Unity project with its matching editor version and flag missing installs.",
            "unity", "", "Unity Editors Root (auto-detected if blank)", "Unity Hub projects-v1.json (optional)", false, false),

        // Drop (4)
        new("whatsapp", "WhatsApp", IntegrationSurface.Drop, IntegrationCategory.MeetingsAndComms,
            "Prepare a message with selected text and pick the recipient before sending.",
            string.Empty, "", "Quick Contacts (Name:Phone, comma-separated)", "", false, false),
        new("notion", "Notion", IntegrationSurface.Drop, IntegrationCategory.ProductivityAndNotes,
            "Turn selected text into a new database entry with its source link.",
            string.Empty, "", "Target Database ID", "Title Property Name (Name)", true, false),
        new("photoshop", "Adobe Photoshop", IntegrationSurface.Drop, IntegrationCategory.CreativeAndVideo,
            "Run a saved action on a dropped image while keeping the original file intact.",
            string.Empty, "", "Action Name", "Action Set Name", false, false),
        new("chatgpt", "ChatGPT", IntegrationSurface.Drop, IntegrationCategory.ProductivityAndNotes,
            "Prepare a question with selected text and preview it before sharing to ChatGPT.",
            string.Empty, "", "Default Prompt Prefix (optional)", "", false, false),

        // Alerts (5)
        new("moodle", "Moodle", IntegrationSurface.Alerts, IntegrationCategory.StudyAndMail,
            "Show upcoming quizzes and warn when a submission window is closing.",
            string.Empty, "Moodle Base URL or Calendar ICS URL", "", "Warning Window Hours (24)", true, true),
        new("outlook", "Microsoft Outlook", IntegrationSurface.Alerts, IntegrationCategory.StudyAndMail,
            "Turn a flagged email into a reminder with a link back to the conversation.",
            string.Empty, "Graph API Base (optional)", "", "", true, true),
        new("epic_games", "Epic Games Launcher", IntegrationSurface.Alerts, IntegrationCategory.Gaming,
            "Notify when an update finishes for a favorite game.",
            string.Empty, "", "Manifests Folder (auto-detected if blank)", "Favorite Games (comma-separated)", false, true),
        new("media_encoder", "Adobe Media Encoder", IntegrationSurface.Alerts, IntegrationCategory.CreativeAndVideo,
            "Display encoding queue and call out failed exports by filename.",
            string.Empty, "", "AMEEncodingLog.txt Path (auto-detected if blank)", "", false, true),
        new("intellij", "IntelliJ IDEA", IntegrationSurface.Alerts, IntegrationCategory.HomelabAndDev,
            "Show Gradle build progress and open the first failing test directly in the IDE.",
            string.Empty, "", "Project / Build Report Path", "IntelliJ Executable (optional)", false, true),

        // Dock (2)
        new("quizlet", "Quizlet", IntegrationSurface.Dock, IntegrationCategory.StudyAndMail,
            "Pin a study set to the Dock and resume the last practice mode used.",
            string.Empty, "Pinned Study Set URL", "Study Set Title (optional)", "Last Mode (flashcards/learn/test/match)", false, false),
        new("xbox", "Xbox app", IntegrationSurface.Dock, IntegrationCategory.Gaming,
            "Track PC library game installation progress right on the Dock.",
            string.Empty, "", "XboxGames Folder or Status JSON (optional)", "", false, true)
    ];

    public static IntegrationDescriptor? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return All.FirstOrDefault(d => d.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static IntegrationDescriptor? FindBySpotlightPrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return null;
        string p = prefix.Trim();
        return All.FirstOrDefault(d =>
            !string.IsNullOrEmpty(d.SpotlightPrefix) &&
            d.SpotlightPrefix.Equals(p, StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<IntegrationDescriptor> FilterCatalog(
        IntegrationCategory? category = null,
        IntegrationSurface? surface = null,
        string? searchQuery = null,
        IReadOnlyDictionary<string, IntegrationConfigEntry>? configs = null,
        bool enabledOnly = false)
    {
        string q = (searchQuery ?? string.Empty).Trim();
        return All.Where(d =>
        {
            if (category.HasValue && d.Category != category.Value) return false;
            if (surface.HasValue && d.Surface != surface.Value) return false;
            if (enabledOnly)
            {
                if (configs is null || !configs.TryGetValue(d.Id, out var cfg) || !cfg.Enabled)
                {
                    return false;
                }
            }
            if (!string.IsNullOrEmpty(q))
            {
                bool match = d.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                             || d.Summary.Contains(q, StringComparison.OrdinalIgnoreCase)
                             || d.Surface.ToString().Contains(q, StringComparison.OrdinalIgnoreCase)
                             || d.SpotlightPrefix.Contains(q, StringComparison.OrdinalIgnoreCase);
                if (!match) return false;
            }
            return true;
        }).ToList();
    }

    /// <summary>
    /// Enforces the zero-clutter Notch budget: ranks live activities by urgency/priority,
    /// caps visible chips to <paramref name="maxVisible"/>, and moves the rest into Overflow.
    /// </summary>
    public static BudgetedNotchActivities BudgetNotchActivities(
        IEnumerable<LiveIntegrationActivity>? activities,
        int maxVisible = DefaultMaxVisibleNotchChips)
    {
        int cap = Math.Clamp(maxVisible, 1, 6);
        if (activities is null)
        {
            return new BudgetedNotchActivities([], []);
        }

        var ordered = activities
            .OrderByDescending(a => a.IsWarning)
            .ThenByDescending(a => a.Priority)
            .ThenBy(a => a.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var visible = ordered.Take(cap).ToList();
        var overflow = ordered.Skip(cap).ToList();
        return new BudgetedNotchActivities(visible, overflow);
    }

    /// <summary>
    /// Context-filters Drop targets so text selections only show text-capable apps
    /// (WhatsApp, Notion, ChatGPT) and image files only show image-capable apps (Photoshop).
    /// </summary>
    public static IReadOnlyList<IntegrationDescriptor> GetContextualDropTargets(
        IReadOnlyDictionary<string, IntegrationConfigEntry>? configs,
        bool hasTextPayload,
        bool hasImagePayload)
    {
        if (configs is null) return [];
        var list = new List<IntegrationDescriptor>();

        if (hasTextPayload)
        {
            foreach (string id in new[] { "whatsapp", "notion", "chatgpt" })
            {
                if (configs.TryGetValue(id, out var cfg) && cfg.Enabled)
                {
                    var desc = FindById(id);
                    if (desc is not null) list.Add(desc);
                }
            }
        }

        if (hasImagePayload && configs.TryGetValue("photoshop", out var psCfg) && psCfg.Enabled)
        {
            var desc = FindById("photoshop");
            if (desc is not null) list.Add(desc);
        }

        return list;
    }

    /// <summary>
    /// Deduplicates and caps integration alerts per source so noisy feeds cannot flood the Alerts inbox.
    /// </summary>
    public static IReadOnlyList<IntegrationAlertItem> DedupeAndCapAlerts(
        IEnumerable<IntegrationAlertItem>? alerts,
        int maxPerIntegration = DefaultMaxAlertsPerIntegration)
    {
        if (alerts is null) return [];
        int perSourceCap = Math.Clamp(maxPerIntegration, 1, 10);

        return alerts
            .GroupBy(a => a.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.Timestamp).First())
            .GroupBy(a => a.IntegrationId, StringComparer.OrdinalIgnoreCase)
            .SelectMany(g => g
                .OrderByDescending(x => x.IsUrgent)
                .ThenByDescending(x => x.Timestamp)
                .Take(perSourceCap))
            .OrderByDescending(x => x.IsUrgent)
            .ThenByDescending(x => x.Timestamp)
            .ToList();
    }

    public static string FormatCategoryName(IntegrationCategory category) => category switch
    {
        IntegrationCategory.MediaAndStreaming => "Media & Streaming",
        IntegrationCategory.MeetingsAndComms => "Meetings & Comms",
        IntegrationCategory.ProductivityAndNotes => "Productivity & Notes",
        IntegrationCategory.StudyAndMail => "Study & Mail",
        IntegrationCategory.Gaming => "Gaming",
        IntegrationCategory.CreativeAndVideo => "Creative & Video",
        IntegrationCategory.HomelabAndDev => "Homelab & Dev",
        _ => category.ToString()
    };
}
