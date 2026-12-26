using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave21AuditAndFeatureTests
{
    [Fact]
    public void IslandTabEnum_MapsPhoneToEightAndAlertsToSix()
    {
        Assert.Equal(6, (int)IslandTab.Alerts);
        Assert.Equal(7, (int)IslandTab.Calendar);
        Assert.Equal(8, (int)IslandTab.Phone);
    }

    [Fact]
    public void FindMyProtocol_DistinguishesDataNullFromEmptyAndClassifiesFreshnessAccurately()
    {
        var now = DateTimeOffset.UtcNow;

        // data: null -> DataNullUnavailable (never mistaken for genuinely empty)
        var nullRes = FindMyProtocol.ParseDevicesResponse("""{"status":200,"data":null}""", now);
        Assert.Equal(FindMyResponseState.DataNullUnavailable, nullRes.State);

        // data: [] -> Empty
        var emptyRes = FindMyProtocol.ParseDevicesResponse("""{"status":200,"data":[]}""", now);
        Assert.Equal(FindMyResponseState.Empty, emptyRes.State);

        // Freshness: 5 min ago = Online, 3 hours ago = Stale (NOT Online!), 12 hours ago = Offline
        long tsOnline = now.AddMinutes(-5).ToUnixTimeMilliseconds();
        long tsStale = now.AddHours(-3).ToUnixTimeMilliseconds();
        long tsOffline = now.AddHours(-12).ToUnixTimeMilliseconds();

        string json = $$"""
        {
          "data": [
            { "id": "d1", "name": "iPhone", "location": { "latitude": 35.79, "longitude": -78.78, "timeStamp": {{tsOnline}} } },
            { "id": "d2", "name": "iPad", "location": { "latitude": 35.79, "longitude": -78.78, "timeStamp": {{tsStale}} } },
            { "id": "d3", "name": "MacBook", "location": { "latitude": 35.79, "longitude": -78.78, "timeStamp": {{tsOffline}} } }
          ]
        }
        """;
        var parsed = FindMyProtocol.ParseDevicesResponse(json, now);
        Assert.Equal(FindMyResponseState.Success, parsed.State);
        Assert.Equal(FindMyFreshness.Online, parsed.Devices[0].Freshness);
        Assert.True(parsed.Devices[0].IsOnline);
        Assert.Equal(FindMyFreshness.Stale, parsed.Devices[1].Freshness);
        Assert.False(parsed.Devices[1].IsOnline);
        Assert.Equal(FindMyFreshness.Offline, parsed.Devices[2].Freshness);
        Assert.False(parsed.Devices[2].IsOnline);
    }

    [Fact]
    public void FindMyProtocol_RebindSelectedDeviceAlwaysUpdatesCoordinates()
    {
        var oldList = new List<FindMyDevice>
        {
            new("dev-1", "iPhone", "iPhone 16", false, 35.7000, -78.7000, 10, 0.9, "NotCharging", "Home", DateTimeOffset.UtcNow, true, FindMyFreshness.Online)
        };
        var newList = new List<FindMyDevice>
        {
            new("dev-1", "iPhone", "iPhone 16", false, 35.8123, -78.6456, 8, 0.85, "NotCharging", "School", DateTimeOffset.UtcNow, true, FindMyFreshness.Online)
        };

        var rebound = FindMyProtocol.RebindSelectedDevice(oldList[0].Id, newList);
        Assert.NotNull(rebound);
        Assert.Equal(35.8123, rebound!.Latitude!.Value, 4);
        Assert.Equal(-78.6456, rebound.Longitude!.Value, 4);
        Assert.Equal("School", rebound.LocationLabel);
    }

    [Fact]
    public void SignalRgb_RestoresExactCustomPresetAndRespectsGamingAfterStreaming()
    {
        using var svc = new SignalRgbService();
        svc.ConfigureUdp(new SignalRgbUdpConfig(Enabled: true, Host: "127.0.0.1", Port: 21324, LedCount: 12, KeepaliveEnabled: false, TimeoutSeconds: 5));

        // Activate a custom preset first (without launching external process)
        var (ok, _) = svc.TriggerPreset("signalrgb://effect/apply/Cyberpunk", launchProcess: false);
        Assert.True(ok);
        Assert.Equal(SignalRgbMode.Custom, svc.CurrentMode);
        Assert.Equal("signalrgb://effect/apply/Cyberpunk?-silentlaunch-", svc.ActiveCustomPresetUrl);

        var packets = new List<byte[]>();
        // Enter Streaming -> exits Custom
        Assert.True(svc.TransitionToMode(SignalRgbMode.Streaming, p => packets.Add(p), allowUriLaunch: false));
        Assert.Equal(SignalRgbMode.Streaming, svc.CurrentMode);
        Assert.Single(packets);
        Assert.Equal(5, packets[0][1]); // configured 5s timeout

        // End Streaming while a game is still running -> must transition to Gaming, NOT Idle!
        Assert.True(svc.RestorePreviousMode(p => packets.Add(p), allowUriLaunch: false, isGamingStillActive: true));
        Assert.Equal(SignalRgbMode.Gaming, svc.CurrentMode);

        // End Gaming -> must restore exact previous Custom preset
        Assert.True(svc.RestorePreviousMode(p => packets.Add(p), allowUriLaunch: false, isGamingStillActive: false));
        Assert.Equal(SignalRgbMode.Custom, svc.CurrentMode);
        Assert.Equal("signalrgb://effect/apply/Cyberpunk?-silentlaunch-", svc.ActiveCustomPresetUrl);
    }

    [Fact]
    public void SunshineEvaluator_DoesNotFalseTriggerWhenVirtualDisplayIsEnabledWithoutActiveSession()
    {
        var vddDisplays = new List<DisplayModeSnapshot>
        {
            new(@"\\.\DISPLAY1", "NVIDIA GeForce RTX 3080", 1920, 1080, 180, IsPrimary: true),
            new(@"\\.\DISPLAY2", "SudoVDA Virtual Display", 1920, 1080, 60, IsPrimary: false)
        };

        // Sunshine background service + permanently enabled virtual display, NO active remote client
        var standby = StreamingModeEvaluator.Evaluate(
            sunshineRunning: true,
            activeStreamSessionConfirmed: false,
            vddDisplays);
        Assert.False(standby.IsStreaming);
        Assert.True(standby.VirtualDisplayActive);
        Assert.Contains("standby", standby.Reason, StringComparison.OrdinalIgnoreCase);

        // Confirmed active remote stream session -> triggers Streaming Mode
        var active = StreamingModeEvaluator.Evaluate(
            sunshineRunning: true,
            activeStreamSessionConfirmed: true,
            vddDisplays);
        Assert.True(active.IsStreaming);
        Assert.True(active.ActiveSessionConfirmed);
    }

    [Fact]
    public void ResumableBacklogState_PreservesCursorAcrossMultiCycleBacklogs()
    {
        var state = new ReliabilityHelpers.ResumableBacklogState();
        Assert.False(state.HasPendingBacklog);

        // Cycle 1 hit 250-message cap: newest=5000, oldest=3000
        state.MarkTruncated(oldestFetchedTimestampMs: 3000, newestFetchedTimestampMs: 5000);
        Assert.True(state.HasPendingBacklog);
        Assert.Equal(3000, state.PendingBeforeTimestampMs);

        // Cycle 2 resumed before=3000 and finished cleanly with newest=2999
        long finalCursor = state.CompleteAndTakeHighWater(currentNewestMs: 2999);
        Assert.Equal(5000, finalCursor);
        Assert.False(state.HasPendingBacklog);
    }

    [Fact]
    public void StrictPublisherRdnValidation_RejectsSpoofedSubstringSubjects()
    {
        Assert.True(ReliabilityHelpers.IsTrustedAuthenticodeSignature("Valid", "CN=Nectar Desktop, O=Catsarepro21, C=US"));
        Assert.True(ReliabilityHelpers.IsTrustedAuthenticodeSignature("Valid", "CN=\"Nectar\", O=Individual"));
        // Spoofed CN containing substring "Nectar" MUST be rejected
        Assert.False(ReliabilityHelpers.IsTrustedAuthenticodeSignature("Valid", "CN=Fake Nectar Malware Corp, O=Untrusted"));
        Assert.False(ReliabilityHelpers.IsTrustedAuthenticodeSignature("Valid", "CN=Catsarepro21 Impostor"));
    }

    [Fact]
    public void BuildProfileAwareDockKey_SeparatesBraveProfilesForDistinctPins()
    {
        string workKey = ReliabilityHelpers.BuildProfileAwareDockKey("brave", "--profile-directory=\"Profile 1\"", "Work - Brave");
        string personalKey = ReliabilityHelpers.BuildProfileAwareDockKey("brave", "--profile-directory=\"Default\"", "Personal - Brave");
        string genericKey = ReliabilityHelpers.BuildProfileAwareDockKey("brave", "", "Brave");

        Assert.Equal("brave:profile1", workKey);
        Assert.Equal("brave:default", personalKey);
        Assert.Equal("brave", genericKey);
        Assert.NotEqual(workKey, personalKey);
    }
}
