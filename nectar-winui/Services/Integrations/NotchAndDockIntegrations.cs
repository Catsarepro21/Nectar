using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nectar.WinUI.Services.Integrations;

// ── 1. Spotify Connect (Media) ──────────────────────────────────────────────

public sealed record SpotifyConnectDevice(
    string Id,
    string Name,
    string Type,
    bool IsActive,
    int? VolumePercent);

public static class SpotifyConnectEngine
{
    public static IReadOnlyList<SpotifyConnectDevice> ParseDevicesJson(string? json)
    {
        var list = new List<SpotifyConnectDevice>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("devices", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return list;
            }
            foreach (var item in arr.EnumerateArray())
            {
                string id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                string name = item.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;
                string type = item.TryGetProperty("type", out var typeEl) ? typeEl.GetString() ?? "Speaker" : "Speaker";
                bool active = item.TryGetProperty("is_active", out var actEl) && actEl.ValueKind == JsonValueKind.True;
                int? vol = item.TryGetProperty("volume_percent", out var volEl) && volEl.ValueKind == JsonValueKind.Number
                    ? volEl.GetInt32()
                    : null;
                list.Add(new SpotifyConnectDevice(id, name, type, active, vol));
            }
        }
        catch { }
        return list;
    }

    public static string BuildTransferPlaybackPayload(string deviceId, bool ensurePlaying = true)
    {
        return JsonSerializer.Serialize(new
        {
            device_ids = new[] { (deviceId ?? string.Empty).Trim() },
            play = ensurePlaying
        });
    }
}

// ── 2. Jellyfin (Notch) ─────────────────────────────────────────────────────

public sealed record JellyfinSessionInfo(
    string SessionId,
    string UserName,
    string ClientName,
    string NowPlayingTitle,
    bool IsTranscoding,
    string TranscodeReason);

public static class JellyfinSessionEngine
{
    public static IReadOnlyList<JellyfinSessionInfo> ParseSessionsJson(string? json)
    {
        var list = new List<JellyfinSessionInfo>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
            foreach (var s in doc.RootElement.EnumerateArray())
            {
                if (!s.TryGetProperty("NowPlayingItem", out var item) || item.ValueKind != JsonValueKind.Object)
                {
                    continue; // Only include active streams
                }
                string id = s.TryGetProperty("Id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                string user = s.TryGetProperty("UserName", out var uEl) ? uEl.GetString() ?? "User" : "User";
                string client = s.TryGetProperty("Client", out var cEl) ? cEl.GetString() ?? "Client" : "Client";
                string title = item.TryGetProperty("Name", out var tEl) ? tEl.GetString() ?? "Playing" : "Playing";

                bool isTranscoding = false;
                string reason = "Direct Play";
                if (s.TryGetProperty("PlayState", out var ps) && ps.ValueKind == JsonValueKind.Object &&
                    ps.TryGetProperty("PlayMethod", out var pm) &&
                    string.Equals(pm.GetString(), "Transcode", StringComparison.OrdinalIgnoreCase))
                {
                    isTranscoding = true;
                }
                if (s.TryGetProperty("TranscodingInfo", out var ti) && ti.ValueKind == JsonValueKind.Object)
                {
                    isTranscoding = true;
                    string vc = ti.TryGetProperty("VideoCodec", out var vcEl) ? vcEl.GetString() ?? "" : "";
                    string ac = ti.TryGetProperty("AudioCodec", out var acEl) ? acEl.GetString() ?? "" : "";
                    reason = !string.IsNullOrWhiteSpace(vc) || !string.IsNullOrWhiteSpace(ac)
                        ? $"Transcoding ({vc}/{ac})".Trim('/')
                        : "Transcoding";
                }
                else if (isTranscoding)
                {
                    reason = "Transcoding";
                }

                list.Add(new JellyfinSessionInfo(id, user, client, title, isTranscoding, reason));
            }
        }
        catch { }
        return list;
    }

    public static LiveIntegrationActivity? BuildNotchActivity(IReadOnlyList<JellyfinSessionInfo> sessions)
    {
        if (sessions.Count == 0) return null;
        int transcoding = sessions.Count(s => s.IsTranscoding);
        string detail = transcoding > 0
            ? $"{sessions.Count} active · {transcoding} transcoding"
            : $"{sessions.Count} active · Direct Play";
        return new LiveIntegrationActivity(
            "jellyfin",
            "Jellyfin",
            detail,
            IntegrationSurface.Notch,
            Priority: transcoding > 0 ? 85 : 55,
            IsWarning: transcoding > 0);
    }
}

