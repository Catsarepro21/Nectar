using System.Net;
using System.Text;
using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave41DailyDriverAndAuditTests
{
    [Fact]
    public void WakeAnchorEngine_RingBufferCapsAndMatchesTopology()
    {
        var engine = new WakeAnchorEngine();
        var mon1 = new MonitorAnchorTopology("0,0,1920,1080", 0, 0, 1920, 1080, 0, 0, 1920, 1040);
        var mon2 = new MonitorAnchorTopology("1920,0,3840,1080", 1920, 0, 3840, 1080, 1920, 0, 3840, 1040);
        var dual = new[] { mon2, mon1 }; // Unsorted order to verify deterministic signature
        var single = new[] { mon1 };

        Assert.Equal("0,0,1920,1080|1920,0,3840,1080", WakeAnchorEngine.BuildTopologySignature(dual));

        var baseTime = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < 16; i++)
        {
            var win = new WindowAnchorRecord((nint)(100 + i), "Code", 2000 + i, 100, 3200 + i, 900, 1, mon2.Key);
            engine.CaptureSnapshot(i % 2 == 0 ? dual : single, [win], baseTime.AddSeconds(i * 30));
        }

        Assert.Equal(WakeAnchorEngine.MaxSnapshots, engine.SnapshotCount);

        var bestDual = engine.FindBestSnapshotForTopology(new[] { mon1, mon2 });
        Assert.NotNull(bestDual);
        Assert.Equal(2, bestDual!.MonitorCount);
        Assert.Equal((nint)114, bestDual.Windows[0].Hwnd);

        // Clamping off-screen coordinates back into monitor work area
        var clamped = WakeAnchorEngine.ClampRectToWorkArea(-500, -100, 400, 600, mon1);
        Assert.Equal(0, clamped.Left);
        Assert.Equal(0, clamped.Top);
        Assert.True(clamped.Right <= mon1.WorkRight);
        Assert.True(clamped.Bottom <= mon1.WorkBottom);
    }

    [Fact]
    public void HeadphoneAutoMuteEngine_MutesOnlyOnHeadphoneToSpeakerTransition()
    {
        var engine = new HeadphoneAutoMuteEngine();
        engine.SeedInitialEndpoint("dev-hp-1", AudioEndpointFormFactor.Headphones);

        // Unplug headphones -> fallback to unmuted speakers => MUST mute
        Assert.True(engine.OnDefaultRenderEndpointChanged("dev-spk-1", AudioEndpointFormFactor.Speakers, newDeviceAlreadyMuted: false));

        // Plug headphones back in (Speakers -> Headphones) => must NOT mute
        Assert.False(engine.OnDefaultRenderEndpointChanged("dev-hp-1", AudioEndpointFormFactor.Headphones, newDeviceAlreadyMuted: false));

        // Switch Headphones -> Headset => must NOT mute
        Assert.False(engine.OnDefaultRenderEndpointChanged("dev-hs-2", AudioEndpointFormFactor.Headset, newDeviceAlreadyMuted: false));

        // Unplug headset -> speakers already muted => no redundant mute toast
        Assert.False(engine.OnDefaultRenderEndpointChanged("dev-spk-1", AudioEndpointFormFactor.Speakers, newDeviceAlreadyMuted: true));

        // Name hints work for Bluetooth earbuds / AirPods
        Assert.True(HeadphoneAutoMuteEngine.IsPersonalHeadphoneByNameHint("Rehan's AirPods Pro"));
        Assert.False(HeadphoneAutoMuteEngine.IsPersonalHeadphoneByNameHint("Realtek Digital Speakers"));
    }

    [Fact]
    public void FileLocksmithEngine_FlagsSystemCriticalProcessesAndFormatsSummary()
    {
        Assert.True(FileLocksmithEngine.IsCriticalOrSystemProcess(4, "System", 0, true));
        Assert.True(FileLocksmithEngine.IsCriticalOrSystemProcess(812, "lsass.exe", 3, true));
        Assert.True(FileLocksmithEngine.IsCriticalOrSystemProcess(1200, "explorer", 1000, true));
        Assert.True(FileLocksmithEngine.IsCriticalOrSystemProcess(2400, "customsvc", 3, false));
        Assert.False(FileLocksmithEngine.IsCriticalOrSystemProcess(4321, "notepad", 1, true));

        var lockers = new[]
        {
            new LockedByProcessInfo(4321, "Notepad", string.Empty, "Main Window", true, false)
        };
        string summary = FileLocksmithEngine.FormatLockSummary(@"C:\Users\Rehan\Downloads\report.pdf", lockers);
        Assert.Contains("report.pdf", summary);
        Assert.Contains("Notepad", summary);
        Assert.Contains("4321", summary);

        var svc = new FileLocksmithService();
        var protectedProc = new LockedByProcessInfo(4, "System", string.Empty, "Critical System", false, true);
        Assert.False(svc.TryCloseLockingProcess(protectedProc, out string refuseMsg));
        Assert.Contains("Refused", refuseMsg);
    }

    [Fact]
    public async Task LyricsService_TransientErrorDoesNotPoisonNegativeCache_WhileTrue404Does()
    {
        int calls = 0;
        var handler = new StubHttpHandler(req =>
        {
            calls++;
            // First 2 calls (get + search) fail with 503 Service Unavailable
            if (calls <= 2)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            // Third call succeeds on /api/get
            string json = """{"syncedLyrics":"[00:05.00]Hello Nectar","plainLyrics":"Hello Nectar","instrumental":false}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        using var lyrics = new LyricsService(http);

        var first = await lyrics.FetchLyricsAsync("Artist", "Track", durationSeconds: 180);
        Assert.Null(first);
        Assert.Equal(2, calls);

        // Because 503 is transient, retry MUST hit network and succeed
        var second = await lyrics.FetchLyricsAsync("Artist", "Track", durationSeconds: 180);
        Assert.NotNull(second);
        Assert.True(second!.HasSyncedLyrics);
        Assert.Equal(3, calls);

        // Now verify definitive 404 + empty search IS cached negatively
        int notFoundCalls = 0;
        var notFoundHandler = new StubHttpHandler(req =>
        {
            notFoundCalls++;
            if (req.RequestUri!.AbsolutePath.Contains("/api/get", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            };
        });

        using var http404 = new HttpClient(notFoundHandler);
        using var lyrics404 = new LyricsService(http404);

        Assert.Null(await lyrics404.FetchLyricsAsync("Unknown", "Missing", durationSeconds: 200));
        Assert.Equal(2, notFoundCalls);

        // Second call hits negative cache (no additional HTTP calls)
        Assert.Null(await lyrics404.FetchLyricsAsync("Unknown", "Missing", durationSeconds: 200));
        Assert.Equal(2, notFoundCalls);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
