using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave37AuditAndLyricsTests
{
    [Fact]
    public void LyricsService_ParseLrc_ParsesStandardAndMultiTimestampLinesSorted()
    {
        const string lrc = """
            [00:12.50]First line
            [00:05.00][00:25.125]Chorus repeat
            [00:18.00]Second line
            """;

        var lines = LyricsService.ParseLrc(lrc);
        Assert.Equal(4, lines.Count);
        Assert.Equal(TimeSpan.FromSeconds(5), lines[0].Timestamp);
        Assert.Equal("Chorus repeat", lines[0].Text);
        Assert.Equal(TimeSpan.FromMilliseconds(12500), lines[1].Timestamp);
        Assert.Equal("First line", lines[1].Text);
        Assert.Equal(TimeSpan.FromSeconds(18), lines[2].Timestamp);
        Assert.Equal(TimeSpan.FromMilliseconds(25125), lines[3].Timestamp);
        Assert.Equal("Chorus repeat", lines[3].Text);
    }

    [Fact]
    public void LyricsService_GetActiveLine_BinarySearchMatchesExactAndIntermediatePositions()
    {
        var lines = LyricsService.ParseLrc("[00:10.00]Intro\n[00:20.00]Verse\n[00:35.50]Chorus");

        Assert.Null(LyricsService.GetActiveLine(lines, TimeSpan.FromSeconds(4)));
        Assert.Equal("Intro", LyricsService.GetActiveLine(lines, TimeSpan.FromSeconds(10))?.Text);
        Assert.Equal("Intro", LyricsService.GetActiveLine(lines, TimeSpan.FromSeconds(19.9))?.Text);
        Assert.Equal("Verse", LyricsService.GetActiveLine(lines, TimeSpan.FromSeconds(22))?.Text);
        Assert.Equal("Chorus", LyricsService.GetActiveLine(lines, TimeSpan.FromSeconds(60))?.Text);
    }

    [Fact]
    public void LyricsService_ExtrapolatePosition_AdvancesWhenPlayingAndClampsAtEnd()
    {
        var t0 = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddSeconds(4.5);

        var playingPos = LyricsService.ExtrapolatePosition(
            TimeSpan.FromSeconds(10), t0, t1, isPlaying: true, playbackRate: 1.0, endTime: TimeSpan.FromSeconds(120));
        Assert.Equal(TimeSpan.FromSeconds(14.5), playingPos);

        var pausedPos = LyricsService.ExtrapolatePosition(
            TimeSpan.FromSeconds(10), t0, t1, isPlaying: false, playbackRate: 1.0, endTime: TimeSpan.FromSeconds(120));
        Assert.Equal(TimeSpan.FromSeconds(10), pausedPos);

        var clampedPos = LyricsService.ExtrapolatePosition(
            TimeSpan.FromSeconds(118), t0, t1, isPlaying: true, playbackRate: 1.0, endTime: TimeSpan.FromSeconds(120));
        Assert.Equal(TimeSpan.FromSeconds(120), clampedPos);
    }

    [Fact]
    public void SideStoreRefreshEngine_ClampsFutureTimestampSkew()
    {
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var future = now.AddHours(12);
        var snap = SideStoreRefreshEngine.Evaluate(future, now);
        Assert.True(snap.RemainingHours <= SideStoreRefreshEngine.SigningWindowDays * 24.0 + 0.001);
    }
}
