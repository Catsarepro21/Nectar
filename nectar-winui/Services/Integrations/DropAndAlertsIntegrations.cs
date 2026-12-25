using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Nectar.WinUI.Services.Integrations;

// ── 23. WhatsApp (Drop) ─────────────────────────────────────────────────────

public sealed record WhatsAppQuickContact(string Name, string PhoneDigits);

public static class WhatsAppDropEngine
{
    public static IReadOnlyList<WhatsAppQuickContact> ParseQuickContacts(string? rawConfig)
    {
        var list = new List<WhatsAppQuickContact>();
        if (string.IsNullOrWhiteSpace(rawConfig)) return list;
        foreach (string item in rawConfig.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            int sep = item.IndexOf(':');
            if (sep <= 0 || sep >= item.Length - 1) continue;
            string name = item[..sep].Trim();
            string digits = new string(item[(sep + 1)..].Where(char.IsDigit).ToArray());
            if (!string.IsNullOrWhiteSpace(name) && digits.Length >= 7)
            {
                list.Add(new WhatsAppQuickContact(name, digits));
            }
        }
        return list;
    }

    /// <summary>
    /// Prepares a WhatsApp compose URI without auto-sending so the user always picks/confirms the recipient first.
    /// </summary>
    public static string BuildPrepareMessageUri(string selectedText, string? recipientPhoneDigits = null)
    {
        string encoded = Uri.EscapeDataString((selectedText ?? string.Empty).Trim());
        string digits = new string((recipientPhoneDigits ?? string.Empty).Where(char.IsDigit).ToArray());
        return string.IsNullOrEmpty(digits)
            ? $"whatsapp://send?text={encoded}"
            : $"whatsapp://send?phone={digits}&text={encoded}";
    }
}

// ── 24. Notion (Drop) ───────────────────────────────────────────────────────

public static class NotionDropEngine
{
    public static string BuildCreateDatabasePageJson(
        string databaseId,
        string selectedText,
        string? sourceUrl = null,
        string? titlePropertyName = "Name")
    {
        string text = (selectedText ?? string.Empty).Trim();
        string firstLine = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "Nectar Clip";
        string title = firstLine.Length > 80 ? firstLine[..79] + "…" : firstLine;
        string titleProp = string.IsNullOrWhiteSpace(titlePropertyName) ? "Name" : titlePropertyName.Trim();

        var properties = new Dictionary<string, object?>
        {
            [titleProp] = new
            {
                title = new[] { new { text = new { content = title } } }
            }
        };

        if (!string.IsNullOrWhiteSpace(sourceUrl) &&
            Uri.TryCreate(sourceUrl.Trim(), UriKind.Absolute, out var parsedUri) &&
            (parsedUri.Scheme == Uri.UriSchemeHttp || parsedUri.Scheme == Uri.UriSchemeHttps))
        {
            properties["Source"] = new { url = parsedUri.ToString() };
        }

        return JsonSerializer.Serialize(new
        {
            parent = new { database_id = (databaseId ?? string.Empty).Trim() },
            properties,
            children = new object[]
            {
                new
                {
                    @object = "block",
                    type = "paragraph",
                    paragraph = new
                    {
                        rich_text = new[] { new { type = "text", text = new { content = text } } }
                    }
                }
            }
        });
    }
}

// ── 25. Adobe Photoshop (Drop) ──────────────────────────────────────────────

public sealed record PhotoshopActionPlan(
    string OriginalFilePath,
    string NonDestructiveCopyPath,
    string ExtendScriptContent);

