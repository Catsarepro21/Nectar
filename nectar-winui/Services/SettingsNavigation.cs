namespace Nectar.WinUI.Services;

/// <summary>Stable page identifiers and search rules for the Settings shell.</summary>
public static class SettingsNavigation
{
    public sealed record Page(string Id, string Title, string Description, string Glyph);
    public static IReadOnlyList<Page> Pages { get; } = Array.AsReadOnly(new Page[]
    {
        new("general", "General", "Startup, time formats and getting started.", "\uE713"),
        new("appearance", "Appearance", "Choose the glass style, tint and accent colors.", "\uE790"),
        new("shell", "Dock & notch", "Control what appears on your desktop and when it hides.", "\uE7F4"),
        new("shortcuts", "Shortcuts", "Keyboard shortcuts, search and gestures.", "\uE765"),
        new("tools", "Everyday tools", "Files, clipboard, window management and focus.", "\uE90F"),
        new("notifications", "Notifications & media", "Alerts, calendar, weather and media playback.", "\uEA8F"),
        new("connections", "Connections", "Configure the services you actually use.", "\uE701"),
        new("catalog", "App catalog", "Enable or configure optional app integrations.", "\uE719"),
        new("updates", "Updates", "Check for releases or build from your local repository.", "\uE895"),
        new("advanced", "Advanced", "Performance, backup, automation and diagnostics.", "\uE9D9"),
    });

    public static string[] Terms(string query) => query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .Where(term => term.Any(char.IsLetterOrDigit)).ToArray();

    public static string Aliases(string labels)
    {
        if (labels.Contains("Developer builds", StringComparison.OrdinalIgnoreCase)) return "local source builder pull build restart autoupdate";
        if (labels.Contains("Learn Nectar", StringComparison.OrdinalIgnoreCase)) return "onboarding tour help practice welcome";
        if (labels.Contains("Replace Windows taskbar", StringComparison.OrdinalIgnoreCase)) return "hide native taskbar dock auto hide";
        if (labels.Contains("Hide from screen capture", StringComparison.OrdinalIgnoreCase)) return "privacy screenshots screen sharing";
        return "";
    }

    public static bool Matches(string labels, IReadOnlyList<string> terms) =>
        terms.All(term => labels.Contains(term, StringComparison.OrdinalIgnoreCase));
}