// ── 3. Zoom Workplace (Notch) ───────────────────────────────────────────────

public sealed record ZoomCallState(
    bool InMeeting,
    bool IsMuted,
    bool IsScreenSharing,
    string MeetingTitle);

public static class ZoomWorkplaceEngine
{
    public static ZoomCallState EvaluateFromWindowTitles(IEnumerable<string>? windowTitles, bool lastKnownMuted = false)
    {
        if (windowTitles is null) return new ZoomCallState(false, false, false, string.Empty);
        bool inMeeting = false;
        bool sharing = false;
        string title = string.Empty;

        foreach (string raw in windowTitles)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string t = raw.Trim();
            if (t.Contains("Zoom Meeting", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("Zoom Workplace - Meeting", StringComparison.OrdinalIgnoreCase))
            {
                inMeeting = true;
                if (string.IsNullOrEmpty(title)) title = t;
            }
            if (t.Contains("Zoom Sharing", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("You are screen sharing", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("as_toolbar", StringComparison.OrdinalIgnoreCase))
            {
                inMeeting = true;
                sharing = true;
            }
        }

        return new ZoomCallState(inMeeting, inMeeting && lastKnownMuted, sharing, title);
    }

    public static LiveIntegrationActivity? BuildNotchActivity(ZoomCallState state)
    {
        if (!state.InMeeting) return null;
        string muteBadge = state.IsMuted ? "Muted" : "Mic Live";
        string detail = state.IsScreenSharing
            ? $"{muteBadge} · Screen Sharing"
            : muteBadge;
        return new LiveIntegrationActivity(
            "zoom",
            "Zoom",
            detail,
            IntegrationSurface.Notch,
            Priority: state.IsScreenSharing ? 98 : 90,
            IsWarning: state.IsScreenSharing,
            ActionPayload: "integration:zoom:toggle_mute",
            ActionLabel: state.IsMuted ? "Unmute" : "Mute");
    }
}

// ── 4. Microsoft To Do (Notch) ──────────────────────────────────────────────

public sealed record MsTodoTaskItem(
    string Id,
    string ListId,
    string Title,
    bool IsCompleted,
    DateTimeOffset? DueDate);

public static class MicrosoftTodoEngine
{
    public static IReadOnlyList<MsTodoTaskItem> ParseTasksJson(string? json, string listId = "default")
    {
        var list = new List<MsTodoTaskItem>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("value", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return list;
            }
            foreach (var item in arr.EnumerateArray())
            {
                string id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                string title = item.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) continue;
                string status = item.TryGetProperty("status", out var stEl) ? stEl.GetString() ?? string.Empty : string.Empty;
                bool completed = status.Equals("completed", StringComparison.OrdinalIgnoreCase);

                DateTimeOffset? due = null;
                if (item.TryGetProperty("dueDateTime", out var dObj) && dObj.ValueKind == JsonValueKind.Object &&
                    dObj.TryGetProperty("dateTime", out var dtEl) &&
                    DateTimeOffset.TryParse(dtEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDue))
                {
                    due = parsedDue;
                }

                list.Add(new MsTodoTaskItem(id, listId, title, completed, due));
            }
        }
        catch { }
        return list;
    }

    public static string BuildCompleteTaskPayload() => "{\"status\":\"completed\"}";

    public static LiveIntegrationActivity? BuildNotchActivity(IReadOnlyList<MsTodoTaskItem> myDayTasks)
    {
        var open = myDayTasks.Where(t => !t.IsCompleted).ToList();
        if (open.Count == 0) return null;
        string first = open[0].Title.Length > 26 ? open[0].Title[..25] + "…" : open[0].Title;
        string detail = open.Count == 1 ? first : $"{first} (+{open.Count - 1})";
        return new LiveIntegrationActivity(
            "ms_todo",
            "My Day",
            detail,
            IntegrationSurface.Notch,
            Priority: 40,
            ActionPayload: $"integration:ms_todo:complete:{open[0].ListId}|{open[0].Id}",
            ActionLabel: "Done");
    }
}

// ── 5. Steam Downloads (Notch) ──────────────────────────────────────────────

public sealed record SteamDownloadState(
    string AppId,
    string Name,
    int StateFlags,
    long BytesDownloaded,
    long BytesToDownload,
    bool IsDownloading,
    bool IsReadyToPlay)
{
    public long RemainingBytes => Math.Max(0, BytesToDownload - BytesDownloaded);
    public double ProgressPercent => BytesToDownload > 0
        ? Math.Clamp((double)BytesDownloaded / BytesToDownload * 100.0, 0, 100)
        : (IsReadyToPlay ? 100.0 : 0.0);
}

