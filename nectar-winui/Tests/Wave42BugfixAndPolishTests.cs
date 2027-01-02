using System.IO.Compression;
using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave42BugfixAndPolishTests
{
    // ── 1. NekoDrop corner drag-float matcher & global OS drag grace ──────────

    [Fact]
    public void NekoDropDragMatcher_MatchesFramelessWpfDragFloatPill()
    {
        uint exStyle = NekoDropDragMatcher.WsExToolWindow | NekoDropDragMatcher.WsExLayered;
        Assert.True(NekoDropDragMatcher.IsDragFloatMeta(
            exePath: @"C:\Program Files\NekoDrop\NekoDrop.exe",
            className: "HwndWrapper[NekoDrop.exe;;a1b2c3d4-0000-0000-0000-000000000000]",
            titleLength: 0,
            style: 0x80000000u, // WS_POPUP, no WS_CAPTION
            exStyle: exStyle));
    }

    [Theory]
    [InlineData(@"C:\Program Files\NekoDrop\NekoDrop.exe", "HwndWrapper[NekoDrop;;1]", 8, 0u, 0x00080080u)] // titled Main/Send window
    [InlineData(@"C:\Program Files\NekoDrop\NekoDrop.exe", "HwndWrapper[NekoDrop;;1]", 0, 0x00C00000u, 0x00080080u)] // has WS_CAPTION
    [InlineData(@"C:\Program Files\NekoDrop\NekoDrop.exe", "HwndWrapper[NekoDrop;;1]", 0, 0u, 0x00080000u)] // missing WS_EX_TOOLWINDOW
    [InlineData(@"C:\Program Files\NekoDrop\NekoDrop.exe", "HwndWrapper[NekoDrop;;1]", 0, 0u, 0x00000080u)] // missing WS_EX_LAYERED
    [InlineData(@"C:\Program Files\NekoDrop\NekoDrop.exe", "Chrome_WidgetWin_1", 0, 0u, 0x00080080u)] // non-WPF class
    [InlineData(@"C:\Windows\explorer.exe", "HwndWrapper[Explorer;;1]", 0, 0u, 0x00080080u)] // wrong process
    [InlineData(null, "HwndWrapper[NekoDrop;;1]", 0, 0u, 0x00080080u)]
    public void NekoDropDragMatcher_RejectsNonDragFloatWindows(
        string? exePath, string className, int titleLen, uint style, uint exStyle)
    {
        Assert.False(NekoDropDragMatcher.IsDragFloatMeta(exePath, className, titleLen, style, exStyle));
    }

    [Fact]
    public void NekoDropDragMatcher_GlobalDragReleaseGraceHoldsUntil180Ms()
    {
        long releaseAt = 10_000;
        long deadline = releaseAt + NekoDropDragMatcher.GlobalDragReleaseGraceMs;
        Assert.False(NekoDropDragMatcher.ShouldExpireGlobalDragRelease(true, leftButtonDown: true, deadline, deadline + 50));
        Assert.False(NekoDropDragMatcher.ShouldExpireGlobalDragRelease(true, leftButtonDown: false, deadline, releaseAt + 179));
        Assert.True(NekoDropDragMatcher.ShouldExpireGlobalDragRelease(true, leftButtonDown: false, deadline, deadline));
        Assert.True(NekoDropDragMatcher.ShouldExpireGlobalDragRelease(true, leftButtonDown: false, deadline, deadline + 40));
    }

    // ── 2. Screenshot auto-peek hold predicate & Thin-Strip resting mode ──────

    [Fact]
    public void ShouldHoldIslandExpanded_PreventsCollapseRaceDuringScreenshotAutoPeekAndOsDrag()
    {
        // Screenshot auto-peek alone holds expanded so _collapseDelayTimer never races _caughtFilePeekTimer
        Assert.True(ShellIntuitionEngine.ShouldHoldIslandExpanded(
            bannerReplyInFlight: false, showingBanner: false, caughtFileAutoPeeking: true, globalOsFileDragActive: false));

        // Active global OS file drag holds expanded
        Assert.True(ShellIntuitionEngine.ShouldHoldIslandExpanded(
            bannerReplyInFlight: false, showingBanner: false, caughtFileAutoPeeking: false, globalOsFileDragActive: true));

        // Reply in flight requires banner showing
        Assert.True(ShellIntuitionEngine.ShouldHoldIslandExpanded(
            bannerReplyInFlight: true, showingBanner: true, caughtFileAutoPeeking: false, globalOsFileDragActive: false));
        Assert.False(ShellIntuitionEngine.ShouldHoldIslandExpanded(
            bannerReplyInFlight: true, showingBanner: false, caughtFileAutoPeeking: false, globalOsFileDragActive: false));

        // Idle expanded state can auto-collapse normally
        Assert.False(ShellIntuitionEngine.ShouldHoldIslandExpanded(
            bannerReplyInFlight: false, showingBanner: false, caughtFileAutoPeeking: false, globalOsFileDragActive: false));
    }

    [Fact]
    public void ShouldUseThinStripRestingMode_HonorsOptInAndFullscreenVideoWhileExpandingOnHover()
    {
        Assert.True(ShellIntuitionEngine.ShouldUseThinStripRestingMode(
            thinStripOptIn: true, isExpanded: false, showingBanner: false, showingHud: false,
            isPointerInside: false, isFullscreenVideoForeground: false));

        Assert.True(ShellIntuitionEngine.ShouldUseThinStripRestingMode(
            thinStripOptIn: false, isExpanded: false, showingBanner: false, showingHud: false,
            isPointerInside: false, isFullscreenVideoForeground: true));

        // Hovered, expanded, banner, or HUD must exit thin-strip immediately
        Assert.False(ShellIntuitionEngine.ShouldUseThinStripRestingMode(
            thinStripOptIn: true, isExpanded: false, showingBanner: false, showingHud: false,
            isPointerInside: true, isFullscreenVideoForeground: true));
        Assert.False(ShellIntuitionEngine.ShouldUseThinStripRestingMode(
            thinStripOptIn: true, isExpanded: true, showingBanner: false, showingHud: false,
            isPointerInside: false, isFullscreenVideoForeground: true));
    }

    // ── 3. Radial Ring: folder-zip, multi-file Drop Tray, Back parity, grace ──

    [Fact]
    public void RadialRing_PromotesDropTrayAcrossAllCategories_AndImageSubRingHasBack()
    {
        string[] samples =
        [
            "photo.png",
            "clip.mp4",
            "notes.md",
            "bracket.stl",
            "archive.bin"
        ];

        foreach (string sample in samples)
        {
            var slices = RadialRingEngine.BuildSlicesForFile(sample);
            Assert.Equal(6, slices.Count);
            Assert.Contains(slices, s => s.ActionId == "stage_drop" && s.Label == "Shelf" && s.Subtitle == "Hold on Shelf");
            Assert.DoesNotContain(slices, s => s.ActionId == "shelf_1hr");
        }

        var imageSub = RadialRingEngine.BuildConvertSubSlices("photo.png");
        Assert.Equal(6, imageSub.Count);
        Assert.Contains(imageSub, s => s.ActionId == "convert_back" && s.Label == "Back");
    }

    [Fact]
    public void RadialRing_ValidateDrop_AllowsFolderZipAndMultiFileDropTray()
    {
        Assert.True(RadialRingEngine.ValidateDrop("compress", itemCount: 1, hasFolder: true).Allowed);
        Assert.True(RadialRingEngine.ValidateDrop("compress", itemCount: 3, hasFolder: true).Allowed);
        Assert.False(RadialRingEngine.ValidateDrop("stage_drop", itemCount: 1, hasFolder: true).Allowed);

        Assert.True(RadialRingEngine.ValidateDrop("stage_drop", itemCount: 4, hasFolder: false).Allowed);
        Assert.True(RadialRingEngine.ValidateDrop("compress", itemCount: 4, hasFolder: false).Allowed);
        Assert.True(RadialRingEngine.ValidateDrop("share", itemCount: 4, hasFolder: false).Allowed);
        Assert.True(RadialRingEngine.ValidateDrop("copy_path", itemCount: 4, hasFolder: false).Allowed);
        Assert.False(RadialRingEngine.ValidateDrop("strip_exif", itemCount: 2, hasFolder: false).Allowed);
    }

    [Fact]
    public void RadialRing_CompressPathsToZip_SupportsFoldersAndMultipleFiles()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "nectar_zip_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            string folder = Path.Combine(tempRoot, "Assets");
            Directory.CreateDirectory(folder);
            string nestedFile = Path.Combine(folder, "readme.txt");
            string looseFile = Path.Combine(tempRoot, "spec.txt");
            File.WriteAllText(nestedFile, "hello folder");
            File.WriteAllText(looseFile, "hello file");

            string outZip = Path.Combine(tempRoot, "bundle.zip");
            var res = RadialRingEngine.CompressPathsToZip([folder, looseFile], outZip);
            Assert.True(res.Success, res.Detail);
            Assert.True(File.Exists(outZip));

            using var archive = ZipFile.OpenRead(outZip);
            var names = archive.Entries.Select(e => e.FullName).ToList();
            Assert.Contains("Assets/readme.txt", names);
            Assert.Contains("spec.txt", names);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RadialRing_DragReleaseGrace_HoldsRingOpenFor180MsAfterMouseUp()
    {
        long shownAt = 1_000;
        long releasedAt = 1_500;
        Assert.False(RadialRingEngine.ShouldHideAfterDragRelease(true, leftButtonDown: true, shownAt, 0, 1_450));
        Assert.False(RadialRingEngine.ShouldHideAfterDragRelease(true, leftButtonDown: false, shownAt, releasedAt, releasedAt + 28));
        Assert.False(RadialRingEngine.ShouldHideAfterDragRelease(true, leftButtonDown: false, shownAt, releasedAt, releasedAt + 179));
        Assert.True(RadialRingEngine.ShouldHideAfterDragRelease(true, leftButtonDown: false, shownAt, releasedAt, releasedAt + 180));
    }

    // ── 4. ShakeShelfEngine CAD/3D/creative & titlebar/text exclusions ────────

    [Theory]
    [InlineData("blender.exe")]
    [InlineData("Fusion360.exe")]
    [InlineData("SOLIDWORKS.exe")]
    [InlineData("FreeCAD.exe")]
    [InlineData("Photoshop.exe")]
    [InlineData("Illustrator.exe")]
    [InlineData("Figma.exe")]
    [InlineData("CLIPStudioPaint.exe")]
    [InlineData("krita.exe")]
    [InlineData("Aseprite.exe")]
    [InlineData("gimp-2.10.exe")]
    [InlineData("DaVinciResolve.exe")]
    [InlineData("Adobe Premiere Pro.exe")]
    public void ShakeShelfEngine_ExcludesCadAndCreativeProcesses(string proc)
    {
        Assert.True(ShakeShelfEngine.IsExcludedForegroundProcess(proc));
        Assert.True(ShakeShelfEngine.ShouldSuppressShakeTrigger(proc, false, false));
    }

    [Fact]
    public void ShakeShelfEngine_AllowsNormalApps_SuppressesTitlebarDragAndTextSelection()
    {
        Assert.False(ShakeShelfEngine.IsExcludedForegroundProcess("explorer.exe"));
        Assert.False(ShakeShelfEngine.ShouldSuppressShakeTrigger("explorer.exe", false, false));
        Assert.True(ShakeShelfEngine.ShouldSuppressShakeTrigger("explorer.exe", isDraggingWindowTitlebar: true, isActiveTextSelection: false));
        Assert.True(ShakeShelfEngine.ShouldSuppressShakeTrigger("notepad.exe", isDraggingWindowTitlebar: false, isActiveTextSelection: true));
    }

    // ── 5. MediaService SMTC blacklist & noisy browser filter ─────────────────

    [Fact]
    public void MediaSourceFilter_BlocksBlacklistedAndNoisyBrowserSessions()
    {
        string[] blacklist = ["msedge.exe", "discord"];

        Assert.True(MediaSourceFilter.ShouldIgnoreSource("MSEdge.exe", blacklist, isPlaying: true, title: "Video"));
        Assert.True(MediaSourceFilter.ShouldIgnoreSource("Discord.exe", blacklist, isPlaying: true, title: "Call"));

        // Muted or idle empty-title browser session ignored even when not on explicit blacklist
        Assert.True(MediaSourceFilter.ShouldIgnoreSource("chrome.exe", [], isPlaying: false, title: "", ignoreMutedOrIdleBrowsers: true));
        Assert.True(MediaSourceFilter.ShouldIgnoreSource("chrome.exe", [], isPlaying: true, title: "YouTube", ignoreMutedOrIdleBrowsers: true, isMutedSession: true));

        // Active unmuted browser playback & dedicated players allowed
        Assert.False(MediaSourceFilter.ShouldIgnoreSource("chrome.exe", [], isPlaying: true, title: "Lofi Girl", ignoreMutedOrIdleBrowsers: true, isMutedSession: false));
        Assert.False(MediaSourceFilter.ShouldIgnoreSource("Spotify.exe", blacklist, isPlaying: false, title: "", ignoreMutedOrIdleBrowsers: true));
    }

    // ── 6. AgentHookService collapsed ear visual states ───────────────────────

    [Fact]
    public void AgentHookService_ResolvesWorkingWaitingDoneAndHiddenStates()
    {
        Assert.Equal(AgentSessionVisualState.Working, AgentHookService.ResolveVisualState(
            new AgentHookEvent("Claude Code", "running", "Editing files", null, false)));
        Assert.Equal(AgentSessionVisualState.WaitingApproval, AgentHookService.ResolveVisualState(
            new AgentHookEvent("Claude Code", "running", "Approve bash?", "rm -rf build", true)));
        Assert.Equal(AgentSessionVisualState.WaitingApproval, AgentHookService.ResolveVisualState(
            new AgentHookEvent("Codex", "waiting_input", "Needs confirmation", null, false)));
        Assert.Equal(AgentSessionVisualState.Done, AgentHookService.ResolveVisualState(
            new AgentHookEvent("Claude Code", "completed", "Tests passed", null, false)));
        Assert.Equal(AgentSessionVisualState.Hidden, AgentHookService.ResolveVisualState(null));
    }

    // ── 7. GamingModeRules borderless fullscreen detection ────────────────────

    [Fact]
    public void GamingModeRules_DetectsBorderlessGameWithinToleranceAndRejectsMaximizedApps()
    {
        // Borderless game covering 2560x1440 monitor (even with ±2 px drift or WS_CAPTION retained)
        Assert.True(GamingModeRules.IsGenuineBorderlessFullscreen(
            procName: "Valorant-Win64-Shipping.exe",
            className: "UnrealWindow",
            isVisible: true,
            isIconic: false,
            winLeft: 1, winTop: 0, winRight: 2559, winBottom: 1440,
            clientWidth: 2558, clientHeight: 1440,
            monLeft: 0, monTop: 0, monRight: 2560, monBottom: 1440));

        // Standard maximized app with visible titlebar (clientHeight = 1400 < 1440 - 20) -> rejected
        Assert.False(GamingModeRules.IsGenuineBorderlessFullscreen(
            procName: "MyCustomApp.exe",
            className: "AppWindow",
            isVisible: true,
            isIconic: false,
            winLeft: 0, winTop: 0, winRight: 2560, winBottom: 1440,
            clientWidth: 2560, clientHeight: 1400,
            monLeft: 0, monTop: 0, monRight: 2560, monBottom: 1440));

        // Browser / Explorer in F11 fullscreen -> excluded via NonGameProcesses
        Assert.False(GamingModeRules.IsGenuineBorderlessFullscreen(
            procName: "chrome.exe",
            className: "Chrome_WidgetWin_1",
            isVisible: true,
            isIconic: false,
            winLeft: 0, winTop: 0, winRight: 2560, winBottom: 1440,
            clientWidth: 2560, clientHeight: 1440,
            monLeft: 0, monTop: 0, monRight: 2560, monBottom: 1440));
    }
}
