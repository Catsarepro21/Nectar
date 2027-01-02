using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nectar.WinUI.Services.Integrations;

// ── 12. Google Meet (Spotlight) ─────────────────────────────────────────────

public static class GoogleMeetSpotlightEngine
{
    public static string BuildExtensionCommandPayload(string action)
    {
        string normalized = action is "raise_hand" or "jump_active_tab" or "toggle_mic"
            ? action
            : "jump_active_tab";
        return JsonSerializer.Serialize(new
        {
            source = "nectar",
            action = normalized,
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
    }
}

// ── 13. Obsidian (Spotlight) ────────────────────────────────────────────────

public sealed record ObsidianAppendResult(bool Success, string DailyNotePath, string AppendedLine, string Message);

public static class ObsidianDailyNoteEngine
{
    public static string ResolveDailyNotePath(string vaultRootPath, string? dailyNotesSubfolder, DateTimeOffset localNow)
    {
        string folder = string.IsNullOrWhiteSpace(dailyNotesSubfolder)
            ? vaultRootPath.Trim()
            : Path.Combine(vaultRootPath.Trim(), dailyNotesSubfolder.Trim());
        return Path.Combine(folder, $"{localNow:yyyy-MM-dd}.md");
    }

    public static string FormatTimestampedThought(string thought, DateTimeOffset localNow)
    {
        string cleaned = (thought ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return $"- {localNow:HH:mm} {cleaned}";
    }

    public static ObsidianAppendResult AppendTimestampedThought(
        string vaultRootPath,
        string? dailyNotesSubfolder,
        string thought,
        DateTimeOffset localNow)
    {
        if (string.IsNullOrWhiteSpace(vaultRootPath))
        {
            return new ObsidianAppendResult(false, string.Empty, string.Empty, "Configure Obsidian Vault path in Settings.");
        }
        if (string.IsNullOrWhiteSpace(thought))
        {
            return new ObsidianAppendResult(false, string.Empty, string.Empty, "Enter a thought to append.");
        }

        string notePath = ResolveDailyNotePath(vaultRootPath, dailyNotesSubfolder, localNow);
        string line = FormatTimestampedThought(thought, localNow);
        try
        {
            string? dir = Path.GetDirectoryName(notePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (!File.Exists(notePath))
            {
                File.WriteAllText(notePath, $"# {localNow:yyyy-MM-dd}\n\n{line}\n", Encoding.UTF8);
            }
            else
            {
                string existing = File.ReadAllText(notePath, Encoding.UTF8);
                string prefix = existing.EndsWith('\n') ? string.Empty : "\n";
                File.AppendAllText(notePath, $"{prefix}{line}\n", Encoding.UTF8);
            }
            return new ObsidianAppendResult(true, notePath, line, $"Appended to {Path.GetFileName(notePath)}");
        }
        catch (Exception ex)
        {
            return new ObsidianAppendResult(false, notePath, line, $"Obsidian write failed: {ex.Message}");
        }
    }
}

// ── 14. Todoist (Spotlight) ─────────────────────────────────────────────────

public sealed record ParsedTodoistCapture(
    string Content,
    string? ProjectName,
    string? DueString,
    int ApiPriority);

public static class TodoistQuickCaptureEngine
{
    private static readonly Regex ProjectRegex = new(@"(?:^|\s)#(?<proj>[A-Za-z0-9_\-/]+)", RegexOptions.Compiled);
    private static readonly Regex PriorityRegex = new(@"(?:^|\s)p(?<p>[1-4])(?:\s|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DueRegex = new(
        @"(?:^|\s)(?<due>today|tomorrow|next\s+(?:mon|tue|wed|thu|fri|sat|sun)[a-z]*|\d{4}-\d{2}-\d{2})(?=\s|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Parses one-line capture syntax: "Buy resistors #Robotics tomorrow p1".
    /// Maps user p1 (highest) -> Todoist API priority 4, p4 (lowest) -> 1.
    /// </summary>
    public static ParsedTodoistCapture ParseOneLine(string? input)
    {
        string text = (input ?? string.Empty).Trim();
        string? project = null;
        string? due = null;
        int apiPriority = 1;

        var pm = ProjectRegex.Match(text);
        if (pm.Success)
        {
            project = pm.Groups["proj"].Value;
            text = text.Remove(pm.Index, pm.Length).Insert(pm.Index, " ");
        }

        var prm = PriorityRegex.Match(text);
        if (prm.Success)
        {
            int userP = int.Parse(prm.Groups["p"].Value, CultureInfo.InvariantCulture);
            apiPriority = 5 - userP; // p1 -> 4, p2 -> 3, p3 -> 2, p4 -> 1
            text = text.Remove(prm.Index, prm.Length).Insert(prm.Index, " ");
        }

        var dm = DueRegex.Match(text);
        if (dm.Success)
        {
            due = dm.Groups["due"].Value.Trim();
            text = text.Remove(dm.Index, dm.Length).Insert(dm.Index, " ");
        }

        string cleaned = Regex.Replace(text, @"\s+", " ").Trim();
        return new ParsedTodoistCapture(cleaned, project, due, apiPriority);
    }

    public static string BuildCreateTaskJson(ParsedTodoistCapture capture, string? resolvedProjectId = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["content"] = capture.Content,
            ["priority"] = capture.ApiPriority
        };
        if (!string.IsNullOrWhiteSpace(capture.DueString)) payload["due_string"] = capture.DueString;
        if (!string.IsNullOrWhiteSpace(resolvedProjectId)) payload["project_id"] = resolvedProjectId.Trim();
        return JsonSerializer.Serialize(payload);
    }
}

// ── 15. Google Tasks (Spotlight) ────────────────────────────────────────────

public sealed record ParsedGoogleTaskCapture(string ListNameOrId, string Title, string Notes);

public static class GoogleTasksSpotlightEngine
{
    public static ParsedGoogleTaskCapture ParseCapture(string? input, string? highlightedText, string? defaultListId)
    {
        string raw = (input ?? string.Empty).Trim();
        string listId = string.IsNullOrWhiteSpace(defaultListId) ? "@default" : defaultListId.Trim();

        if (raw.StartsWith('@'))
        {
            int sp = raw.IndexOf(' ');
            if (sp > 1)
            {
                listId = raw[1..sp].Trim();
                raw = raw[(sp + 1)..].Trim();
            }
        }

        string title = !string.IsNullOrWhiteSpace(raw) ? raw : (highlightedText ?? string.Empty).Trim();
        string notes = !string.IsNullOrWhiteSpace(raw) && !string.IsNullOrWhiteSpace(highlightedText)
            ? highlightedText.Trim()
            : string.Empty;
        return new ParsedGoogleTaskCapture(listId, title, notes);
    }

    public static string BuildTaskPayloadJson(ParsedGoogleTaskCapture capture)
    {
        var obj = new Dictionary<string, object?> { ["title"] = capture.Title };
        if (!string.IsNullOrWhiteSpace(capture.Notes)) obj["notes"] = capture.Notes;
        return JsonSerializer.Serialize(obj);
    }
}

// ── 16. Google Calendar (Spotlight) ─────────────────────────────────────────

public sealed record ParsedCalendarEventCreate(
    string Title,
    DateTimeOffset Start,
    DateTimeOffset End,
    IReadOnlyList<string> Guests);

public static class GoogleCalendarSpotlightEngine
{
    private static readonly Regex EmailRegex = new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.Compiled);
    private static readonly Regex TimeRegex = new(@"\b(?<h>\d{1,2})(?::(?<m>\d{2}))?\s*(?<ampm>am|pm)?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static ParsedCalendarEventCreate ParseEventCommand(string? input, DateTimeOffset localNow, int defaultDurationMinutes = 60)
    {
        string text = (input ?? string.Empty).Trim();
        var guests = EmailRegex.Matches(text).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (string g in guests) text = text.Replace(g, " ", StringComparison.OrdinalIgnoreCase);
        text = Regex.Replace(text, @"\b(with|invite)\b", " ", RegexOptions.IgnoreCase);

        DateTimeOffset targetDay = localNow.Date;
        if (Regex.IsMatch(text, @"\btomorrow\b", RegexOptions.IgnoreCase))
        {
            targetDay = localNow.Date.AddDays(1);
            text = Regex.Replace(text, @"\btomorrow\b", " ", RegexOptions.IgnoreCase);
        }
        else if (Regex.IsMatch(text, @"\btoday\b", RegexOptions.IgnoreCase))
        {
            text = Regex.Replace(text, @"\btoday\b", " ", RegexOptions.IgnoreCase);
        }

        int hour = localNow.Hour + 1;
        int minute = 0;
        var tm = TimeRegex.Match(text);
        if (tm.Success && int.TryParse(tm.Groups["h"].Value, out int parsedH) && parsedH is >= 0 and <= 23)
        {
            int parsedM = tm.Groups["m"].Success ? int.Parse(tm.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
            string ampm = tm.Groups["ampm"].Value.ToLowerInvariant();
            if (ampm == "pm" && parsedH < 12) parsedH += 12;
            if (ampm == "am" && parsedH == 12) parsedH = 0;
            if (!string.IsNullOrEmpty(ampm) || tm.Groups["m"].Success)
            {
                hour = Math.Clamp(parsedH, 0, 23);
                minute = Math.Clamp(parsedM, 0, 59);
                text = text.Remove(tm.Index, tm.Length).Insert(tm.Index, " ");
            }
        }

        var start = new DateTimeOffset(targetDay.Year, targetDay.Month, targetDay.Day, Math.Clamp(hour, 0, 23), minute, 0, localNow.Offset);
        var end = start.AddMinutes(Math.Clamp(defaultDurationMinutes, 15, 480));
        string title = Regex.Replace(text, @"[,;]+", " ");
        title = Regex.Replace(title, @"\s+", " ").Trim();
        if (string.IsNullOrWhiteSpace(title)) title = "New Event";

        return new ParsedCalendarEventCreate(title, start, end, guests);
    }

    public static string BuildApiEventJson(ParsedCalendarEventCreate ev)
    {
        return JsonSerializer.Serialize(new
        {
            summary = ev.Title,
            start = new { dateTime = ev.Start.ToString("o", CultureInfo.InvariantCulture) },
            end = new { dateTime = ev.End.ToString("o", CultureInfo.InvariantCulture) },
            attendees = ev.Guests.Select(g => new { email = g }).ToArray()
        });
    }

    public static string BuildWebTemplateUrl(ParsedCalendarEventCreate ev)
    {
        string dates = $"{ev.Start.UtcDateTime:yyyyMMddTHHmmssZ}/{ev.End.UtcDateTime:yyyyMMddTHHmmssZ}";
        string url = $"https://calendar.google.com/calendar/render?action=TEMPLATE&text={Uri.EscapeDataString(ev.Title)}&dates={dates}";
        foreach (string guest in ev.Guests)
        {
            url += $"&add={Uri.EscapeDataString(guest)}";
        }
        return url;
    }
}

// ── 17. Figma (Spotlight) ───────────────────────────────────────────────────

public sealed record FigmaFramePin(string Name, string Url, string FileKey, string? NodeId);

public static class FigmaSpotlightEngine
{
    private static readonly Regex FigmaUrlRegex = new(
        @"figma\.com/(?:file|design)/(?<key>[A-Za-z0-9]+)(?:/[^?]*)?(?:\?[^#]*node-id=(?<node>[A-Za-z0-9\-:%]+))?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static IReadOnlyList<FigmaFramePin> ParsePinnedFrames(string? rawConfig)
    {
        var list = new List<FigmaFramePin>();
        if (string.IsNullOrWhiteSpace(rawConfig)) return list;
        foreach (string entry in rawConfig.Split([';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            int sep = entry.IndexOf('|');
            if (sep <= 0 || sep >= entry.Length - 1) continue;
            string name = entry[..sep].Trim();
            string url = entry[(sep + 1)..].Trim();
            var m = FigmaUrlRegex.Match(url);
            if (!m.Success) continue;
            string key = m.Groups["key"].Value;
            string? node = m.Groups["node"].Success ? m.Groups["node"].Value : null;
            list.Add(new FigmaFramePin(name, url, key, node));
        }
        return list;
    }

    public static IReadOnlyList<FigmaFramePin> SearchFrames(IEnumerable<FigmaFramePin> pins, string? query)
    {
        string q = (query ?? string.Empty).Trim();
        return pins.Where(p => string.IsNullOrEmpty(q) || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}

// ── 18. Unity Hub (Spotlight) ───────────────────────────────────────────────

public sealed record UnityProjectEntry(
    string Name,
    string ProjectPath,
    string EditorVersion,
    bool IsEditorInstalled,
    string? EditorExecutablePath,
    string InstallDeepLink);

public static class UnityHubSpotlightEngine
{
    public static string? ParseProjectVersionTxt(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        foreach (string line in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.TrimStart().StartsWith("m_EditorVersion:", StringComparison.OrdinalIgnoreCase))
            {
                return line[(line.IndexOf(':') + 1)..].Trim();
            }
        }
        return null;
    }

    public static IReadOnlyList<UnityProjectEntry> ParseProjectsJson(
        string? projectsV1Json,
        IReadOnlyDictionary<string, string>? installedEditorsByVersion)
    {
        var list = new List<UnityProjectEntry>();
        if (string.IsNullOrWhiteSpace(projectsV1Json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(projectsV1Json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                return list;
            }
            foreach (var prop in data.EnumerateObject())
            {
                var p = prop.Value;
                string path = p.TryGetProperty("path", out var pEl) ? pEl.GetString() ?? prop.Name : prop.Name;
                string title = p.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? Path.GetFileName(path) : Path.GetFileName(path);
                string version = p.TryGetProperty("version", out var vEl) ? vEl.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(version) && File.Exists(Path.Combine(path, "ProjectSettings", "ProjectVersion.txt")))
                {
                    try { version = ParseProjectVersionTxt(File.ReadAllText(Path.Combine(path, "ProjectSettings", "ProjectVersion.txt"))) ?? string.Empty; } catch { }
                }

                bool installed = !string.IsNullOrWhiteSpace(version) &&
                                 installedEditorsByVersion is not null &&
                                 installedEditorsByVersion.TryGetValue(version, out string? exePath) &&
                                 !string.IsNullOrWhiteSpace(exePath);
                string? resolvedExe = installed ? installedEditorsByVersion![version] : null;
                string deepLink = string.IsNullOrWhiteSpace(version) ? "unityhub://" : $"unityhub://{version}";
                list.Add(new UnityProjectEntry(title, path, version, installed, resolvedExe, deepLink));
            }
        }
        catch { }
        return list;
    }
}

// ── 19. Slack Focus Status (Controls) ───────────────────────────────────────

public static class SlackFocusStatusEngine
{
    public static string BuildSetFocusStatusPayload(string? statusText, string? emoji, DateTimeOffset timerEndsAtUtc)
    {
        string text = string.IsNullOrWhiteSpace(statusText) ? "Focusing" : statusText.Trim();
        string icon = string.IsNullOrWhiteSpace(emoji) ? ":dart:" : emoji.Trim();
        long expiration = Math.Max(0, timerEndsAtUtc.ToUnixTimeSeconds());
        return JsonSerializer.Serialize(new
        {
            profile = new
            {
                status_text = text,
                status_emoji = icon,
                status_expiration = expiration
            }
        });
    }

    public static string BuildClearFocusStatusPayload()
    {
        return JsonSerializer.Serialize(new
        {
            profile = new
            {
                status_text = string.Empty,
                status_emoji = string.Empty,
                status_expiration = 0
            }
        });
    }
}

// ── 20. OBS Studio Replay Buffer (Controls) ─────────────────────────────────

public static class ObsReplayBufferEngine
{
    /// <summary>
    /// Computes the OBS WebSocket v5 authentication response string from password, salt, and challenge.
    /// </summary>
    public static string ComputeAuthResponse(string password, string salt, string challenge)
    {
        byte[] secretHash = SHA256.HashData(Encoding.UTF8.GetBytes((password ?? string.Empty) + (salt ?? string.Empty)));
        string secretB64 = Convert.ToBase64String(secretHash);
        byte[] authHash = SHA256.HashData(Encoding.UTF8.GetBytes(secretB64 + (challenge ?? string.Empty)));
        return Convert.ToBase64String(authHash);
    }

    public static string BuildSaveReplayBufferRequest(string requestId)
    {
        return JsonSerializer.Serialize(new
        {
            op = 6,
            d = new
            {
                requestType = "SaveReplayBuffer",
                requestId
            }
        });
    }

    public static string BuildGetLastReplayPathRequest(string requestId)
    {
        return JsonSerializer.Serialize(new
        {
            op = 6,
            d = new
            {
                requestType = "GetLastReplayBufferReplay",
                requestId
            }
        });
    }

    public static string? ParseSavedReplayFilename(string? responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(responseJson);
            if (doc.RootElement.TryGetProperty("d", out var d) &&
                d.TryGetProperty("responseData", out var data) &&
                data.TryGetProperty("savedReplayPath", out var pathEl))
            {
                string? full = pathEl.GetString();
                return string.IsNullOrWhiteSpace(full) ? null : Path.GetFileName(full);
            }
        }
        catch { }
        return null;
    }
}

// ── 21. Adobe Premiere Pro Timeline Marker (Controls) ───────────────────────

public static class PremiereMarkerEngine
{
    public static string BuildMarkerExtendScript(string? label, string? colorName = "Green")
    {
        string safeLabel = (label ?? "Nectar Marker").Replace("\\", "\\\\").Replace("\"", "\\\"").Trim();
        int colorIndex = (colorName ?? "Green").Trim().ToLowerInvariant() switch
        {
            "green" => 0,
            "red" => 1,
            "purple" => 2,
            "orange" => 3,
            "yellow" => 4,
            "white" => 5,
            "blue" => 6,
            "cyan" => 7,
            _ => 0
        };

        return $$"""
        (function() {
          var seq = app.project && app.project.activeSequence;
          if (!seq) { return "NO_ACTIVE_SEQUENCE"; }
          var pos = seq.getPlayerPosition();
          var marker = seq.markers.createMarker(pos.seconds);
          marker.name = "{{safeLabel}}";
          marker.setColorByIndex({{colorIndex}});
          return "OK:" + marker.name;
        })();
        """;
    }
}

// ── 22. Godot Scene Runner & Script Errors (Controls) ───────────────────────

public sealed record GodotRunResult(bool Ok, string ScenePath, IReadOnlyList<string> ScriptErrors);

public static class GodotControlEngine
{
    public static string BuildRunCurrentScenePayload() => "{\"command\":\"run_current_scene\",\"source\":\"nectar\"}";

    public static GodotRunResult ParsePluginResponseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new GodotRunResult(false, string.Empty, ["No response from Godot editor plugin"]);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            string scene = root.TryGetProperty("scene", out var sEl) ? sEl.GetString() ?? string.Empty : string.Empty;
            var errors = new List<string>();
            if (root.TryGetProperty("errors", out var eArr) && eArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in eArr.EnumerateArray())
                {
                    string? msg = e.ValueKind == JsonValueKind.String
                        ? e.GetString()
                        : (e.TryGetProperty("message", out var mEl) ? mEl.GetString() : null);
                    if (!string.IsNullOrWhiteSpace(msg)) errors.Add(msg);
                }
            }
            return new GodotRunResult(ok && errors.Count == 0, scene, errors);
        }
        catch (Exception ex)
        {
            return new GodotRunResult(false, string.Empty, [$"Invalid Godot plugin response: {ex.Message}"]);
        }
    }
}