public static class SteamDownloadEngine
{
    private static readonly Regex AcfKeyValueRegex = new(
        "\"(?<k>[^\"]+)\"\\s+\"(?<v>[^\"]*)\"",
        RegexOptions.Compiled);

    /// <summary>
    /// Parses a Steam appmanifest_*.acf VDF file without requiring any Steam Web API key.
    /// StateFlags bit 4 = FullyInstalled, bit 2 = UpdateRequired, bit 1024 = UpdateRunning.
    /// </summary>
    public static SteamDownloadState? ParseAppManifestAcf(string? acfContent)
    {
        if (string.IsNullOrWhiteSpace(acfContent)) return null;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in AcfKeyValueRegex.Matches(acfContent))
        {
            string k = m.Groups["k"].Value;
            if (!map.ContainsKey(k)) map[k] = m.Groups["v"].Value;
        }

        if (!map.TryGetValue("appid", out string? appId) || string.IsNullOrWhiteSpace(appId)) return null;
        string name = map.TryGetValue("name", out string? n) && !string.IsNullOrWhiteSpace(n) ? n : $"App {appId}";
        int flags = map.TryGetValue("StateFlags", out string? sf) && int.TryParse(sf, NumberStyles.Integer, CultureInfo.InvariantCulture, out int f) ? f : 0;
        long downloaded = map.TryGetValue("BytesDownloaded", out string? bd) && long.TryParse(bd, NumberStyles.Integer, CultureInfo.InvariantCulture, out long d) ? d : 0;
        long toDownload = map.TryGetValue("BytesToDownload", out string? bt) && long.TryParse(bt, NumberStyles.Integer, CultureInfo.InvariantCulture, out long t) ? t : 0;

        bool isDownloading = (flags & 1024) != 0 || (toDownload > 0 && downloaded < toDownload);
        bool isReady = (flags == 4) || ((flags & 4) != 0 && !isDownloading);
        return new SteamDownloadState(appId, name, flags, downloaded, toDownload, isDownloading, isReady);
    }

    public static IReadOnlyList<SteamDownloadState> DetectNewlyReadyGames(
        IReadOnlyDictionary<string, SteamDownloadState> previousStates,
        IEnumerable<SteamDownloadState> currentStates)
    {
        var ready = new List<SteamDownloadState>();
        foreach (var cur in currentStates)
        {
            if (cur.IsReadyToPlay &&
                previousStates.TryGetValue(cur.AppId, out var prev) &&
                prev.IsDownloading)
            {
                ready.Add(cur);
            }
        }
        return ready;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1_073_741_824L) return $"{bytes / 1_073_741_824.0:F1} GB";
        if (bytes >= 1_048_576L) return $"{bytes / 1_048_576.0:F0} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }

    public static LiveIntegrationActivity? BuildNotchActivity(IEnumerable<SteamDownloadState> states)
    {
        var active = states.FirstOrDefault(s => s.IsDownloading);
        if (active is null) return null;
        return new LiveIntegrationActivity(
            "steam",
            $"Steam · {active.Name}",
            $"{active.ProgressPercent:F0}% · {FormatBytes(active.RemainingBytes)} left",
            IntegrationSurface.Notch,
            Priority: 72,
            ActionPayload: $"url:steam://open/downloads",
            ActionLabel: "Downloads");
    }
}

// ── 6. Blender Render (Notch) ───────────────────────────────────────────────

public sealed record BlenderRenderStatus(
    int CurrentFrame,
    int? TotalFrames,
    string Elapsed,
    string Remaining,
    bool IsRendering);

public static class BlenderRenderEngine
{
    private static readonly Regex BlenderFrameLineRegex = new(
        @"Fra:(?<fra>\d+).*?Time:(?<elapsed>[0-9:\.]+)(?:.*?Remaining:(?<rem>[0-9:\.]+))?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static BlenderRenderStatus? ParseRenderLog(string? logText, int? totalFramesHint = null)
    {
        if (string.IsNullOrWhiteSpace(logText)) return null;

        // Also accept structured JSON sidecar: {"frame":42,"totalFrames":250,"elapsed":"01:20","remaining":"04:10","rendering":true}
        string trimmed = logText.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                int f = root.TryGetProperty("frame", out var fEl) ? fEl.GetInt32() : 0;
                int? tf = root.TryGetProperty("totalFrames", out var tfEl) && tfEl.ValueKind == JsonValueKind.Number ? tfEl.GetInt32() : totalFramesHint;
                string el = root.TryGetProperty("elapsed", out var elEl) ? elEl.GetString() ?? "00:00" : "00:00";
                string rem = root.TryGetProperty("remaining", out var rEl) ? rEl.GetString() ?? "--:--" : "--:--";
                bool active = !root.TryGetProperty("rendering", out var actEl) || actEl.ValueKind == JsonValueKind.True;
                return new BlenderRenderStatus(f, tf, el, rem, active);
            }
            catch { }
        }

