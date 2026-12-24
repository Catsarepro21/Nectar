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
}
