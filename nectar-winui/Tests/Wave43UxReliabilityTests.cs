using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave43UxReliabilityTests
{
    // ── 1. NekoDrop v3 Native Drag-Float Pill Matcher ──────────────────────────

    [Fact]
    public void NekoDropDragMatcher_MatchesExactNekoDropV3NativePillCapture()
    {
        // Exact WinSpy2 capture:
        // exe=C:\Program Files\nekodrop\nekodrop.exe | cls=NekoDrop.Shell.Native | title='NekoDrop' | style=0x94000000 | ex=0x8080088
        Assert.True(NekoDropDragMatcher.IsDragFloatMeta(
            exePath: @"C:\Program Files\nekodrop\nekodrop.exe",
            className: "NekoDrop.Shell.Native",
            titleLength: "NekoDrop".Length,
            style: 0x94000000u,
            exStyle: 0x08080088u));
    }

    [Theory]
    [InlineData(@"C:\Program Files\nekodrop\nekodrop.exe", "HwndWrapper[NekoDrop;;abc]", 8, 0x16CF0000u, 0x00000100u)] // Main titled window
    [InlineData(@"C:\Program Files\nekodrop\nekodrop.exe", "NekoDrop.Shell.Native", 8, 0x94C00000u, 0x08080088u)] // Has WS_CAPTION
    [InlineData(@"C:\Program Files\nekodrop\nekodrop.exe", "NekoDrop.Shell.Native", 8, 0x94000000u, 0x00080000u)] // Missing WS_EX_TOOLWINDOW
    [InlineData(@"C:\Program Files\nekodrop\nekodrop.exe", "NekoDrop.Shell.Native", 8, 0x94000000u, 0x00000080u)] // Missing WS_EX_LAYERED
    [InlineData(@"C:\Program Files\nekodrop\nekodrop.exe", "HwndWrapper[NekoDrop;;settings]", 18, 0x94000000u, 0x08080088u)] // Titled WPF window
    [InlineData(@"C:\Windows\explorer.exe", "NekoDrop.Shell.Native", 8, 0x94000000u, 0x08080088u)] // Wrong executable
    public void NekoDropDragMatcher_StillRejectsTitledMainSendSettingsAndNonNekoDropWindows(
        string exePath, string className, int titleLen, uint style, uint exStyle)
    {
        Assert.False(NekoDropDragMatcher.IsDragFloatMeta(exePath, className, titleLen, style, exStyle));
    }

    // ── 2. Middle-Click Drag Trigger State Machine ─────────────────────────────

    [Fact]
    public void MiddleClickDragTrigger_LeftDragPlusMiddleClickTriggersImmediately()
    {
        var trigger = new MiddleClickDragTrigger();

        // LMB held during file drag, MMB not yet pressed
        Assert.Equal(RadialTriggerKind.None, trigger.Evaluate(leftDown: true, middleDown: false, x: 500, y: 500, isExplorerOrDesktopForeground: false));

        // MMB pressed while LMB is held -> triggers immediately (even outside Explorer, e.g. dragging from browser/desktop)
        Assert.Equal(RadialTriggerKind.LeftDragMiddleClick, trigger.Evaluate(leftDown: true, middleDown: true, x: 500, y: 500, isExplorerOrDesktopForeground: false));

        // Holding MMB does not double-trigger
        Assert.Equal(RadialTriggerKind.None, trigger.Evaluate(leftDown: true, middleDown: true, x: 530, y: 500, isExplorerOrDesktopForeground: false));
    }

    [Fact]
    public void MiddleClickDragTrigger_ExplorerMiddleDragBeyond14PxTriggersOnce()
    {
        var trigger = new MiddleClickDragTrigger();

        // MMB down in Explorer -> does not trigger yet (could be a normal single click)
        Assert.Equal(RadialTriggerKind.None, trigger.Evaluate(leftDown: false, middleDown: true, x: 200, y: 200, isExplorerOrDesktopForeground: true));

        // Small jitter <= 14px -> still no trigger
        Assert.Equal(RadialTriggerKind.None, trigger.Evaluate(leftDown: false, middleDown: true, x: 214, y: 200, isExplorerOrDesktopForeground: true));

        // Drag > 14px -> triggers ExplorerMiddleDrag
        Assert.Equal(RadialTriggerKind.ExplorerMiddleDrag, trigger.Evaluate(leftDown: false, middleDown: true, x: 215, y: 200, isExplorerOrDesktopForeground: true));

        // Continued drag does not re-trigger
        Assert.Equal(RadialTriggerKind.None, trigger.Evaluate(leftDown: false, middleDown: true, x: 260, y: 240, isExplorerOrDesktopForeground: true));

        // Releasing MMB resets cleanly
        Assert.Equal(RadialTriggerKind.None, trigger.Evaluate(leftDown: false, middleDown: false, x: 260, y: 240, isExplorerOrDesktopForeground: true));
    }

    [Fact]
    public void MiddleClickDragTrigger_NormalBrowserSingleMiddleClickAndNonExplorerMiddleDragIgnored()
    {
        var trigger = new MiddleClickDragTrigger();

        // Browser tab middle-click & release -> NEVER triggers
        Assert.Equal(RadialTriggerKind.None, trigger.Evaluate(leftDown: false, middleDown: true, x: 400, y: 20, isExplorerOrDesktopForeground: false));
        Assert.Equal(RadialTriggerKind.None, trigger.Evaluate(leftDown: false, middleDown: false, x: 400, y: 20, isExplorerOrDesktopForeground: false));

        // Browser autoscroll middle-drag > 14px without LMB -> NEVER triggers
        Assert.Equal(RadialTriggerKind.None, trigger.Evaluate(leftDown: false, middleDown: true, x: 400, y: 300, isExplorerOrDesktopForeground: false));
        Assert.Equal(RadialTriggerKind.None, trigger.Evaluate(leftDown: false, middleDown: true, x: 400, y: 380, isExplorerOrDesktopForeground: false));
        Assert.Equal(RadialTriggerKind.None, trigger.Evaluate(leftDown: false, middleDown: false, x: 400, y: 380, isExplorerOrDesktopForeground: false));

        // Foreground classifier checks
        Assert.True(MiddleClickDragTrigger.IsExplorerOrDesktopForeground("explorer.exe", "CabinetWClass"));
        Assert.True(MiddleClickDragTrigger.IsExplorerOrDesktopForeground("explorer.exe", "Progman"));
        Assert.False(MiddleClickDragTrigger.IsExplorerOrDesktopForeground("brave.exe", "Chrome_WidgetWin_1"));
    }

    // ── 3. Separate Shelf vs. Drop Contextual Tab Routing ──────────────────────

    [Fact]
    public void ContextualOpenTab_RoutesCaughtFilesToShelf_AndGlobalOsDragToDrop()
    {
        // StageCaughtFile (screenshot/download) -> Shelf (9)
        Assert.Equal(ShellIntuitionEngine.TabShelf,
            ShellIntuitionEngine.ResolveContextualOpenTab(
                hasFreshCaughtFile: true,
                isMediaPlaying: true,
                isFocusRunning: true,
                unreadAlertsCount: 3,
                isGlobalOsFileDragActive: false));

        // Global OS file drag -> Drop (5) even when a caught file is also fresh
        Assert.Equal(ShellIntuitionEngine.TabDrop,
            ShellIntuitionEngine.ResolveContextualOpenTab(
                hasFreshCaughtFile: true,
                isMediaPlaying: true,
                isFocusRunning: true,
                unreadAlertsCount: 3,
                isGlobalOsFileDragActive: true));

        // Visual tab order contains both Shelf (9) and Drop (5) adjacently
        int shelfIdx = Array.IndexOf(ShellIntuitionEngine.IslandVisualTabOrder, ShellIntuitionEngine.TabShelf);
        int dropIdx = Array.IndexOf(ShellIntuitionEngine.IslandVisualTabOrder, ShellIntuitionEngine.TabDrop);
        Assert.True(shelfIdx >= 0 && dropIdx == shelfIdx + 1);
    }

    // ── 4. Alt+Tab Key-Pair Swallow State Machine ──────────────────────────────

    [Fact]
    public void AltTabKeyPairState_SwallowsBothTabDownAndTabUpWhileSwitcherVisible()
    {
        var state = new AltTabKeyPairState();

        // Plain Tab without Alt -> never swallowed
        Assert.False(state.ShouldSwallowTab(isKeyDown: true, isKeyUp: false, altDown: false, ctrlDown: false, switcherVisible: false));
        Assert.False(state.ShouldSwallowTab(isKeyDown: false, isKeyUp: true, altDown: false, ctrlDown: false, switcherVisible: false));

        // Ctrl+Alt+Tab -> not swallowed
        Assert.False(state.ShouldSwallowTab(isKeyDown: true, isKeyUp: false, altDown: true, ctrlDown: true, switcherVisible: false));

        // Alt+Tab down -> swallowed and records TabDownSwallowed
        Assert.True(state.ShouldSwallowTab(isKeyDown: true, isKeyUp: false, altDown: true, ctrlDown: false, switcherVisible: false));
        Assert.True(state.TabDownSwallowed);

        // Matching Tab key-up while switcher visible -> swallowed
        Assert.True(state.ShouldSwallowTab(isKeyDown: false, isKeyUp: true, altDown: true, ctrlDown: false, switcherVisible: true));
        Assert.False(state.TabDownSwallowed);

        // Subsequent Tab key-down and key-up while switcher remains visible -> both swallowed
        Assert.True(state.ShouldSwallowTab(isKeyDown: true, isKeyUp: false, altDown: true, ctrlDown: false, switcherVisible: true));
        Assert.True(state.ShouldSwallowTab(isKeyDown: false, isKeyUp: true, altDown: true, ctrlDown: false, switcherVisible: true));

        // Even if switcher closes right before Tab key-up arrives, matching Tab key-up is still swallowed cleanly
        Assert.True(state.ShouldSwallowTab(isKeyDown: true, isKeyUp: false, altDown: true, ctrlDown: false, switcherVisible: true));
        Assert.True(state.ShouldSwallowTab(isKeyDown: false, isKeyUp: true, altDown: false, ctrlDown: false, switcherVisible: false));
        // Next unrelated Tab key-up is not swallowed
        Assert.False(state.ShouldSwallowTab(isKeyDown: false, isKeyUp: true, altDown: false, ctrlDown: false, switcherVisible: false));
    }
}