public static class PhotoshopDropEngine
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".tif", ".tiff", ".psd", ".bmp"
    };

    public static bool IsSupportedImageFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return SupportedExtensions.Contains(Path.GetExtension(path.Trim()));
    }

    /// <summary>
    /// Builds a non-destructive copy path and Photoshop ExtendScript so the original image is never overwritten.
    /// </summary>
    public static PhotoshopActionPlan BuildNonDestructiveActionPlan(
        string originalImagePath,
        string actionName,
        string actionSetName)
    {
        string orig = originalImagePath.Trim();
        string dir = Path.GetDirectoryName(orig) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(orig);
        string ext = Path.GetExtension(orig);
        string safeActionSlug = Regex.Replace((actionName ?? "action").Trim(), @"[^A-Za-z0-9_\-]+", "_");
        string copyPath = Path.Combine(dir, $"{stem}_{safeActionSlug}{ext}");

        string jsCopyPath = copyPath.Replace("\\", "\\\\").Replace("\"", "\\\"");
        string jsAction = (actionName ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"").Trim();
        string jsSet = (actionSetName ?? "Default Actions").Replace("\\", "\\\\").Replace("\"", "\\\"").Trim();

        string script = $$"""
        var f = new File("{{jsCopyPath}}");
        if (f.exists) {
          var doc = app.open(f);
          app.doAction("{{jsAction}}", "{{jsSet}}");
          doc.save();
          doc.close(SaveOptions.DONOTSAVECHANGES);
        }
        """;

        return new PhotoshopActionPlan(orig, copyPath, script);
    }
}

// ── 26. ChatGPT (Drop) ──────────────────────────────────────────────────────

public sealed record ChatGptPreparedPrompt(string PreviewText, int CharacterCount, string LaunchUrl);

public static class ChatGptDropEngine
{
    public static ChatGptPreparedPrompt PrepareQuestion(string selectedText, string? promptPrefix = null)
    {
        string body = (selectedText ?? string.Empty).Trim();
        string prefix = (promptPrefix ?? string.Empty).Trim();
        string combined = string.IsNullOrEmpty(prefix) ? body : $"{prefix}\n\n{body}";
        string truncatedForUrl = combined.Length > 1800 ? combined[..1800] : combined;
        string launchUrl = $"https://chatgpt.com/?q={Uri.EscapeDataString(truncatedForUrl)}";
        return new ChatGptPreparedPrompt(combined, combined.Length, launchUrl);
    }
}

// ── 27. Moodle (Alerts) ─────────────────────────────────────────────────────

public sealed record MoodleQuizItem(string Id, string Title, string CourseName, DateTimeOffset ClosesAt, string? Url);

public static class MoodleAlertsEngine
{
    public static IReadOnlyList<MoodleQuizItem> ParseActionEventsJson(string? json)
    {
        var list = new List<MoodleQuizItem>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("events", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return list;
            }
            foreach (var ev in arr.EnumerateArray())
            {
                string id = ev.TryGetProperty("id", out var idEl) ? idEl.ToString() : Guid.NewGuid().ToString("N");
                string name = ev.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "Quiz" : "Quiz";
                string course = ev.TryGetProperty("course", out var cObj) && cObj.ValueKind == JsonValueKind.Object &&
                                cObj.TryGetProperty("fullname", out var fnEl)
                    ? fnEl.GetString() ?? "Course"
                    : "Course";
                long ts = ev.TryGetProperty("timesort", out var tsEl) && tsEl.ValueKind == JsonValueKind.Number
                    ? tsEl.GetInt64()
                    : 0;
                if (ts <= 0) continue;
                string? url = ev.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                list.Add(new MoodleQuizItem(id, name, course, DateTimeOffset.FromUnixTimeSeconds(ts), url));
            }
        }
        catch { }
        return list;
    }

    public static IReadOnlyList<IntegrationAlertItem> BuildClosingWindowAlerts(
        IEnumerable<MoodleQuizItem> quizzes,
        DateTimeOffset nowUtc,
        int warningHours = 24)
    {
        var alerts = new List<IntegrationAlertItem>();
        TimeSpan window = TimeSpan.FromHours(Math.Clamp(warningHours, 1, 168));
        foreach (var q in quizzes)
        {
            TimeSpan remaining = q.ClosesAt - nowUtc;
            if (remaining <= TimeSpan.Zero || remaining > window) continue;
            bool urgent = remaining.TotalHours <= 6;
            string remText = remaining.TotalHours >= 1
                ? $"{Math.Floor(remaining.TotalHours)}h {remaining.Minutes}m left"
                : $"{Math.Max(1, (int)remaining.TotalMinutes)}m left";
            alerts.Add(new IntegrationAlertItem(
                $"moodle:{q.Id}",
                "moodle",
                "Moodle",
                urgent ? $"Closing Soon · {q.Title}" : $"Upcoming · {q.Title}",
                $"{q.CourseName} · Submission window closes in {remText}",
                q.ClosesAt,
                IsUrgent: urgent,
                ActionPayload: string.IsNullOrWhiteSpace(q.Url) ? null : $"url:{q.Url}",
                ActionLabel: "Open"));
        }
        return alerts;
    }
}

