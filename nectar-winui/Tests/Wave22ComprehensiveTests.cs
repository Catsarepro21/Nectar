using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave22ComprehensiveTests
{
    // -------------------------------------------------------------------------
    // 1. Dock Browser Profiles & PWA Identity Matching (Brave, Chrome, Edge)
    // -------------------------------------------------------------------------

    [Fact]
    public void DockProfileMatcher_SimultaneousBraveProfiles_RemainDistinctAndPreserveIcons()
    {
        var pins = new List<PinnedAppIdentity>
        {
            new("brave::personal", "Brave - Personal", "brave", "--profile-directory=\"Default\"", "Brave", @"C:\Profiles\Default\Brave.ico"),
            new("brave::school", "Brave - School", "brave", "--profile-directory=\"Profile 1\"", "Brave.UserData.Profile1", @"C:\Profiles\Profile1\Brave.ico"),
            new("brave::dev", "Brave - Dev", "brave", "--profile-directory=\"Profile 2\"", "Brave.UserData.Profile2", @"C:\Profiles\Profile2\Brave.ico"),
        };

        var running = new List<RunningWindowIdentity>
        {
            new((IntPtr)101, "Canvas - Brave", "brave", @"C:\Program Files\BraveSoftware\brave.exe", "Brave.UserData.Profile1", "\"brave.exe\" --profile-directory=\"Profile 1\""),
            new((IntPtr)102, "GitHub - Brave", "brave", @"C:\Program Files\BraveSoftware\brave.exe", "Brave.UserData.Profile2", "\"brave.exe\" --profile-directory=\"Profile 2\""),
            new((IntPtr)103, "YouTube - Brave", "brave", @"C:\Program Files\BraveSoftware\brave.exe", "Brave", "\"brave.exe\" --profile-directory=\"Default\""),
        };

        var res = DockProfileMatcher.MatchWindowsToPins(pins, running);

        Assert.Single(res.MatchedByPinKey["brave::personal"], w => w.Hwnd == (IntPtr)103);
        Assert.Single(res.MatchedByPinKey["brave::school"], w => w.Hwnd == (IntPtr)101);
        Assert.Single(res.MatchedByPinKey["brave::dev"], w => w.Hwnd == (IntPtr)102);
        Assert.Empty(res.UnmatchedWindows);

        // Custom profile .ico must NEVER be overwritten by generic brave.exe
        string? resolvedIcon = DockProfileMatcher.ResolvePreferredIconSource(
            pins[1].CustomIconPath,
            running[0].RelaunchIconResource,
            running[0].ExePath,
            @"C:\TaskBar\Brave - School.lnk");
        Assert.Equal(@"C:\Profiles\Profile1\Brave.ico", resolvedIcon);
    }

    [Fact]
    public void DockProfileMatcher_PwaNeverCollapsesIntoBrowserProfilePin()
    {
        var pins = new List<PinnedAppIdentity>
        {
            new("chrome::work", "Chrome - Work", "chrome", "--profile-directory=\"Profile 1\"", "Chrome.UserData.Profile1"),
            new("msedge::personal", "Edge - Personal", "msedge", "--profile-directory=\"Profile 2\"", "MSEdge.UserData.Profile2"),
        };

        var running = new List<RunningWindowIdentity>
        {
            new((IntPtr)201, "Discord Web", "chrome", @"C:\chrome.exe", "Chrome._crx_abcd1234.Profile1", "\"chrome.exe\" --profile-directory=\"Profile 1\" --app-id=abcd1234"),
            new((IntPtr)202, "Edge Profile 3 (unpinned)", "msedge", @"C:\msedge.exe", "MSEdge.UserData.Profile3", "\"msedge.exe\" --profile-directory=\"Profile 3\""),
        };

        var res = DockProfileMatcher.MatchWindowsToPins(pins, running);

        Assert.Empty(res.MatchedByPinKey["chrome::work"]);
        Assert.Empty(res.MatchedByPinKey["msedge::personal"]);
        Assert.Equal(2, res.UnmatchedWindows.Count);
    }

    [Fact]
    public void DockProfileMatcher_UnprofiledWindow_DoesNotGuessNonDefaultProfile()
    {
        var pins = new List<PinnedAppIdentity>
        {
            new("brave::school", "Brave - School", "brave", "--profile-directory=\"Profile 1\""),
            new("brave::dev", "Brave - Dev", "brave", "--profile-directory=\"Profile 2\""),
        };

        var running = new List<RunningWindowIdentity>
        {
            new((IntPtr)301, "Brave Unknown Profile", "brave", @"C:\brave.exe", null, null),
        };

        var res = DockProfileMatcher.MatchWindowsToPins(pins, running);

        Assert.Empty(res.MatchedByPinKey["brave::school"]);
        Assert.Empty(res.MatchedByPinKey["brave::dev"]);
        Assert.Single(res.UnmatchedWindows, w => w.Hwnd == (IntPtr)301);
    }

    // -------------------------------------------------------------------------
    // 2. BlueBubbles Fixed-Snapshot Offset Pagination (Simulated Server)
    // -------------------------------------------------------------------------

    private sealed class SimulatedBlueBubblesServer
    {
        private readonly List<BlueBubblesSyncMessage> _messages = [];
        public int? FailOnRequestNumber { get; set; }
        public int RequestCount { get; private set; }

        public void Seed(int count, long startTimestampMs = 1_700_000_000_000L, long stepMs = 1000, string prefix = "msg")
        {
            for (int i = 0; i < count; i++)
            {
                long ts = startTimestampMs + i * stepMs;
                _messages.Add(new BlueBubblesSyncMessage(
                    MessageGuid: $"{prefix}-{i:D5}",
                    ChatGuid: $"iMessage;-;+1555000{i % 5:D4}",
                    SenderName: $"Contact {i % 5}",
                    Text: $"Hello #{i}",
                    DateCreatedMs: ts,
                    IsFromMe: false));
            }
        }

        public void AddMessage(BlueBubblesSyncMessage msg) => _messages.Add(msg);

        public Task<BlueBubblesQueryPage> QueryAsync(BlueBubblesQueryRequest req, CancellationToken ct)
        {
            RequestCount++;
            if (FailOnRequestNumber.HasValue && RequestCount == FailOnRequestNumber.Value)
            {
                return Task.FromResult(new BlueBubblesQueryPage(false, 500, [], null, "Simulated HTTP 500"));
            }

            // Exact BlueBubbles Server SQL semantics: inclusive >= after, inclusive <= before, DESC by dateCreated
            IEnumerable<BlueBubblesSyncMessage> q = _messages;
            if (req.AfterMs is > 0) q = q.Where(m => m.DateCreatedMs >= req.AfterMs.Value);
            if (req.BeforeMs is > 0) q = q.Where(m => m.DateCreatedMs <= req.BeforeMs.Value);
            var ordered = q.OrderByDescending(m => m.DateCreatedMs).ToList();
            var slice = ordered.Skip(req.Offset).Take(req.Limit).ToList();
            return Task.FromResult(new BlueBubblesQueryPage(true, 200, slice, ordered.Count));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(250)]
    [InlineData(251)]
    [InlineData(300)]
    [InlineData(500)]
    [InlineData(1000)]
    public async Task BlueBubblesSyncEngine_RecoversEveryMessageAcrossArbitraryBacklogSizes(int newBacklogCount)
    {
        var server = new SimulatedBlueBubblesServer();
        long baseTime = 1_700_000_000_000L;
        server.Seed(5, startTimestampMs: baseTime, stepMs: 1000, prefix: "seed");

        var engine = new BlueBubblesSyncEngine(maxSeenCapacity: 2500);
        long gen = 1;

        // Cold-start seed
        var cold = await engine.RunSyncCycleAsync(server.QueryAsync, () => gen, gen, baseTime + 10_000, raiseBannerForNew: false);
        Assert.True(cold.Ok);
        Assert.Empty(cold.NewlyArrivedIncoming);

        // Add N new messages while offline
        long backlogStart = baseTime + 100_000;
        server.Seed(newBacklogCount, startTimestampMs: backlogStart, stepMs: 1000, prefix: "backlog");
        long syncNow = backlogStart + (newBacklogCount + 10) * 1000L;

        var recovered = new HashSet<string>(StringComparer.Ordinal);
        int safetyCycles = 0;
        BlueBubblesSyncCycleOutcome outcome;
        do
        {
            outcome = await engine.RunSyncCycleAsync(server.QueryAsync, () => gen, gen, syncNow, raiseBannerForNew: true);
            Assert.True(outcome.Ok);
            foreach (var m in outcome.NewlyArrivedIncoming)
            {
                Assert.True(recovered.Add(m.MessageGuid), $"Duplicate banner emitted for {m.MessageGuid}");
            }
            safetyCycles++;
            Assert.True(safetyCycles <= 10, "Sync did not terminate within expected cycles");
        } while (outcome.BacklogRemaining);

        Assert.Equal(newBacklogCount, recovered.Count);
        Assert.True(outcome.PaginationComplete);
        Assert.False(outcome.Checkpoint.BacklogInProgress);
    }

    [Fact]
    public async Task BlueBubblesSyncEngine_HandlesIdenticalTimestampsWithoutSkippingOrLooping()
    {
        var server = new SimulatedBlueBubblesServer();
        long baseTime = 1_700_000_000_000L;
        server.Seed(2, startTimestampMs: baseTime, stepMs: 1000, prefix: "seed");

        var engine = new BlueBubblesSyncEngine(maxSeenCapacity: 1000);
        long gen = 1;
        await engine.RunSyncCycleAsync(server.QueryAsync, () => gen, gen, baseTime + 5_000, raiseBannerForNew: false);

        // 60 messages sharing the EXACT SAME millisecond timestamp!
        long tieTs = baseTime + 200_000;
        for (int i = 0; i < 60; i++)
        {
            server.AddMessage(new BlueBubblesSyncMessage($"tie-{i:D3}", "chat-1", "Alex", $"Burst {i}", tieTs, false));
        }

        var outcome = await engine.RunSyncCycleAsync(server.QueryAsync, () => gen, gen, tieTs + 5_000, raiseBannerForNew: true);
        Assert.True(outcome.Ok);
        Assert.True(outcome.PaginationComplete);
        Assert.Equal(60, outcome.NewlyArrivedIncoming.Count);
    }

    [Fact]
    public async Task BlueBubblesSyncEngine_FailedIntermediatePageAndRestart_ResumesWithZeroLoss()
    {
        var server = new SimulatedBlueBubblesServer();
        long baseTime = 1_700_000_000_000L;
        server.Seed(3, startTimestampMs: baseTime, stepMs: 1000, prefix: "seed");

        var engine1 = new BlueBubblesSyncEngine(maxSeenCapacity: 1000);
        long gen = 1;
        await engine1.RunSyncCycleAsync(server.QueryAsync, () => gen, gen, baseTime + 5_000, raiseBannerForNew: false);

        server.Seed(100, startTimestampMs: baseTime + 100_000, stepMs: 1000, prefix: "burst");
        server.FailOnRequestNumber = server.RequestCount + 3; // Fail 3rd page (offset 50)

        var firstPass = await engine1.RunSyncCycleAsync(server.QueryAsync, () => gen, gen, baseTime + 500_000, raiseBannerForNew: true);
        Assert.True(firstPass.Ok);
        Assert.True(firstPass.BacklogRemaining);
        Assert.Equal(50, firstPass.NewlyArrivedIncoming.Count);
        Assert.Equal(50, firstPass.Checkpoint.NextOffset);

        // Simulate app restart by hydrating a brand-new engine from persisted seen GUIDs + checkpoint
        var engine2 = new BlueBubblesSyncEngine(maxSeenCapacity: 1000);
        engine2.RestoreState(engine1.OrderedSeenGuids, firstPass.Checkpoint);
        server.FailOnRequestNumber = null;

        var secondPass = await engine2.RunSyncCycleAsync(server.QueryAsync, () => gen, gen, baseTime + 600_000, raiseBannerForNew: true);
        Assert.True(secondPass.Ok);
        Assert.False(secondPass.BacklogRemaining);
        Assert.Equal(50, secondPass.NewlyArrivedIncoming.Count);
        Assert.Equal(100, firstPass.NewlyArrivedIncoming.Count + secondPass.NewlyArrivedIncoming.Count);
    }

    [Fact]
    public async Task BlueBubblesSyncEngine_AccountSwitchMidSync_AbortsCleanly()
    {
        var server = new SimulatedBlueBubblesServer();
        server.Seed(30, startTimestampMs: 1_700_000_000_000L, stepMs: 1000, prefix: "accA");

        var engine = new BlueBubblesSyncEngine();
        long gen = 1;
        int calls = 0;

        var outcome = await engine.RunSyncCycleAsync(
            async (req, ct) =>
            {
                calls++;
                var page = await server.QueryAsync(req, ct);
                gen = 2; // Account switched while HTTP request was in flight
                return page;
            },
            () => gen,
            expectedGeneration: 1,
            nowUnixMs: 1_700_001_000_000L,
            raiseBannerForNew: true);

        Assert.False(outcome.Ok);
        Assert.True(outcome.AbortedByAccountSwitch);
        Assert.Equal(1, calls);
        Assert.Empty(engine.RecentMessages);
    }

    // -------------------------------------------------------------------------
    // 3. Find My Explicit Server Status & Local Leaflet Bundle Integrity
    // -------------------------------------------------------------------------

    [Fact]
    public void FindMyProtocol_RespectsExplicitOfflineAndIsOldFlags()
    {
        var now = DateTimeOffset.UtcNow;
        long recentMs = now.AddMinutes(-2).ToUnixTimeMilliseconds();
        string json = $$"""
        {
          "status": 200,
          "data": [
            {
              "id": "dev-offline",
              "name": "iPad Pro",
              "deviceStatus": "203",
              "location": { "latitude": 37.3346, "longitude": -122.0090, "timeStamp": {{recentMs}} }
            },
            {
              "id": "dev-old",
              "name": "MacBook Air",
              "deviceStatus": "200",
              "location": { "latitude": 37.3346, "longitude": -122.0090, "timeStamp": {{recentMs}}, "isOld": true }
            }
          ]
        }
        """;

        var parsed = FindMyProtocol.ParseDevicesResponse(json, now);
        Assert.Equal(FindMyResponseState.Success, parsed.State);
        var offlineDev = parsed.Devices.Single(d => d.Id == "dev-offline");
        var oldDev = parsed.Devices.Single(d => d.Id == "dev-old");

        Assert.Equal(FindMyFreshness.Offline, offlineDev.Freshness);
        Assert.False(offlineDev.IsOnline);
        Assert.Equal(FindMyFreshness.Stale, oldDev.Freshness);
        Assert.False(oldDev.IsOnline);
    }

    [Fact]
    public void FindMyProtocol_MalformedJson_ReturnsInvalidFormat()
    {
        var parsed = FindMyProtocol.ParseDevicesResponse("{not-valid-json");
        Assert.Equal(FindMyResponseState.InvalidFormat, parsed.State);
    }

    // -------------------------------------------------------------------------
    // 4. SignalRGB Free Centralized Lighting Coordinator Priority Matrix
    // -------------------------------------------------------------------------

    [Fact]
    public void SignalRgbCoordinator_EnforcesStrictPriorityAcrossAllTransitions()
    {
        var svc = new SignalRgbService();
        svc.ConfigureUdp(new SignalRgbUdpConfig(Enabled: true, Host: "127.0.0.1", Port: 21324, LedCount: 60, KeepaliveEnabled: false));
        int udpPackets = 0;
        Action<byte[]> sink = _ => udpPackets++;

        // Idle -> Gaming -> Idle
        Assert.True(svc.SetGamingActive(true, udpSink: sink, allowUriLaunch: false));
        Assert.Equal(SignalRgbMode.Gaming, svc.CurrentMode);
        Assert.True(svc.SetGamingActive(false, udpSink: sink, allowUriLaunch: false));
        Assert.Equal(SignalRgbMode.Idle, svc.CurrentMode);

        // Custom -> Gaming -> Streaming -> Gaming -> Custom
        svc.SetBaselineCustomPreset("signalrgb://effect/apply/Multizone");
        Assert.True(svc.SetGamingActive(true, udpSink: sink, allowUriLaunch: false));
        Assert.Equal(SignalRgbMode.Gaming, svc.CurrentMode);

        Assert.True(svc.SetStreamingActive(true, udpSink: sink, allowUriLaunch: false));
        Assert.Equal(SignalRgbMode.Streaming, svc.CurrentMode);

        // Streaming ends while Gaming is STILL active -> must drop to Gaming, NOT Idle/Custom
        Assert.True(svc.SetStreamingActive(false, udpSink: sink, allowUriLaunch: false));
        Assert.Equal(SignalRgbMode.Gaming, svc.CurrentMode);

        // Gaming ends -> must restore exact Custom baseline preset URL
        Assert.True(svc.SetGamingActive(false, udpSink: sink, allowUriLaunch: false));
        Assert.Equal(SignalRgbMode.Custom, svc.CurrentMode);
        Assert.Equal("signalrgb://effect/apply/Multizone", svc.ActiveCustomPresetUrl);

        // Manual override during Streaming takes #1 priority
        Assert.True(svc.SetStreamingActive(true, udpSink: sink, allowUriLaunch: false));
        Assert.Equal(SignalRgbMode.Streaming, svc.CurrentMode);
        Assert.True(svc.SetManualOverride(SignalRgbMode.Idle, udpSink: sink, allowUriLaunch: false));
        Assert.Equal(SignalRgbMode.Idle, svc.CurrentMode);

        // Clearing manual override while Streaming is active returns to Streaming
        Assert.True(svc.SetManualOverride(null, udpSink: sink, allowUriLaunch: false));
        Assert.Equal(SignalRgbMode.Streaming, svc.CurrentMode);

        // Test UDP dispatch wording is honest (fire-and-forget)
        var (ok, msg) = svc.SendTestUdpPacket(sink);
        Assert.True(ok);
        Assert.Contains("fire-and-forget", msg, StringComparison.OrdinalIgnoreCase);
        Assert.True(udpPackets >= 5);
    }

    // -------------------------------------------------------------------------
    // 5. Sunshine Log Session Tracker & Debounced Streaming State Machine
    // -------------------------------------------------------------------------

    [Fact]
    public void SunshineLogSessionTracker_TracksConnectDisconnectAndRotation()
    {
        string tempLog = Path.Combine(Path.GetTempPath(), $"nectar-sunshine-test-{Guid.NewGuid():N}.log");
        try
        {
            var tracker = new SunshineLogSessionTracker();
            File.WriteAllText(tempLog, "[2026-12-24 10:00:00] Info: Sunshine started\n");
            Assert.False(tracker.PollFile(tempLog));

            File.AppendAllText(tempLog, "[2026-12-24 10:01:00] Info: CLIENT CONNECTED\n");
            Assert.True(tracker.PollFile(tempLog));

            File.AppendAllText(tempLog, "[2026-12-24 10:15:00] Info: CLIENT DISCONNECTED\n");
            Assert.False(tracker.PollFile(tempLog));

            // Simulate log rotation (smaller file) with a fresh connect
            File.WriteAllText(tempLog, "[2026-12-24 10:20:00] Info: CLIENT CONNECTED\n");
            Assert.True(tracker.PollFile(tempLog));
        }
        finally
        {
            if (File.Exists(tempLog)) File.Delete(tempLog);
        }
    }

    // -------------------------------------------------------------------------
    // 6. Self-Test Report Builder & Redaction
    // -------------------------------------------------------------------------

    [Fact]
    public void SelfTestReportBuilder_CountsStatusesAndRedactsSecrets()
    {
        var report = SelfTestReportBuilder.Build(
            mode: "Quick",
            osDescription: "Windows 11",
            architecture: "X64",
            displayRefreshHz: 180.0,
            frameBudgetMs: 5.56,
            reducedMotionEnabled: false,
            workingSetMb: 92.4,
            privateMemoryMb: 74.1,
            managedHeapMb: 18.2,
            threadCount: 16,
            handleCount: 410,
            checks:
            [
                new("a", "Env", "OS", SelfTestStatus.Pass, "Windows 11 x64"),
                new("b", "Apple", "BlueBubbles", SelfTestStatus.Warning, "Failed https://mac.ts.net?password=SuperSecret123"),
                new("c", "Gaming", "Sunshine", SelfTestStatus.Unavailable, "Not running"),
            ]);

        Assert.Equal(1, report.PassCount);
        Assert.Equal(1, report.WarningCount);
        Assert.Equal(0, report.FailCount);
        Assert.Equal(1, report.UnavailableCount);

        string json = SelfTestReportBuilder.SerializeSanitizedJson(report);
        Assert.DoesNotContain("SuperSecret123", json);
        Assert.Contains("180 Hz", SelfTestReportBuilder.FormatHumanSummary(report));
    }
}