        Match? last = null;
        foreach (Match m in BlenderFrameLineRegex.Matches(logText)) last = m;
        if (last is null) return null;

        int frame = int.Parse(last.Groups["fra"].Value, CultureInfo.InvariantCulture);
        string elapsed = last.Groups["elapsed"].Value;
        string remaining = last.Groups["rem"].Success ? last.Groups["rem"].Value : "--:--";
        bool finished = logText.Contains("Blender quit", StringComparison.OrdinalIgnoreCase);
        return new BlenderRenderStatus(frame, totalFramesHint, elapsed, remaining, !finished);
    }

    public static LiveIntegrationActivity? BuildNotchActivity(BlenderRenderStatus? status)
    {
        if (status is null || !status.IsRendering) return null;
        string frameText = status.TotalFrames is > 0
            ? $"Frame {status.CurrentFrame}/{status.TotalFrames}"
            : $"Frame {status.CurrentFrame}";
        return new LiveIntegrationActivity(
            "blender",
            "Blender Render",
            $"{frameText} · {status.Elapsed} (ETA {status.Remaining})",
            IntegrationSurface.Notch,
            Priority: 78);
    }
}

// ── 7. DaVinci Resolve (Notch) ──────────────────────────────────────────────

public sealed record ResolveRenderStatus(
    string JobName,
    double ProgressPercent,
    string Eta,
    string OutputFilePath,
    bool IsCompleted);

public static class DaVinciResolveEngine
{
    public static ResolveRenderStatus? ParseStatusJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string job = root.TryGetProperty("jobName", out var jEl) ? jEl.GetString() ?? "Timeline" : "Timeline";
            double pct = root.TryGetProperty("progress", out var pEl) && pEl.ValueKind == JsonValueKind.Number ? pEl.GetDouble() : 0;
            string eta = root.TryGetProperty("eta", out var eEl) ? eEl.GetString() ?? "--:--" : "--:--";
            string outPath = root.TryGetProperty("outputPath", out var oEl) ? oEl.GetString() ?? string.Empty : string.Empty;
            bool done = (root.TryGetProperty("completed", out var cEl) && cEl.ValueKind == JsonValueKind.True) || pct >= 100.0;
            return new ResolveRenderStatus(job, Math.Clamp(pct, 0, 100), eta, outPath, done);
        }
        catch { return null; }
    }

    public static LiveIntegrationActivity? BuildNotchActivity(ResolveRenderStatus? status)
    {
        if (status is null) return null;
        if (status.IsCompleted)
        {
            return new LiveIntegrationActivity(
                "davinci_resolve",
                $"Resolve Done · {status.JobName}",
                "Render complete · Ready to review",
                IntegrationSurface.Notch,
                Priority: 82,
                ActionPayload: string.IsNullOrWhiteSpace(status.OutputFilePath) ? null : $"openfile:{status.OutputFilePath}",
                ActionLabel: "Review");
        }
        return new LiveIntegrationActivity(
            "davinci_resolve",
            $"Resolve · {status.JobName}",
            $"{status.ProgressPercent:F0}% · ETA {status.Eta}",
            IntegrationSurface.Notch,
            Priority: 76);
    }
}

// ── 8. Pi-hole (Notch) ──────────────────────────────────────────────────────

public sealed record PiHoleSummary(
    long BlockedQueriesToday,
    double PercentBlocked,
    IReadOnlyList<string> TopBlockedDomains);