// ── 28. Microsoft Outlook Flagged Emails (Alerts) ───────────────────────────

public sealed record OutlookFlaggedEmail(
    string Id,
    string Subject,
    string FromName,
    DateTimeOffset? DueDate,
    string WebLink);

public static class OutlookFlaggedEngine
{
    public static IReadOnlyList<OutlookFlaggedEmail> ParseFlaggedMessagesJson(string? json)
    {
        var list = new List<OutlookFlaggedEmail>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("value", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return list;
            }
            foreach (var msg in arr.EnumerateArray())
            {
                string id = msg.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(id)) continue;
                string subject = msg.TryGetProperty("subject", out var sEl) ? sEl.GetString() ?? "(No Subject)" : "(No Subject)";
                string from = "Outlook";
                if (msg.TryGetProperty("from", out var fObj) && fObj.ValueKind == JsonValueKind.Object &&
                    fObj.TryGetProperty("emailAddress", out var ea) && ea.ValueKind == JsonValueKind.Object &&
                    ea.TryGetProperty("name", out var fn))
                {
                    from = fn.GetString() ?? "Outlook";
                }
                string link = msg.TryGetProperty("webLink", out var wEl) ? wEl.GetString() ?? string.Empty : string.Empty;
                DateTimeOffset? due = null;
                if (msg.TryGetProperty("flag", out var flagObj) && flagObj.ValueKind == JsonValueKind.Object &&
                    flagObj.TryGetProperty("dueDateTime", out var dObj) && dObj.ValueKind == JsonValueKind.Object &&
                    dObj.TryGetProperty("dateTime", out var dtEl) &&
                    DateTimeOffset.TryParse(dtEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    due = parsed;
                }
                list.Add(new OutlookFlaggedEmail(id, subject, from, due, link));
            }
        }
        catch { }
        return list;
    }

    public static IReadOnlyList<IntegrationAlertItem> BuildReminderAlerts(
        IEnumerable<OutlookFlaggedEmail> emails,
        DateTimeOffset nowUtc)
    {
        return emails.Select(e => new IntegrationAlertItem(
            $"outlook:{e.Id}",
            "outlook",
            "Outlook",
            $"Flagged · {e.Subject}",
            e.DueDate.HasValue
                ? $"From {e.FromName} · Reminder due {e.DueDate.Value.ToLocalTime():MMM d, h:mm tt}"
                : $"From {e.FromName} · Flagged follow-up",
            e.DueDate ?? nowUtc,
            IsUrgent: e.DueDate.HasValue && e.DueDate.Value <= nowUtc.AddHours(2),
            ActionPayload: string.IsNullOrWhiteSpace(e.WebLink) ? null : $"url:{e.WebLink}",
            ActionLabel: "Open Thread")).ToList();
    }
}

// ── 29. Epic Games Launcher (Alerts) ────────────────────────────────────────

public sealed record EpicManifestItem(string AppName, string DisplayName, string AppVersionString, bool IsIncomplete);

