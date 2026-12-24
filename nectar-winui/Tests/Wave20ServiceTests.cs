using System.Text.Json;
using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave20ServiceTests
{
    [Fact]
    public void BlueBubblesCursor_DoesNotAdvanceOnTruncatedOrFailedPagination()
    {
        // Intermediate page failure -> must NOT advance cursor
        Assert.False(ReliabilityHelpers.ShouldAdvanceSyncCursor(
            paginationComplete: false, hitKnownGuid: false, isColdStart: false,
            pagesFetched: 3, maxPages: 10, lastPageCount: 25, pageSize: 25));

        // Hit maxPages with full page and never reached known GUID (300 backlog, 250 cap) -> must NOT advance
        Assert.False(ReliabilityHelpers.ShouldAdvanceSyncCursor(
            paginationComplete: true, hitKnownGuid: false, isColdStart: false,
            pagesFetched: 10, maxPages: 10, lastPageCount: 25, pageSize: 25));

        // Clean catch-up that hit known GUID -> MUST advance
        Assert.True(ReliabilityHelpers.ShouldAdvanceSyncCursor(
            paginationComplete: true, hitKnownGuid: true, isColdStart: false,
            pagesFetched: 4, maxPages: 10, lastPageCount: 25, pageSize: 25));

        // Clean catch-up with partial final page -> MUST advance
        Assert.True(ReliabilityHelpers.ShouldAdvanceSyncCursor(
            paginationComplete: true, hitKnownGuid: false, isColdStart: false,
            pagesFetched: 2, maxPages: 10, lastPageCount: 12, pageSize: 25));

        // Cold start seed with at least 1 page -> MUST advance
        Assert.True(ReliabilityHelpers.ShouldAdvanceSyncCursor(
            paginationComplete: true, hitKnownGuid: false, isColdStart: true,
            pagesFetched: 1, maxPages: 10, lastPageCount: 25, pageSize: 25));
    }

    [Fact]
    public void BlueBubblesAttachmentOnlyMessages_PreservedWithCleanLabel()
    {
        using var photoDoc = JsonDocument.Parse("""{"text":"","attachments":[{"mimeType":"image/heic","transferName":"IMG_1234.heic"}]}""");
        var (photoText, photoHas) = ReliabilityHelpers.ResolveBlueBubblesMessageContent("", photoDoc.RootElement);
        Assert.True(photoHas);
        Assert.Equal("[Photo]", photoText);

        using var multiDoc = JsonDocument.Parse("""{"text":"   ","attachments":[{"mimeType":"image/jpeg"},{"mimeType":"video/mp4"}]}""");
        var (multiText, multiHas) = ReliabilityHelpers.ResolveBlueBubblesMessageContent("   ", multiDoc.RootElement);
        Assert.True(multiHas);
        Assert.Equal("[2 Attachments]", multiText);

        using var emptyDoc = JsonDocument.Parse("""{"text":"","attachments":[]}""");
        var (emptyText, emptyHas) = ReliabilityHelpers.ResolveBlueBubblesMessageContent("", emptyDoc.RootElement);
        Assert.False(emptyHas);
        Assert.Equal(string.Empty, emptyText);
    }

    [Fact]
    public void PerConversationUnreadTracker_ClearsSingleChatWithoutClearingOthers()
    {
        var tracker = new ReliabilityHelpers.PerConversationUnreadTracker();
        tracker.Increment("iMessage;-;+15550001111", 2);
        tracker.Increment("iMessage;-;+15550002222", 3);

        Assert.Equal(5, tracker.TotalUnread);
        Assert.Equal(2, tracker.GetForChat("iMessage;-;+15550001111"));

        // Quick-reply clears only chat 1
        Assert.True(tracker.ClearChat("iMessage;-;+15550001111"));
        Assert.Equal(0, tracker.GetForChat("iMessage;-;+15550001111"));
        Assert.Equal(3, tracker.TotalUnread);
        Assert.Equal(3, tracker.GetForChat("iMessage;-;+15550002222"));

        // Opening Alerts tab clears all remaining
        Assert.True(tracker.ClearAll());
        Assert.Equal(0, tracker.TotalUnread);
    }

    [Fact]
    public void MultiAssetWinUiManifest_ValidatesInstallerAndPortableAndRejectsVersionMismatch()
    {
        string shaExe = new('a', 64);
        string shaZip = new('b', 64);
        string manifestJson = $$"""
        {
          "shell": "winui3",
          "arch": "x64",
          "version": "2.0.0-winui.2",
          "assets": [
            { "assetName": "Nectar-WinUI-x64-Setup.exe", "sha256": "{{shaExe}}", "kind": "installer" },
            { "assetName": "Nectar-WinUI-x64-Portable.zip", "sha256": "{{shaZip}}", "kind": "portable" }
          ]
        }
        """;

        Assert.True(ReliabilityHelpers.TryValidateWinUiManifest(
            manifestJson, "Nectar-WinUI-x64-Setup.exe", "2.0.0-winui.2", out var exeManifest, out _));
        Assert.Equal(shaExe, exeManifest!.Sha256);

        Assert.True(ReliabilityHelpers.TryValidateWinUiManifest(
            manifestJson, "Nectar-WinUI-x64-Portable.zip", "v2.0.0-winui.2", out var zipManifest, out _));
        Assert.Equal(shaZip, zipManifest!.Sha256);

        // Version mismatch must be rejected
        Assert.False(ReliabilityHelpers.TryValidateWinUiManifest(
            manifestJson, "Nectar-WinUI-x64-Setup.exe", "2.0.0-winui.9", out _, out string verErr));
        Assert.Contains("version mismatch", verErr, StringComparison.OrdinalIgnoreCase);

        // Authenticode publisher verification
        Assert.True(ReliabilityHelpers.IsTrustedAuthenticodeSignature("Valid", "CN=Nectar Desktop, O=Catsarepro21"));
        Assert.False(ReliabilityHelpers.IsTrustedAuthenticodeSignature("Valid", "CN=Random Unrelated Corp"));
        Assert.False(ReliabilityHelpers.IsTrustedAuthenticodeSignature("NotSigned", "CN=Nectar Desktop"));
    }

    [Fact]
    public void TargetedRollbackScript_RestoresOnlyAttemptedFilesFromBackup()
    {
        string script = ReliabilityHelpers.BuildLocalBuilderSwapScript(
            @"C:\Temp\stage", @"C:\Apps\Nectar", 1234, @"C:\Temp\swap.log");

        // Must restore per-file from $attemptedSet instead of blind Copy-Item (Join-Path $backup '*')
        Assert.Contains("$backupFile = Join-Path $backup $rel", script);
        Assert.DoesNotContain("Copy-Item -Path (Join-Path $backup '*') -Destination $dst", script);
    }

    [Fact]
    public void FindMyProtocol_ParsesDevicesAndItemsSeparatelyAndClassifiesCapabilityErrors()
    {
        string json = """
        {
          "status": 200,
          "data": [
            {
              "id": "dev-iphone",
              "name": "Rehan's iPhone 16",
              "deviceDisplayName": "iPhone 16",
              "batteryLevel": 0.84,
              "batteryStatus": "NotCharging",
              "deviceStatus": "200",
              "location": { "latitude": 35.7915, "longitude": -78.7811, "horizontalAccuracy": 12.4, "timeStamp": 1766500000000 }
            },
            {
              "id": "item-keys",
              "name": "House Keys",
              "deviceDisplayName": "AirTag",
              "isItem": true,
              "batteryLevel": 100,
              "location": { "latitude": 35.7920, "longitude": -78.7805, "horizontalAccuracy": 18.0, "timeStamp": 1766500000000 }
            }
          ]
        }
        """;

        var (devices, items) = FindMyProtocol.ParseDevicesJson(json);
        Assert.Single(devices);
        Assert.Single(items);
        Assert.Equal("Rehan's iPhone 16", devices[0].Name);
        Assert.Equal(0.84, devices[0].BatteryLevel!.Value, 2);
        Assert.Equal(12.4, devices[0].AccuracyMeters!.Value, 1);
        Assert.Equal("House Keys", items[0].Name);
        Assert.Equal(1.0, items[0].BatteryLevel!.Value, 2);

        var cap404 = FindMyProtocol.EvaluateCapabilityError(404, "Private API not supported");
        Assert.False(cap404.IsSupported);
        Assert.Equal(FindMyProtocol.ICloudFindMyUrl, cap404.FallbackUrl);

        var cap401 = FindMyProtocol.EvaluateCapabilityError(401, "Unauthorized");
        Assert.False(cap401.IsSupported);
        Assert.Contains("authentication", cap401.Headline, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SignalRgbUdp_BuildsDrgbPacketDeduplicatesTransitionsAndRestoresPreviousMode()
    {
        byte[] pkt = SignalRgbService.BuildDrgbUdpPacket(0x38, 0xBD, 0xF8, ledCount: 10, timeoutSeconds: 3);
        Assert.Equal(2 + 10 * 3, pkt.Length);
        Assert.Equal(0x02, pkt[0]); // DRGB protocol
        Assert.Equal(3, pkt[1]);    // timeout
        Assert.Equal(0x38, pkt[2]);
        Assert.Equal(0xBD, pkt[3]);
        Assert.Equal(0xF8, pkt[4]);

        var svc = new SignalRgbService();
        svc.ConfigureUdp(new SignalRgbUdpConfig(Enabled: true, Host: "127.0.0.1", Port: 21324, LedCount: 8));

        var sentPackets = new List<byte[]>();
        // Transition Idle -> Gaming
        Assert.True(svc.TransitionToMode(SignalRgbMode.Gaming, p => sentPackets.Add(p), allowUriLaunch: false));
        Assert.Single(sentPackets);
        Assert.Equal(SignalRgbMode.Gaming, svc.CurrentMode);

        // Repeated Gaming transition must be deduplicated (no-op)
        Assert.False(svc.TransitionToMode(SignalRgbMode.Gaming, p => sentPackets.Add(p), allowUriLaunch: false));
        Assert.Single(sentPackets);

        // Exit Gaming -> restores previous Idle mode
        Assert.True(svc.RestorePreviousMode(p => sentPackets.Add(p), allowUriLaunch: false));
        Assert.Equal(SignalRgbMode.Idle, svc.CurrentMode);
        Assert.Equal(2, sentPackets.Count);
    }

    [Fact]
    public void SunshineStreamingEvaluator_DetectsVirtualDisplayAndDebouncesDisconnect()
    {
        var vddDisplays = new List<DisplayModeSnapshot>
        {
            new(@"\\.\DISPLAY1", "NVIDIA GeForce RTX 3060", 1920, 1080, 180, IsPrimary: false),
            new(@"\\.\DISPLAY2", "SudoVDA Virtual Display", 1920, 1080, 60, IsPrimary: true)
        };

        var activeEval = StreamingModeEvaluator.Evaluate(sunshineRunning: true, activeStreamSessionConfirmed: true, vddDisplays);
        Assert.True(activeEval.IsStreaming);
        Assert.True(activeEval.VirtualDisplayActive);

        var standbyDisplays = new List<DisplayModeSnapshot>
        {
            new(@"\\.\DISPLAY1", "NVIDIA GeForce RTX 3060", 1920, 1080, 180, IsPrimary: true)
        };
        var standbyEval = StreamingModeEvaluator.Evaluate(sunshineRunning: true, activeStreamSessionConfirmed: false, standbyDisplays);
        Assert.False(standbyEval.IsStreaming);

        var machine = new StreamingModeStateMachine(disconnectDebouncePolls: 2);
        var (changed1, isStr1) = machine.Update(activeEval);
        Assert.True(changed1);
        Assert.True(isStr1);

        // First inactive poll is debounced (handles brief reconnects without flicker)
        var (changed2, isStr2) = machine.Update(standbyEval);
        Assert.False(changed2);
        Assert.True(isStr2);

        // Second consecutive inactive poll cleanly exits Streaming Mode
        var (changed3, isStr3) = machine.Update(standbyEval);
        Assert.True(changed3);
        Assert.False(isStr3);
    }
}
