using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class DesktopRegressionTests
{
    [Theory]
    [InlineData("https://example.org/page", true)]
    [InlineData("http://192.168.0.20:8080/", true)]
    [InlineData("playnite://playnite/start/64f78cd1-0b00-4271-a9e1-89abc55f66cc", true)]
    [InlineData("discord://-/channels/@me", true)]
    [InlineData("discord://-/channels/123/456", true)]
    [InlineData("discord://-/settings", false)]
    [InlineData("playnite://playnite/start/bad", false)]
    [InlineData("file:///C:/data", false)]
    [InlineData("javascript:alert(1)", false)]
    public void SpotlightChecksActionAndScheme(string value, bool expected) =>
        Assert.Equal(expected, ReliabilityHelpers.IsAllowedSpotlightUrl(value));

    [Fact]
    public void ClipboardFlagsRejectUnreadableOrMalformedValues()
    {
        Assert.True(ReliabilityHelpers.ClipboardMarkerAllows(new byte[] {1, 0, 0, 0}));
        Assert.True(ReliabilityHelpers.ClipboardMarkerAllows(1u));
        foreach (var flag in new object?[] {null, false, 0, 0u, "yes", new byte[] {1}, new byte[4]})
            Assert.False(ReliabilityHelpers.ClipboardMarkerAllows(flag));
    }

    [Fact]
    public void ProcessSearchProtectsNectar() =>
        Assert.True(PortProcessService.IsProtectedProcess("nectar"));

    [Fact]
    public void SimultaneousStartupOverridesDispatchOnlyTheWinningMode()
    {
        var launches = new List<string>();
        using var svc = new SignalRgbService(url => { launches.Add(url); return (true, "ok"); });
        svc.ConfigureUdp(new SignalRgbUdpConfig(GamingPresetName: "Game", StreamingPresetName: "Stream"));
        svc.SetPresets([new("Game", "signalrgb://effect/apply/Game"), new("Stream", "signalrgb://effect/apply/Stream")]);
        svc.ReconcileActivity(true, true);
        Assert.Equal(SignalRgbMode.Streaming, svc.CurrentMode);
        Assert.Contains("Stream", Assert.Single(launches));
        svc.ReconcileActivity(true, false);
        Assert.Equal(SignalRgbMode.Gaming, svc.CurrentMode);
        Assert.Equal(2, launches.Count);
        Assert.Contains("Game", launches[1]);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(1000)]
    public async Task DefaultCapacityDoesNotReplayBacklogAfterRestart(int count)
    {
        var engine = new BlueBubblesSyncEngine();
        engine.RestoreState(["seed"], new(LastCompletedSyncMs: 100000));
        var rows = Enumerable.Range(1, count).Reverse()
            .Select(i => new BlueBubblesSyncMessage($"g{i}", "chat", "name", "body", 100000 + i, false)).ToList();
        Task<BlueBubblesQueryPage> Fetch(BlueBubblesQueryRequest req, CancellationToken _) =>
            Task.FromResult(new BlueBubblesQueryPage(true, 200, rows.Skip(req.Offset).Take(req.Limit).ToArray(), count));
        async Task<int> Drain()
        {
            var emitted = 0;
            for (int i = 0; i < 8; i++)
            {
                var cycle = await engine.RunSyncCycleAsync(Fetch, () => 0L, 0, 200000, true);
                Assert.True(cycle.Ok);
                emitted += cycle.NewlyArrivedIncoming.Count;
                if (!cycle.BacklogRemaining) return emitted;
            }
            throw new InvalidOperationException("Pagination failed to complete");
        }
        Assert.Equal(count, await Drain());
        var restored = new BlueBubblesSyncEngine();
        restored.RestoreState(engine.OrderedSeenGuids, engine.Checkpoint);
        engine = restored;
        Assert.Equal(0, await Drain());
    }

    [Theory]
    [InlineData(401)]
    [InlineData(500)]
    public async Task ResumeFailurePreservesCheckpoint(int status)
    {
        var engine = new BlueBubblesSyncEngine();
        var saved = new BlueBubblesSyncCheckpoint(100000, 200000, 40000, 250, 150000, true);
        engine.RestoreState(["seed"], saved);
        var result = await engine.RunSyncCycleAsync((_, _) =>
            Task.FromResult(new BlueBubblesQueryPage(false, status, [])), () => 0L, 0, 300000, true);
        Assert.False(result.Ok);
        Assert.Equal(saved, engine.Checkpoint);
        Assert.Equal(saved, result.Checkpoint);
    }

    [Theory]
    [InlineData("{\"data\":{\"private_api\":true,\"helper_connected\":true}}", true)]
    [InlineData("{\"data\":{\"private_api\":true,\"helper_connected\":false}}", false)]
    [InlineData("{\"data\":{\"private_api\":false,\"helper_connected\":true}}", false)]
    [InlineData("{\"data\":null}", false)]
    [InlineData("bad", false)]
    public void ReplyRequiresConnectedHelperForPrivateApi(string metadata, bool expected) =>
        Assert.Equal(expected, ReliabilityHelpers.HasBlueBubblesHelper(metadata));

    [Theory]
    [InlineData("0.0.0.0", false)]
    [InlineData("127.0.0.1", true)]
    [InlineData("100.63.255.255", false)]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.128.0.0", false)]
    [InlineData("192.168.0.50", true)]
    [InlineData("172.32.0.2", false)]
    [InlineData("fd7a:115c:a1e0::1", true)]
    [InlineData("::1", true)]
    public void ListenerRejectsPublicOrWildcardAddresses(string ip, bool allowed) =>
        Assert.Equal(allowed, ClipboardSyncProtocol.IsPrivatePeer(System.Net.IPAddress.Parse(ip)));

    [Fact]
    public void InvalidTimestampNeverOverflows()
    {
        Assert.False(ClipboardSyncProtocol.VerifyHmacSignature("test", long.MinValue.ToString(), "bad", [], DateTimeOffset.UnixEpoch));
    }

    [Theory]
    [InlineData("brave")]
    [InlineData("chrome")]
    [InlineData("msedge")]
    public void WebAppPinsPreserveApplicationAndProfile(string browser)
    {
        string proxy = browser + "_proxy.exe";
        string Key(string app, string profile) => ReliabilityHelpers.BuildProfileAwareDockKey(
            proxy, $"--profile-directory={profile} --app-id={app}", "web");
        Assert.Equal(browser, DockProfileMatcher.NormalizeBrowserExe(proxy));
        Assert.NotEqual(Key("first", "Default"), Key("second", "Default"));
        Assert.NotEqual(Key("first", "Default"), Key("first", "Profile1"));
        var pins = new PinnedAppIdentity[] {
            new("first", "App", proxy, "--profile-directory=Default --app-id=first"),
            new("second", "App", proxy, "--profile-directory=Profile1 --app-id=first")
        };
        var result = DockProfileMatcher.MatchWindowsToPins(pins, [
            new((IntPtr)123, "App", browser, RelaunchCommand: "--profile-directory=Profile1 --app-id=first")]);
        Assert.Empty(result.MatchedByPinKey["first"]);
        Assert.Single(result.MatchedByPinKey["second"]);
    }

    [Theory]
    [InlineData(-45, 48, 0)]
    [InlineData(178, 48, 3)]
    [InlineData(178, 60, 2)]
    [InlineData(800, 60, 4)]
    [InlineData(10, 0, -1)]
    public void DragUsesMeasuredSlotPitch(double x, double pitch, int expected) =>
        Assert.Equal(expected, ReliabilityHelpers.DockDropIndex(x, pitch, 5));

    [Fact]
    public void SessionTrackerHandlesSplitMarkersRotationAndMissingLogs()
    {
        string file = Path.GetTempFileName();
        try
        {
            var tracker = new SunshineLogSessionTracker();
            File.WriteAllText(file, "Debug: client connected: none\nInfo: CLIENT CON");
            Assert.False(tracker.PollFile(file));
            File.AppendAllText(file, "NECTED\nInfo: CLIENT CONNECTED\nInfo: CLIENT DISCONNECTED\n");
            Assert.True(tracker.PollFile(file));
            Assert.True(tracker.PollFile(file));
            File.AppendAllText(file, "Info: CLIENT DISCONNECTED\n");
            Assert.False(tracker.PollFile(file));
            File.AppendAllText(file, "Info: CLIENT CONNECTED\n");
            Assert.True(tracker.PollFile(file));
            File.WriteAllText(file, new string('x', 70000) + "\nInfo: idle\n");
            Assert.False(tracker.PollFile(file));
            File.AppendAllText(file, "Info: CLIENT CONNECTED\n");
            Assert.True(tracker.PollFile(file));
            File.Delete(file);
            Assert.False(tracker.PollFile(file));
            Assert.Null(tracker.LastEventMarker);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void FailedManualPresetLeavesPriorChooserInControl()
    {
        using var svc = new SignalRgbService(url => (false, "failed"));
        svc.SetBaselineCustomPreset("signalrgb://effect/apply/Old");
        Assert.False(svc.SelectManualPreset(new("New", "signalrgb://effect/apply/New")).Ok);
        Assert.False(svc.HasManualOverride);
        Assert.Equal("signalrgb://effect/apply/Old", svc.ResolveCoordinatedTarget().CustomPresetUrl);
        Assert.False(svc.SetManualOverride(SignalRgbMode.Custom, "file:///invalid"));
        Assert.False(svc.HasManualOverride);
    }

    [Theory]
    [InlineData("CN=Unknown, O=Nectar")]
    [InlineData("CN=Unknown, CN=Nectar")]
    [InlineData("CN=\"Nectar")]
    [InlineData("O=Nectar")]
    public void AmbiguousSignerNamesAreRejected(string name) =>
        Assert.False(ReliabilityHelpers.IsTrustedAuthenticodeSignature("Valid", name));
}