public static class EpicGamesUpdateEngine
{
    public static EpicManifestItem? ParseManifestJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string app = root.TryGetProperty("AppName", out var aEl) ? aEl.GetString() ?? string.Empty : string.Empty;
            string name = root.TryGetProperty("DisplayName", out var nEl) ? nEl.GetString() ?? app : app;
            string ver = root.TryGetProperty("AppVersionString", out var vEl) ? vEl.GetString() ?? string.Empty : string.Empty;
            bool incomplete = root.TryGetProperty("bIsIncompleteInstall", out var incEl) && incEl.ValueKind == JsonValueKind.True;
            if (string.IsNullOrWhiteSpace(app)) return null;
            return new EpicManifestItem(app, name, ver, incomplete);
        }
        catch { return null; }
    }

    public static IReadOnlyList<IntegrationAlertItem> DetectFavoriteUpdatesFinished(
        IReadOnlyDictionary<string, EpicManifestItem> previousByApp,
        IEnumerable<EpicManifestItem> currentItems,
        IEnumerable<string> favoriteGameNames,
        DateTimeOffset nowUtc)
    {
        var favs = favoriteGameNames
            .Select(f => f.Trim())
            .Where(f => !string.IsNullOrEmpty(f))
            .ToList();

        var alerts = new List<IntegrationAlertItem>();
        foreach (var cur in currentItems)
        {
            if (cur.IsIncomplete) continue;
            bool isFav = favs.Count == 0 || favs.Any(f =>
                cur.DisplayName.Contains(f, StringComparison.OrdinalIgnoreCase) ||
                cur.AppName.Equals(f, StringComparison.OrdinalIgnoreCase));
            if (!isFav) continue;

            if (previousByApp.TryGetValue(cur.AppName, out var prev) &&
                (prev.IsIncomplete || !string.Equals(prev.AppVersionString, cur.AppVersionString, StringComparison.Ordinal)))
            {
                alerts.Add(new IntegrationAlertItem(
                    $"epic:{cur.AppName}:{cur.AppVersionString}",
                    "epic_games",
                    "Epic Games",
                    $"Update Finished · {cur.DisplayName}",
                    $"Version {cur.AppVersionString} is ready to launch.",
                    nowUtc,
                    IsUrgent: false,
                    ActionPayload: $"url:com.epicgames.launcher://apps/{Uri.EscapeDataString(cur.AppName)}?action=launch&silent=true",
                    ActionLabel: "Launch"));
            }
        }
        return alerts;
    }
}

// ── 30. Adobe Media Encoder (Alerts) ────────────────────────────────────────

public sealed record MediaEncoderExportEntry(string OutputFileName, string Status, string Reason);

