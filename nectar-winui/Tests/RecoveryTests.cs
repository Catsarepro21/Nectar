using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class RecoveryTests
{
    private static readonly MonitorAnchorTopology Main = new("main", 0, 0, 1920, 1080, 0, 0, 1920, 1040);
    private static readonly MonitorAnchorTopology Left = new("left", -1280, 0, 0, 960, -1280, 0, 0, 920);
    private static readonly WindowAnchorRecord Editor = new(44, "Editor", -980, 96, -120, 780, 1, "left", 501, 601);

    [Fact]
    public void DisconnectNeverAppliesAnUnrelatedLayoutAutomatically()
    {
        var engine = new WakeAnchorEngine();
        engine.CaptureSnapshot([Left, Main], [Editor], DateTimeOffset.UtcNow);
        Assert.Null(engine.FindBestSnapshotForTopology([Main], exactOnly: true));
        Assert.Null(engine.FindBestSnapshotForTopology([]));
        Assert.NotNull(engine.FindBestSnapshotForTopology([Main]));
    }

    [Fact]
    public void ReconnectAfterExtendedSingleDisplayUsePreservesLastDualLayout()
    {
        var engine = new WakeAnchorEngine();
        var now = DateTimeOffset.UtcNow;
        engine.CaptureSnapshot([Left, Main], [Editor], now);
        for (int i = 1; i <= 30; i++)
            engine.CaptureSnapshot([Main], [Editor with { NormalLeft = i, MonitorKey = "main" }], now.AddMinutes(i));
        var saved = engine.FindBestSnapshotForTopology([Main, Left], exactOnly: true);
        Assert.Equal(Editor, Assert.Single(saved!.Windows));
        Assert.Equal(WakeAnchorEngine.MaxSnapshots, engine.SnapshotCount);
    }

    [Fact]
    public void DoNotMoveARecycledWindowHandle()
    {
        Assert.True(Editor.MatchesOwner(501, 601));
        Assert.False(Editor.MatchesOwner(500, 601));
        Assert.False(Editor.MatchesOwner(501, 602));
        Assert.False(Editor.MatchesOwner(0, 0));
    }

    [Fact]
    public void NegativeOriginsAndSmallWorkAreasClampWithoutThrowing()
    {
        Assert.Equal((-1280, 0, 0, 920), WakeAnchorEngine.ClampRectToWorkArea(-1800, -300, 400, 1600, Left));
        Assert.Equal((0, 0, 60, 50), WakeAnchorEngine.ClampRectToWorkArea(90, 20, 800, 700, Main with { WorkRight = 60, WorkBottom = 50 }));
    }

    [Theory]
    [InlineData("Ctrl+Shift+Space")]
    [InlineData("Ctrl+Alt+Shift+T")]
    [InlineData("Alt+Tab")]
    [InlineData("Win")]
    [InlineData("Alt+P+N")]
    [InlineData("Alt+Alt+F10")]
    public void RegistrationCheckSkipsReservedOrInvalidChords(string keys)
        => Assert.Null(DesktopRules.ProbeChord(keys));

    [Fact]
    public void RegistrationCheckUsesCanonicalWindowsChords()
    {
        Assert.Equal((3u, 0x78u), DesktopRules.ProbeChord("Control + F9 + Alt"));
        Assert.Equal((5u, 0x4Eu), DesktopRules.ProbeChord("Shift+Alt+N"));
        Assert.Equal((3u, 0x25u), DesktopRules.ProbeChord("Ctrl+Alt+ArrowLeft"));
    }
}