public static class PiHoleEngine
{
    /// <summary>
    /// Supports both Pi-hole v6 (/api/stats/summary + /api/stats/top_domains)
    /// and Pi-hole v5 (/admin/api.php?summaryRaw + topItems).
    /// </summary>
    public static PiHoleSummary? ParseSummaryJson(string? summaryJson, string? topDomainsJson = null)
    {
        if (string.IsNullOrWhiteSpace(summaryJson)) return null;
        try
        {
            long blocked = 0;
            double pct = 0;
            using (var doc = JsonDocument.Parse(summaryJson))
            {
                var root = doc.RootElement;
                // v6: { "queries": { "blocked": 1234, "percent_blocked": 24.5 } }
                if (root.TryGetProperty("queries", out var qObj) && qObj.ValueKind == JsonValueKind.Object)
                {
                    if (qObj.TryGetProperty("blocked", out var bEl) && bEl.ValueKind == JsonValueKind.Number) blocked = bEl.GetInt64();
                    if (qObj.TryGetProperty("percent_blocked", out var pEl) && pEl.ValueKind == JsonValueKind.Number) pct = pEl.GetDouble();
                }
                else
                {
                    // v5: { "ads_blocked_today": 1234, "ads_percentage_today": 24.5 }
                    if (root.TryGetProperty("ads_blocked_today", out var bEl) && bEl.ValueKind == JsonValueKind.Number) blocked = bEl.GetInt64();
                    if (root.TryGetProperty("ads_percentage_today", out var pEl) && pEl.ValueKind == JsonValueKind.Number) pct = pEl.GetDouble();
                }
            }

            var top = new List<string>();
            if (!string.IsNullOrWhiteSpace(topDomainsJson))
            {
                using var tDoc = JsonDocument.Parse(topDomainsJson);
                var tr = tDoc.RootElement;
                if (tr.TryGetProperty("domains", out var dArr) && dArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var d in dArr.EnumerateArray().Take(3))
                    {
                        if (d.TryGetProperty("domain", out var domEl) && !string.IsNullOrWhiteSpace(domEl.GetString()))
                        {
                            top.Add(domEl.GetString()!);
                        }
                    }
                }
                else if (tr.TryGetProperty("top_ads", out var taObj) && taObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in taObj.EnumerateObject().Take(3))
                    {
                        top.Add(prop.Name);
                    }
                }
            }

            return new PiHoleSummary(blocked, pct, top);
        }
        catch { return null; }
    }

    public static LiveIntegrationActivity? BuildNotchActivity(PiHoleSummary? summary)
    {
        if (summary is null) return null;
        string topSuffix = summary.TopBlockedDomains.Count > 0 ? $" · {summary.TopBlockedDomains[0]}" : string.Empty;
        return new LiveIntegrationActivity(
            "pihole",
            "Pi-hole",
            $"{summary.BlockedQueriesToday:N0} blocked ({summary.PercentBlocked:F1}%){topSuffix}",
            IntegrationSurface.Notch,
            Priority: 35);
    }
}

// ── 9. OctoPrint (Notch) ────────────────────────────────────────────────────

public sealed record OctoPrintJobStatus(
    string State,
    string FileName,
    double CompletionPercent,
    int? CurrentLayer,
    int? TotalLayers,
    int? PrintTimeLeftSeconds)
{
    public bool IsPrinting => State.Contains("Printing", StringComparison.OrdinalIgnoreCase);
    public bool IsPaused => State.Contains("Paused", StringComparison.OrdinalIgnoreCase) ||
                            State.Contains("Pausing", StringComparison.OrdinalIgnoreCase);
}

public static class OctoPrintEngine
{
    public static OctoPrintJobStatus? ParseJobJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string state = root.TryGetProperty("state", out var stEl) ? stEl.GetString() ?? "Offline" : "Offline";
            string file = string.Empty;
            if (root.TryGetProperty("job", out var job) && job.ValueKind == JsonValueKind.Object &&
                job.TryGetProperty("file", out var fObj) && fObj.ValueKind == JsonValueKind.Object &&
                fObj.TryGetProperty("name", out var nEl))
            {
                file = nEl.GetString() ?? string.Empty;
            }

            double pct = 0;
            int? left = null;
            int? curLayer = null;
            int? totalLayers = null;
            if (root.TryGetProperty("progress", out var prog) && prog.ValueKind == JsonValueKind.Object)
            {
                if (prog.TryGetProperty("completion", out var cEl) && cEl.ValueKind == JsonValueKind.Number) pct = cEl.GetDouble();
                if (prog.TryGetProperty("printTimeLeft", out var lEl) && lEl.ValueKind == JsonValueKind.Number) left = lEl.GetInt32();
            }
            if (root.TryGetProperty("layer", out var layerObj) && layerObj.ValueKind == JsonValueKind.Object)
            {
                if (layerObj.TryGetProperty("current", out var cl) && cl.ValueKind == JsonValueKind.Number) curLayer = cl.GetInt32();
                if (layerObj.TryGetProperty("total", out var tl) && tl.ValueKind == JsonValueKind.Number) totalLayers = tl.GetInt32();
            }

