using Nectar.WinUI.Services.Integrations;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave25IntegrationsTests
{
    [Fact]
    public void IntegrationCatalog_RegistersAll31RequestedApps_WithUniqueIds()
    {
        Assert.Equal(31, IntegrationCatalog.All.Count);
        var ids = IntegrationCatalog.All.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(31, ids.Count);

        Assert.Equal(1, IntegrationCatalog.All.Count(x => x.Surface == IntegrationSurface.Media));
        Assert.Equal(8, IntegrationCatalog.All.Count(x => x.Surface == IntegrationSurface.Notch));
        Assert.Equal(4, IntegrationCatalog.All.Count(x => x.Surface == IntegrationSurface.Controls));
        Assert.Equal(7, IntegrationCatalog.All.Count(x => x.Surface == IntegrationSurface.Spotlight));
        Assert.Equal(4, IntegrationCatalog.All.Count(x => x.Surface == IntegrationSurface.Drop));
        Assert.Equal(5, IntegrationCatalog.All.Count(x => x.Surface == IntegrationSurface.Alerts));
        Assert.Equal(2, IntegrationCatalog.All.Count(x => x.Surface == IntegrationSurface.Dock));
    }

    [Fact]
    public void ZeroClutter_BudgetNotchActivities_CapsToThreeAndRanksWarningsFirst()
    {
        var items = new[]
        {
            new LiveIntegrationActivity("pihole", "Pi-hole", "1,200 blocked", IntegrationSurface.Notch, Priority: 35),
            new LiveIntegrationActivity("steam", "Steam", "64% · 2.1 GB left", IntegrationSurface.Notch, Priority: 72),
            new LiveIntegrationActivity("jellyfin", "Jellyfin", "1 transcoding", IntegrationSurface.Notch, Priority: 85, IsWarning: true),
            new LiveIntegrationActivity("zoom", "Zoom", "Mic Live · Screen Sharing", IntegrationSurface.Notch, Priority: 98, IsWarning: true),
            new LiveIntegrationActivity("blender", "Blender", "Frame 42/120", IntegrationSurface.Notch, Priority: 78)
        };

        var budgeted = IntegrationCatalog.BudgetNotchActivities(items, maxVisible: 3);
        Assert.Equal(3, budgeted.Visible.Count);
        Assert.Equal(2, budgeted.Overflow.Count);
        Assert.Equal("zoom", budgeted.Visible[0].IntegrationId);
        Assert.Equal("jellyfin", budgeted.Visible[1].IntegrationId);
        Assert.Equal("blender", budgeted.Visible[2].IntegrationId);
    }

    [Fact]
    public void ZeroClutter_ContextualDropTargets_SeparatesTextAndImageTargets()
    {
        var configs = new Dictionary<string, IntegrationConfigEntry>(StringComparer.OrdinalIgnoreCase)
        {
            ["whatsapp"] = new() { Enabled = true },
            ["notion"] = new() { Enabled = true },
            ["chatgpt"] = new() { Enabled = false },
            ["photoshop"] = new() { Enabled = true }
        };

        var textOnly = IntegrationCatalog.GetContextualDropTargets(configs, hasTextPayload: true, hasImagePayload: false);
        Assert.Equal(["whatsapp", "notion"], textOnly.Select(x => x.Id).ToArray());

        var imageOnly = IntegrationCatalog.GetContextualDropTargets(configs, hasTextPayload: false, hasImagePayload: true);
        Assert.Equal(["photoshop"], imageOnly.Select(x => x.Id).ToArray());
    }

    [Fact]
    public void SpotifyConnect_ParsesDevicesAndBuildsTransferPayload()
    {
        const string json = """
        {"devices":[{"id":"pc-1","name":"Desktop PC","type":"Computer","is_active":false,"volume_percent":75},
                    {"id":"ph-1","name":"iPhone 16","type":"Smartphone","is_active":true,"volume_percent":60}]}
        """;
        var devices = SpotifyConnectEngine.ParseDevicesJson(json);
        Assert.Equal(2, devices.Count);
        Assert.Equal("Desktop PC", devices[0].Name);

        string payload = SpotifyConnectEngine.BuildTransferPlaybackPayload("pc-1", ensurePlaying: true);
        Assert.Contains("\"pc-1\"", payload);
        Assert.Contains("\"play\":true", payload);
    }

    [Fact]
    public void Jellyfin_FlagsTranscodingSessions()
    {
        const string json = """
        [{"Id":"s1","UserName":"Rehan","Client":"Apple TV","NowPlayingItem":{"Name":"Dune"},"PlayState":{"PlayMethod":"Transcode"},"TranscodingInfo":{"VideoCodec":"h264","AudioCodec":"aac"}},
         {"Id":"s2","UserName":"Guest","Client":"Web","NowPlayingItem":{"Name":"Interstellar"},"PlayState":{"PlayMethod":"DirectPlay"}}]
        """;
        var sessions = JellyfinSessionEngine.ParseSessionsJson(json);
        Assert.Equal(2, sessions.Count);
        Assert.True(sessions[0].IsTranscoding);
        Assert.False(sessions[1].IsTranscoding);

        var act = JellyfinSessionEngine.BuildNotchActivity(sessions);
        Assert.NotNull(act);
        Assert.True(act!.IsWarning);
        Assert.Contains("1 transcoding", act.Detail);
    }

    [Fact]
    public void ZoomWorkplace_DetectsMeetingAndSeparateScreenSharingIndicator()
    {
        var state = ZoomWorkplaceEngine.EvaluateFromWindowTitles(["Zoom Meeting", "You are screen sharing"], lastKnownMuted: true);
        Assert.True(state.InMeeting);
        Assert.True(state.IsMuted);
        Assert.True(state.IsScreenSharing);

        var act = ZoomWorkplaceEngine.BuildNotchActivity(state);
        Assert.NotNull(act);
        Assert.Contains("Screen Sharing", act!.Detail);
        Assert.Equal("Unmute", act.ActionLabel);
    }

    [Fact]
    public void Steam_ParsesAppManifestAndDetectsReadyToPlayTransition()
    {
        const string downloadingAcf = """
        "AppState"
        {
            "appid" "1091500"
            "name" "Cyberpunk 2077"
            "StateFlags" "1026"
            "BytesDownloaded" "32212254720"
            "BytesToDownload" "64424509440"
        }
        """;
        const string readyAcf = """
        "AppState"
        {
            "appid" "1091500"
            "name" "Cyberpunk 2077"
            "StateFlags" "4"
            "BytesDownloaded" "64424509440"
            "BytesToDownload" "64424509440"
        }
        """;

        var dl = SteamDownloadEngine.ParseAppManifestAcf(downloadingAcf);
        Assert.NotNull(dl);
        Assert.True(dl!.IsDownloading);
        Assert.Equal(50.0, dl.ProgressPercent, 1);

        var done = SteamDownloadEngine.ParseAppManifestAcf(readyAcf);
        Assert.NotNull(done);
        Assert.True(done!.IsReadyToPlay);

        var newlyReady = SteamDownloadEngine.DetectNewlyReadyGames(new Dictionary<string, SteamDownloadState> { [dl.AppId] = dl }, [done]);
        Assert.Single(newlyReady);
        Assert.Equal("Cyberpunk 2077", newlyReady[0].Name);
    }

    [Fact]
    public void Blender_And_DaVinciResolve_ParseRenderProgress()
    {
        var bl = BlenderRenderEngine.ParseRenderLog("Fra:42 Mem:512.00M | Time:01:23.45 | Remaining:04:12.10 | Sample 64/128", totalFramesHint: 120);
        Assert.NotNull(bl);
        Assert.Equal(42, bl!.CurrentFrame);
        Assert.Equal("04:12.10", bl.Remaining);

        var res = DaVinciResolveEngine.ParseStatusJson("""{"jobName":"Cut_v3","progress":100,"eta":"00:00","outputPath":"C:\\Videos\\Cut_v3.mp4","completed":true}""");
        var resAct = DaVinciResolveEngine.BuildNotchActivity(res);
        Assert.NotNull(resAct);
        Assert.Equal("Review", resAct!.ActionLabel);
        Assert.StartsWith("openfile:", resAct.ActionPayload);
    }

    [Fact]
    public void PiHole_And_OctoPrint_ParseStatsAndTransitionAlerts()
    {
        var pihole = PiHoleEngine.ParseSummaryJson(
            """{"queries":{"blocked":4820,"percent_blocked":27.4}}""",
            """{"domains":[{"domain":"ads.example.com"}]}""");
        Assert.NotNull(pihole);
        Assert.Equal(4820, pihole!.BlockedQueriesToday);
        Assert.Contains("ads.example.com", pihole.TopBlockedDomains);

        var printing = OctoPrintEngine.ParseJobJson("""{"state":"Printing","job":{"file":{"name":"benchy.gcode"}},"progress":{"completion":62.0},"layer":{"current":90,"total":150}}""");
        var paused = OctoPrintEngine.ParseJobJson("""{"state":"Paused","job":{"file":{"name":"benchy.gcode"}},"progress":{"completion":62.0},"layer":{"current":90,"total":150}}""");
        var alert = OctoPrintEngine.DetectStateTransitionAlert(printing, paused, DateTimeOffset.UtcNow);
        Assert.NotNull(alert);
        Assert.True(alert!.IsUrgent);
        Assert.Contains("Paused", alert.Title);
    }

    [Fact]
    public void Quizlet_And_Xbox_DockEngines_Work()
    {
        var q = QuizletDockEngine.BuildPinnedSet("https://quizlet.com/987654321/ap-chem-flash-cards/", "AP Chem Unit 4", "learn");
        Assert.NotNull(q);
        Assert.Equal("https://quizlet.com/987654321/learn", q!.ResumeUrl);

        var xbox = XboxDockEngine.ParseInstallStatusJson("""[{"title":"Forza Horizon 5","progress":43.5,"installing":true}]""");
        Assert.Single(xbox);
        Assert.True(xbox[0].IsInstalling);
    }

    [Fact]
    public void Obsidian_AppendsTimestampedThoughtToDailyNote()
    {
        string tempVault = Path.Combine(Path.GetTempPath(), $"nectar-obs-{Guid.NewGuid():N}");
        try
        {
            var now = new DateTimeOffset(2026, 12, 25, 14, 35, 0, TimeSpan.Zero);
            var res = ObsidianDailyNoteEngine.AppendTimestampedThought(tempVault, "Daily", "Test rocket fin fillet", now);
            Assert.True(res.Success);
            Assert.True(File.Exists(res.DailyNotePath));
            string content = File.ReadAllText(res.DailyNotePath);
            Assert.Contains("- 14:35 Test rocket fin fillet", content);
        }
        finally
        {
            if (Directory.Exists(tempVault)) Directory.Delete(tempVault, recursive: true);
        }
    }

    [Fact]
    public void Todoist_GoogleTasks_GoogleCalendar_Figma_UnityHub_SpotlightEngines_Work()
    {
        var todo = TodoistQuickCaptureEngine.ParseOneLine("Order MOSFETs #Hardware tomorrow p1");
        Assert.Equal("Order MOSFETs", todo.Content);
        Assert.Equal("Hardware", todo.ProjectName);
        Assert.Equal("tomorrow", todo.DueString);
        Assert.Equal(4, todo.ApiPriority);

        var gtask = GoogleTasksSpotlightEngine.ParseCapture("@School Submit lab report", "From canvas page", "@default");
        Assert.Equal("School", gtask.ListNameOrId);
        Assert.Equal("Submit lab report", gtask.Title);

        var cal = GoogleCalendarSpotlightEngine.ParseEventCommand("Design Review tomorrow 3pm with alex@example.com", new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        Assert.Equal("Design Review", cal.Title);
        Assert.Equal(15, cal.Start.Hour);
        Assert.Contains("alex@example.com", cal.Guests);
        Assert.Contains("add=alex%40example.com", GoogleCalendarSpotlightEngine.BuildWebTemplateUrl(cal));

        var pins = FigmaSpotlightEngine.ParsePinnedFrames("Hero Frame | https://www.figma.com/design/ABC123/Nectar?node-id=12-34");
        Assert.Single(pins);
        Assert.Equal("12-34", pins[0].NodeId);

        var unityProjects = UnityHubSpotlightEngine.ParseProjectsJson(
            """{"data":{"C:\\Proj\\Game":{"title":"Game","path":"C:\\Proj\\Game","version":"6000.0.23f1"}}}""",
            new Dictionary<string, string>());
        Assert.Single(unityProjects);
        Assert.False(unityProjects[0].IsEditorInstalled);
        Assert.Equal("unityhub://6000.0.23f1", unityProjects[0].InstallDeepLink);
    }

    [Fact]
    public void Slack_Obs_Premiere_Godot_ControlsEngines_Work()
    {
        string slackSet = SlackFocusStatusEngine.BuildSetFocusStatusPayload("Deep Work", ":dart:", new DateTimeOffset(2026, 12, 25, 16, 0, 0, TimeSpan.Zero));
        Assert.Contains("Deep Work", slackSet);
        Assert.Contains("status_expiration", slackSet);

        string obsAuth = ObsReplayBufferEngine.ComputeAuthResponse("secret", "salt", "challenge");
        Assert.False(string.IsNullOrWhiteSpace(obsAuth));
        Assert.Equal("Replay_2026-12-25.mkv", ObsReplayBufferEngine.ParseSavedReplayFilename("""{"d":{"responseData":{"savedReplayPath":"C:\\Clips\\Replay_2026-12-25.mkv"}}}"""));

        string jsx = PremiereMarkerEngine.BuildMarkerExtendScript("Cut Here", "Cyan");
        Assert.Contains("createMarker", jsx);
        Assert.Contains("Cut Here", jsx);

        var gd = GodotControlEngine.ParsePluginResponseJson("""{"ok":false,"scene":"res://main.tscn","errors":["res://player.gd:42 - Parse Error"]}""");
        Assert.False(gd.Ok);
        Assert.Single(gd.ScriptErrors);
    }

    [Fact]
    public void Drop_And_Alerts_Engines_WorkEndToEnd()
    {
        // WhatsApp (no auto-send, recipient selectable)
        string wa = WhatsAppDropEngine.BuildPrepareMessageUri("Hello team", "15551234567");
        Assert.Equal("whatsapp://send?phone=15551234567&text=Hello%20team", wa);

        // Notion database entry with source link
        string notion = NotionDropEngine.BuildCreateDatabasePageJson("db-123", "Key insight", "https://example.com/article");
        Assert.Contains("\"database_id\":\"db-123\"", notion);
        Assert.Contains("https://example.com/article", notion);

        // Photoshop non-destructive copy
        var ps = PhotoshopDropEngine.BuildNonDestructiveActionPlan(@"C:\Photos\shot.png", "Web Optimize", "My Actions");
        Assert.NotEqual(ps.OriginalFilePath, ps.NonDestructiveCopyPath);
        Assert.EndsWith("shot_Web_Optimize.png", ps.NonDestructiveCopyPath);

        // ChatGPT preview
        var gpt = ChatGptDropEngine.PrepareQuestion("Explain PID damping", "Summarize briefly:");
        Assert.Contains("Summarize briefly:", gpt.PreviewText);
        Assert.StartsWith("https://chatgpt.com/?q=", gpt.LaunchUrl);

        // Moodle closing window alert
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        long closesIn3h = now.AddHours(3).ToUnixTimeSeconds();
        var quizzes = MoodleAlertsEngine.ParseActionEventsJson($$"""{"events":[{"id":9,"name":"Lab Quiz 4","timesort":{{closesIn3h}},"course":{"fullname":"Physics 101"},"url":"https://moodle.edu/q/9"}]}""");
        var moodleAlerts = MoodleAlertsEngine.BuildClosingWindowAlerts(quizzes, now, warningHours: 24);
        Assert.Single(moodleAlerts);
        Assert.True(moodleAlerts[0].IsUrgent);

        // Outlook flagged email reminder
        var flagged = OutlookFlaggedEngine.ParseFlaggedMessagesJson("""{"value":[{"id":"m1","subject":"Review BOM","from":{"emailAddress":{"name":"Rohan"}},"webLink":"https://outlook.office.com/mail/id/m1"}]}""");
        var outlookAlerts = OutlookFlaggedEngine.BuildReminderAlerts(flagged, now);
        Assert.Single(outlookAlerts);
        Assert.Equal("url:https://outlook.office.com/mail/id/m1", outlookAlerts[0].ActionPayload);

        // Epic Games favorite update finished
        var prevEpic = new Dictionary<string, EpicManifestItem> { ["FN"] = new("FN", "Fortnite", "30.0", IsIncomplete: true) };
        var curEpic = new[] { new EpicManifestItem("FN", "Fortnite", "30.1", IsIncomplete: false) };
        var epicAlerts = EpicGamesUpdateEngine.DetectFavoriteUpdatesFinished(prevEpic, curEpic, ["Fortnite"], now);
        Assert.Single(epicAlerts);

        // Adobe Media Encoder failed export by filename
        var ameEntries = AdobeMediaEncoderEngine.ParseEncodingLog("Output File: C:\\Out\\Trailer_4K.mp4\nEncoding Failed");
        var ameAlerts = AdobeMediaEncoderEngine.BuildFailedExportAlerts(ameEntries, now);
        Assert.Single(ameAlerts);
        Assert.Contains("Trailer_4K.mp4", ameAlerts[0].Title);

        // IntelliJ IDEA Gradle JUnit XML first failing test
        const string junit = """
        <testsuite tests="5" failures="1" errors="0">
          <testcase classname="com.nectar.MathTest" name="testClamp">
            <failure>AssertionError at com.nectar.MathTest.testClamp(MathTest.java:88)</failure>
          </testcase>
        </testsuite>
        """;
        var gradle = IntelliJGradleEngine.ParseJUnitXml(junit, @"C:\Repo");
        var ideaAlert = IntelliJGradleEngine.BuildAlert(gradle, now);
        Assert.NotNull(ideaAlert);
        Assert.Contains("idea://open", ideaAlert!.ActionPayload);
        Assert.Contains("line=88", ideaAlert.ActionPayload);
    }
}