public static class AdobeMediaEncoderEngine
{
    private static readonly Regex OutputFileRegex = new(@"Output File:\s*(?<path>.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static IReadOnlyList<MediaEncoderExportEntry> ParseEncodingLog(string? logText)
    {
        var results = new List<MediaEncoderExportEntry>();
        if (string.IsNullOrWhiteSpace(logText)) return results;

        string currentFile = string.Empty;
        foreach (string rawLine in logText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            var m = OutputFileRegex.Match(line);
            if (m.Success)
            {
                currentFile = Path.GetFileName(m.Groups["path"].Value.Trim());
                continue;
            }
            if (line.Contains("Encoding Failed", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Export Error", StringComparison.OrdinalIgnoreCase))
            {
                string fname = string.IsNullOrEmpty(currentFile) ? "Unknown export" : currentFile;
                results.Add(new MediaEncoderExportEntry(fname, "Failed", line));
            }
            else if (line.Contains("File Successfully Encoded", StringComparison.OrdinalIgnoreCase))
            {
                string fname = string.IsNullOrEmpty(currentFile) ? "Export" : currentFile;
                results.Add(new MediaEncoderExportEntry(fname, "Encoded", "Completed"));
            }
        }
        return results;
    }

    public static IReadOnlyList<IntegrationAlertItem> BuildFailedExportAlerts(
        IEnumerable<MediaEncoderExportEntry> entries,
        DateTimeOffset nowUtc)
    {
        return entries
            .Where(e => e.Status.Equals("Failed", StringComparison.OrdinalIgnoreCase))
            .Select(e => new IntegrationAlertItem(
                $"ame:fail:{e.OutputFileName}",
                "media_encoder",
                "Media Encoder",
                $"Export Failed · {e.OutputFileName}",
                e.Reason,
                nowUtc,
                IsUrgent: true))
            .ToList();
    }
}

// ── 31. IntelliJ IDEA / Gradle (Alerts) ─────────────────────────────────────

public sealed record GradleBuildSummary(
    string Status,
    int CompletedTasks,
    int TotalTasks,
    string? FirstFailingTestName,
    string? FirstFailingFilePath,
    int FirstFailingLine);

public static class IntelliJGradleEngine
{
    public static GradleBuildSummary? ParseJUnitXml(string? xmlContent, string? projectRoot = null)
    {
        if (string.IsNullOrWhiteSpace(xmlContent)) return null;
        try
        {
            var doc = XDocument.Parse(xmlContent);
            var suite = doc.Root;
            if (suite is null) return null;
            int total = int.TryParse(suite.Attribute("tests")?.Value, out int t) ? t : 0;
            int failures = int.TryParse(suite.Attribute("failures")?.Value, out int f) ? f : 0;
            int errors = int.TryParse(suite.Attribute("errors")?.Value, out int e) ? e : 0;

            var failedCase = suite.Descendants("testcase")
                .FirstOrDefault(tc => tc.Element("failure") is not null || tc.Element("error") is not null);
            if (failedCase is null && failures == 0 && errors == 0)
            {
                return new GradleBuildSummary("Passed", total, total, null, null, 1);
            }

            string testName = failedCase?.Attribute("name")?.Value ?? "FailingTest";
            string className = failedCase?.Attribute("classname")?.Value ?? string.Empty;
            string failureText = failedCase?.Element("failure")?.Value ?? failedCase?.Element("error")?.Value ?? string.Empty;
            int line = 1;
            var lineMatch = Regex.Match(failureText, @":(?<ln>\d+)\)");
            if (lineMatch.Success && int.TryParse(lineMatch.Groups["ln"].Value, out int parsedLine))
            {
                line = parsedLine;
            }

            string? filePath = null;
            if (!string.IsNullOrWhiteSpace(className))
            {
                string rel = className.Replace('.', Path.DirectorySeparatorChar) + ".java";
                filePath = string.IsNullOrWhiteSpace(projectRoot)
                    ? rel
                    : Path.Combine(projectRoot.Trim(), "src", "test", "java", rel);
            }

            return new GradleBuildSummary("Failed", total, total, $"{className}.{testName}".Trim('.'), filePath, line);
        }
        catch { return null; }
    }

    public static string BuildIdeaOpenUri(string filePath, int line = 1)
    {
        return $"idea://open?file={Uri.EscapeDataString(filePath)}&line={Math.Max(1, line)}";
    }

    public static IntegrationAlertItem? BuildAlert(GradleBuildSummary? summary, DateTimeOffset nowUtc)
    {
        if (summary is null || !summary.Status.Equals("Failed", StringComparison.OrdinalIgnoreCase)) return null;
        string? action = !string.IsNullOrWhiteSpace(summary.FirstFailingFilePath)
            ? $"url:{BuildIdeaOpenUri(summary.FirstFailingFilePath, summary.FirstFailingLine)}"
            : null;
        return new IntegrationAlertItem(
            $"intellij:fail:{summary.FirstFailingTestName}",
            "intellij",
            "IntelliJ IDEA",
            $"Gradle Test Failed · {summary.FirstFailingTestName}",
            $"Line {summary.FirstFailingLine} · Click to jump to failing test in IDE",
            nowUtc,
            IsUrgent: true,
            ActionPayload: action,
            ActionLabel: "Open in IDE");
    }
}
