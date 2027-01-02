using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class ShellIntuitionTests
{
    [Fact]
    public void ResolveContextualOpenTab_RespectsStrictPriorityHierarchy()
    {
        // 1a. Active global OS file drag always wins -> Drop (5)
        Assert.Equal(ShellIntuitionEngine.TabDrop,
            ShellIntuitionEngine.ResolveContextualOpenTab(
                hasFreshCaughtFile: true,
                isMediaPlaying: true,
                isFocusRunning: true,
                unreadAlertsCount: 4,
                isGlobalOsFileDragActive: true));

        // 1b. Fresh caught screenshot/download -> Shelf (9)
        Assert.Equal(ShellIntuitionEngine.TabShelf,
            ShellIntuitionEngine.ResolveContextualOpenTab(
                hasFreshCaughtFile: true,
                isMediaPlaying: true,
                isFocusRunning: true,
                unreadAlertsCount: 4));

        // 2. Active playing media wins over Focus/Alerts/Status -> Media (1)
        Assert.Equal(ShellIntuitionEngine.TabMedia,
            ShellIntuitionEngine.ResolveContextualOpenTab(
                hasFreshCaughtFile: false,
                isMediaPlaying: true,
                isFocusRunning: true,
                unreadAlertsCount: 3));

        // 3. Running Focus timer wins over Alerts/Status (and paused media) -> Focus (4)
        Assert.Equal(ShellIntuitionEngine.TabFocus,
            ShellIntuitionEngine.ResolveContextualOpenTab(
                hasFreshCaughtFile: false,
                isMediaPlaying: false,
                isFocusRunning: true,
                unreadAlertsCount: 2));

        // 4. Unread BlueBubbles/Alerts win over Status -> Alerts (6)
        Assert.Equal(ShellIntuitionEngine.TabAlerts,
            ShellIntuitionEngine.ResolveContextualOpenTab(
                hasFreshCaughtFile: false,
                isMediaPlaying: false,
                isFocusRunning: false,
                unreadAlertsCount: 1));

        // 5. Fallback -> Status (0)
        Assert.Equal(ShellIntuitionEngine.TabStatus,
            ShellIntuitionEngine.ResolveContextualOpenTab(
                hasFreshCaughtFile: false,
                isMediaPlaying: false,
                isFocusRunning: false,
                unreadAlertsCount: 0));
    }

    [Fact]
    public void IsFreshCaughtFile_HonorsThirtySecondWindow()
    {
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 30, TimeSpan.Zero);
        Assert.True(ShellIntuitionEngine.IsFreshCaughtFile(now.AddSeconds(-5), now));
        Assert.True(ShellIntuitionEngine.IsFreshCaughtFile(now.AddSeconds(-30), now));
        Assert.False(ShellIntuitionEngine.IsFreshCaughtFile(now.AddSeconds(-31), now));
        Assert.False(ShellIntuitionEngine.IsFreshCaughtFile(null, now));
    }

    [Fact]
    public void StepVisualTab_MatchesVisualTabOrderIncludingAlertsAndCalendar()
    {
        int[] expected = [0, 1, 2, 3, 4, 9, 5, 8, 6, 7];
        Assert.Equal(expected, ShellIntuitionEngine.IslandVisualTabOrder);

        // Walk forward (wheel down: delta < 0) through all 9 tabs and wrap back to 0
        int cur = expected[0];
        var visitedForward = new List<int> { cur };
        for (int i = 0; i < expected.Length - 1; i++)
        {
            cur = ShellIntuitionEngine.StepVisualTab(cur, wheelDelta: -120);
            visitedForward.Add(cur);
        }
        Assert.Equal(expected, visitedForward.ToArray());
        Assert.Equal(0, ShellIntuitionEngine.StepVisualTab(7, wheelDelta: -120));

        // Walk backward (wheel up: delta > 0) from Status (0) -> Calendar (7) -> Alerts (6) -> Phone (8)
        Assert.Equal(7, ShellIntuitionEngine.StepVisualTab(0, wheelDelta: 120));
        Assert.Equal(6, ShellIntuitionEngine.StepVisualTab(7, wheelDelta: 120));
        Assert.Equal(8, ShellIntuitionEngine.StepVisualTab(6, wheelDelta: 120));
    }

    [Fact]
    public void ShouldSuppressHoverExpand_BlocksHeldMouseButtonsExceptOsFileDrag()
    {
        Assert.False(ShellIntuitionEngine.ShouldSuppressHoverExpand(false, false, false, isOsFileDragEntering: false));
        Assert.True(ShellIntuitionEngine.ShouldSuppressHoverExpand(true, false, false, isOsFileDragEntering: false));
        Assert.True(ShellIntuitionEngine.ShouldSuppressHoverExpand(false, true, false, isOsFileDragEntering: false));
        Assert.True(ShellIntuitionEngine.ShouldSuppressHoverExpand(false, false, true, isOsFileDragEntering: false));
        // OS file drag entering Drop zone must always expand immediately even with LMB held
        Assert.False(ShellIntuitionEngine.ShouldSuppressHoverExpand(true, false, false, isOsFileDragEntering: true));
    }

    [Fact]
    public void MultiFolderScreenshotDeduplication_NormalizesAndPreservesPriority()
    {
        var candidates = new[]
        {
            null,
            "",
            @"C:\Users\Rehan\Pictures\Screenshots\",
            @"c:\users\rehan\pictures\screenshots",
            @"C:\Users\Rehan\OneDrive\Pictures\Screenshots/",
            @"C:\Users\Rehan\OneDrive\Pictures\Screenshots"
        };

        var deduped = ShellIntuitionEngine.DeduplicateFolderPaths(candidates);
        Assert.Equal(2, deduped.Count);
        Assert.Equal(@"C:\Users\Rehan\Pictures\Screenshots", deduped[0]);
        Assert.Equal(@"C:\Users\Rehan\OneDrive\Pictures\Screenshots", deduped[1]);
    }

    [Fact]
    public void ClipboardBitmapDedupWindow_SkipsWithin1500MsOfFileScreenshot()
    {
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 10, TimeSpan.Zero);
        Assert.True(ShellIntuitionEngine.ShouldMaterializeClipboardBitmap(null, now));
        Assert.False(ShellIntuitionEngine.ShouldMaterializeClipboardBitmap(now.AddMilliseconds(-400), now));
        Assert.False(ShellIntuitionEngine.ShouldMaterializeClipboardBitmap(now.AddMilliseconds(-1500), now));
        Assert.True(ShellIntuitionEngine.ShouldMaterializeClipboardBitmap(now.AddMilliseconds(-1501), now));
    }

    [Fact]
    public void FlyoutDwellAndUniversalDismiss_EnforceHumanPacedTimingAndPinnedEscape()
    {
        Assert.Equal(2200, ShellIntuitionEngine.ComputeFlyoutDwellMs(FlyoutTriggerKind.KeyOrWheel));
        Assert.Equal(2200, ShellIntuitionEngine.ComputeFlyoutDwellMs(FlyoutTriggerKind.EdgeReveal));
        Assert.Equal(550, ShellIntuitionEngine.ComputeFlyoutDwellMs(FlyoutTriggerKind.PointerExit));
        Assert.Equal(190, ShellIntuitionEngine.IslandHoverIntentMs);
        Assert.Equal(260, ShellIntuitionEngine.DockPreviewHideGraceMs);

        // Escape and outside click dismiss both pinned and unpinned overlays
        Assert.True(ShellIntuitionEngine.ShouldDismissOnGlobalInput(isVisible: true, isPinned: true, isEscapeEdge: true, isOutsideClickEdge: false, isSuspended: false));
        Assert.True(ShellIntuitionEngine.ShouldDismissOnGlobalInput(isVisible: true, isPinned: true, isEscapeEdge: false, isOutsideClickEdge: true, isSuspended: false));
        Assert.True(ShellIntuitionEngine.ShouldDismissOnGlobalInput(isVisible: true, isPinned: false, isEscapeEdge: false, isOutsideClickEdge: true, isSuspended: false));

        // Never dismiss when hidden or suspended (e.g. open ComboBox or active drag)
        Assert.False(ShellIntuitionEngine.ShouldDismissOnGlobalInput(isVisible: false, isPinned: true, isEscapeEdge: true, isOutsideClickEdge: true, isSuspended: false));
        Assert.False(ShellIntuitionEngine.ShouldDismissOnGlobalInput(isVisible: true, isPinned: true, isEscapeEdge: true, isOutsideClickEdge: true, isSuspended: true));
    }

    [Fact]
    public void IsInPreviewCorridor_KeepsDiagonalTransitFromDockToPreviewAlive()
    {
        // Preview card at [400..652, 800..974], Dock icon centered at (526, 994)
        Assert.True(ShellIntuitionEngine.IsInPreviewCorridor(526, 880, 526, 994, 400, 800, 652, 974));
        // Diagonal transit halfway up toward the right edge of preview
        Assert.True(ShellIntuitionEngine.IsInPreviewCorridor(580, 984, 526, 994, 400, 800, 652, 974));
        // Far away outside corridor
        Assert.False(ShellIntuitionEngine.IsInPreviewCorridor(100, 984, 526, 994, 400, 800, 652, 974));
    }

    [Fact]
    public void ResolveBannerTargetTab_MapsTransientToastsToOwningTab()
    {
        Assert.Equal(ShellIntuitionEngine.TabShelf, ShellIntuitionEngine.ResolveBannerTargetTab("Screenshot Ready", "snip.png", "Drag out"));
        Assert.Equal(ShellIntuitionEngine.TabDrop, ShellIntuitionEngine.ResolveBannerTargetTab("NekoDrop", "AirDrop Ready", "2 nearby"));
        Assert.Equal(ShellIntuitionEngine.TabMedia, ShellIntuitionEngine.ResolveBannerTargetTab("Now Playing", "Song", "Artist"));
        Assert.Equal(ShellIntuitionEngine.TabAlerts, ShellIntuitionEngine.ResolveBannerTargetTab("iMessage · BlueBubbles", "+2 more", "Open Alerts"));
        Assert.Equal(ShellIntuitionEngine.TabClips, ShellIntuitionEngine.ResolveBannerTargetTab("Clean Copy", "Stripped tracking params", ""));
        Assert.Equal(ShellIntuitionEngine.TabPhone, ShellIntuitionEngine.ResolveBannerTargetTab("SideStore", "Refreshed", "iPhone"));
        Assert.Equal(ShellIntuitionEngine.TabControls, ShellIntuitionEngine.ResolveBannerTargetTab("Any", "Any", "Any", explicitTargetTab: ShellIntuitionEngine.TabControls));
    }
}