            return new OctoPrintJobStatus(state, file, Math.Clamp(pct, 0, 100), curLayer, totalLayers, left);
        }
        catch { return null; }
    }

    public static IntegrationAlertItem? DetectStateTransitionAlert(
        OctoPrintJobStatus? previous,
        OctoPrintJobStatus? current,
        DateTimeOffset now)
    {
        if (previous is null || current is null) return null;
        if (previous.IsPrinting && current.IsPaused)
        {
            return new IntegrationAlertItem(
                $"octoprint:paused:{current.FileName}",
                "octoprint",
                "OctoPrint",
                "3D Print Paused",
                string.IsNullOrWhiteSpace(current.FileName) ? "Printer paused." : $"{current.FileName} paused at {current.CompletionPercent:F0}%.",
                now,
                IsUrgent: true);
        }
        if ((previous.IsPrinting || previous.IsPaused) &&
            !current.IsPrinting && !current.IsPaused &&
            current.CompletionPercent >= 99.5)
        {
            return new IntegrationAlertItem(
                $"octoprint:done:{current.FileName}",
                "octoprint",
                "OctoPrint",
                "3D Print Finished",
                string.IsNullOrWhiteSpace(current.FileName) ? "Print job completed." : $"{current.FileName} finished.",
                now,
                IsUrgent: false);
        }
        return null;
    }

    public static LiveIntegrationActivity? BuildNotchActivity(OctoPrintJobStatus? status)
    {
        if (status is null || (!status.IsPrinting && !status.IsPaused)) return null;
        string layerStr = status.CurrentLayer is > 0 && status.TotalLayers is > 0
            ? $"L{status.CurrentLayer}/{status.TotalLayers} · "
            : string.Empty;
        string statePrefix = status.IsPaused ? "Paused · " : string.Empty;
        return new LiveIntegrationActivity(
            "octoprint",
            "OctoPrint",
            $"{statePrefix}{layerStr}{status.CompletionPercent:F0}%",
            IntegrationSurface.Notch,
            Priority: status.IsPaused ? 92 : 74,
            IsWarning: status.IsPaused);
    }
}

// ── 10. Quizlet (Dock) ──────────────────────────────────────────────────────

public sealed record QuizletPinnedSet(
    string SetId,
    string Title,
    string LastMode,
    string ResumeUrl);

public static class QuizletDockEngine
{
    private static readonly Regex SetIdRegex = new(
        @"quizlet\.com/(?:[a-z]{2}/)?(?<id>\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> ValidModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "flashcards", "learn", "write", "spell", "test", "match"
    };

    public static QuizletPinnedSet? BuildPinnedSet(string? setUrl, string? customTitle, string? lastMode)
    {
        if (string.IsNullOrWhiteSpace(setUrl)) return null;
        var m = SetIdRegex.Match(setUrl.Trim());
        if (!m.Success) return null;

        string id = m.Groups["id"].Value;
        string mode = !string.IsNullOrWhiteSpace(lastMode) && ValidModes.Contains(lastMode.Trim())
            ? lastMode.Trim().ToLowerInvariant()
            : "flashcards";
        string title = string.IsNullOrWhiteSpace(customTitle) ? $"Quizlet Set {id}" : customTitle.Trim();
        string resumeUrl = $"https://quizlet.com/{id}/{mode}";
        return new QuizletPinnedSet(id, title, mode, resumeUrl);
    }
}

// ── 11. Xbox App (Dock) ─────────────────────────────────────────────────────

public sealed record XboxInstallProgress(
    string GameTitle,
    double ProgressPercent,
    bool IsInstalling);

public static class XboxDockEngine
{
    public static IReadOnlyList<XboxInstallProgress> ParseInstallStatusJson(string? json)
    {
        var list = new List<XboxInstallProgress>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                string title = item.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(title)) continue;
                double pct = item.TryGetProperty("progress", out var pEl) && pEl.ValueKind == JsonValueKind.Number ? pEl.GetDouble() : 0;
                bool active = !item.TryGetProperty("installing", out var iEl) || iEl.ValueKind == JsonValueKind.True;
                list.Add(new XboxInstallProgress(title, Math.Clamp(pct, 0, 100), active && pct < 100.0));
            }
        }
        catch { }
        return list;
    }
}
