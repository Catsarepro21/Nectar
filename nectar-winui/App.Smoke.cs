#if CI_SMOKE || DEBUG
using Microsoft.UI.Xaml;
using Nectar.WinUI.Services;
using Nectar.WinUI.Windows;
using W = Nectar.WinUI.Interop.Win32InteropHelper;

namespace Nectar.WinUI;

public partial class App
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);


    // One UI-thread sequence owns the desktop. The workflow waits for a positive completion signal.
    private async void StartSmokeControlWatcherIfEnabled()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("NECTAR_VISUAL_SMOKE") != "1") return;
        string? workspace = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE");
        if (string.IsNullOrWhiteSpace(workspace)) return;
        string output = Path.Combine(workspace, "smoke-artifacts");
        try
        {
            Directory.CreateDirectory(Path.Combine(output, "frames"));
            await RunVisualChecksAsync(workspace, output);
            File.WriteAllText(Path.Combine(output, "complete.txt"), "All scenes passed");
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(output, "failed.txt"), ex.ToString());
            Environment.Exit(1);
        }
    }

    private async Task RunVisualChecksAsync(string workspace, string output)
    {
        var island = _islandWindow ?? throw new InvalidOperationException("Missing notch");
        var dock = _dockWindow ?? throw new InvalidOperationException("Missing Dock");
        if (AltTabHook.SurfaceCreated) throw new InvalidOperationException("Switcher constructed before first use");
        var bounds = W.GetPrimaryMonitorInfo(IntPtr.Zero).rcMonitor;
        int width = bounds.Width, height = bounds.Height;
        int cx = bounds.Left + width / 2, cy = bounds.Top + height / 2, frame = 0;

        async Task Capture(string name, int w = 0, int h = 0, int top = 0)
        {
            w = w == 0 ? width : Math.Min(w, width);
            h = h == 0 ? height : Math.Min(h, height);
            string? file = await Task.Run(() => ScreenCaptureService.SaveRegionPngAsync(cx - w / 2, bounds.Top + top, w, h));
            if (file is null || !File.Exists(file)) throw new IOException("Missing capture " + name);
            File.Move(file, Path.Combine(output, name), true);
        }

        async Task Burst(string name, int count)
        {
            string last = "";
            for (int i = 0; i < count; i++)
            {
                await Task.Delay(110);
                last = Path.Combine("frames", $"vid_{frame++:D3}.png");
                await Capture(last);
            }
            File.Copy(Path.Combine(output, last), Path.Combine(output, name), true);
        }

        static async Task WaitFor(Func<bool> ready, string scene)
        {
            for (int i = 0; i < 60; i++)
            {
                if (ready()) return;
                await Task.Delay(50);
            }
            throw new TimeoutException("Scene did not become visible: " + scene);
        }

        static void Present(Window window)
        {
            window.Activate();
            W.SetWindowPos(WinRT.Interop.WindowNative.GetWindowHandle(window), W.HWND_TOPMOST, 0, 0, 0, 0,
                W.SWP_NOMOVE | W.SWP_NOSIZE | W.SWP_SHOWWINDOW);
        }

        // Keep the hosted runner's terminal output out of desktop captures.
        if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted")
        {
            W.EnumWindows((window, _) =>
            {
                var name = new System.Text.StringBuilder(128);
                W.GetClassNameW(window, name, name.Capacity);
                if (name.ToString() is "ConsoleWindowClass" or "CASCADIA_HOSTING_WINDOW_CLASS")
                    W.ShowWindow(window, W.SW_MINIMIZE);
                return true;
            }, IntPtr.Zero);
        }
        await Task.Delay(700);
        SetCursorPos(cx, cy);
        // The runner has no iPhone. Exercise the real proxy and DWM resource ownership
        // against a disposable, local WinUI source without invoking the companion.
        var phoneSource = new Window
        {
            Title = "Nectar phone handoff test",
            Content = new Microsoft.UI.Xaml.Controls.Grid
            {
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.DarkSlateGray),
                Children = { new Microsoft.UI.Xaml.Controls.TextBlock
                {
                    Text = "Local thumbnail fixture", HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center, FontSize = 19
                } }
            }
        };
        PhoneTransitionWindow? phoneProxy = null;
        var sourceHwnd = WinRT.Interop.WindowNative.GetWindowHandle(phoneSource);
        var phoneTarget = new PhoneRect(bounds.Right - 260, bounds.Top + 85, 240, Math.Min(480, height - 120));
        var phoneAnchor = new PhoneRect(cx - 120, bounds.Top + 36, (int)(phoneTarget.Width * .88), (int)(phoneTarget.Height * .88));
        try
        {
            if (System.Runtime.InteropServices.Marshal.SizeOf<W.DWM_THUMBNAIL_PROPERTIES>() != 48)
                throw new InvalidOperationException("Incorrect native thumbnail structure alignment");
            Present(phoneSource);
            W.SetWindowPos(sourceHwnd, W.HWND_TOPMOST, phoneTarget.Left, phoneTarget.Top,
                phoneTarget.Width, phoneTarget.Height, W.SWP_NOACTIVATE);
            phoneProxy = new PhoneTransitionWindow();
            phoneProxy.ShowAt(phoneAnchor, connecting: true);
            await Task.Delay(80);
            await Capture("ci-phone-connecting.png");
            using (var cancel = new CancellationTokenSource(65))
            {
                try { await phoneProxy.GlideAsync(phoneTarget, false, cancel.Token); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            }
            await phoneProxy.GlideAsync(phoneAnchor, true, CancellationToken.None);
            if (phoneProxy.CurrentRect != phoneAnchor) throw new InvalidOperationException("Phone proxy reversal did not settle");
            await phoneProxy.GlideAsync(phoneTarget, false, CancellationToken.None);
            if (phoneProxy.CurrentRect != phoneTarget) throw new InvalidOperationException("Phone proxy did not settle at target");
            bool thumbnail = phoneProxy.BindThumbnail(sourceHwnd, immediatelyVisible: false);
            bool cloaked;
            using (var lease = new PhoneCloakLease(cloak =>
            {
                int value = cloak ? 1 : 0;
                return W.DwmSetWindowAttribute(sourceHwnd, W.DWMWA_CLOAK, ref value, sizeof(int)) == 0;
            }))
            {
                cloaked = lease.TryAcquire();
                if (thumbnail && cloaked)
                {
                    await phoneProxy.RevealThumbnailAsync(CancellationToken.None);
                    await Capture("ci-phone-thumbnail.png");
                    await phoneProxy.GlideAsync(phoneAnchor, true, CancellationToken.None);
                }
            }
            W.DwmFlush();
            if (W.IsWindowCloaked(sourceHwnd)) throw new InvalidOperationException("Phone handoff left source cloaked");
            File.WriteAllText(Path.Combine(output, "phone-handoff.txt"),
                $"Proxy reversal and exact target passed; thumbnail registered={thumbnail}; DWM cloak supported={cloaked}; source uncloaked.");
        }
        finally
        {
            phoneProxy?.TearDown();
            phoneSource.Close();
        }
        await Task.Delay(250);
        MakeRoomForDesktopTools();
        var tools = new DesktopToolsWindow();
        try
        {
            tools.AddFromSearch(Path.Combine(workspace, "README.md"));
            tools.AddFromSearch(Path.Combine(workspace, "SETTINGS.md"));
            tools.ExerciseNavigation();
            Present(tools);
            await WaitFor(() => ((FrameworkElement)tools.Content).IsLoaded, "Desktop tools");
            await Task.Delay(450);
            await Capture("ci-desktop-tools.png");
            tools.ShowPage("Welcome");
            await Task.Delay(350);
            await Capture("ci-welcome.png");
            tools.ShowPage("Tour");
            await Task.Delay(350);
            tools.VerifyTourLayout();
            await Capture("ci-gesture-practice.png");
        }
        finally { tools.Close(); }

        var settings = new SettingsWindow();
        try
        {
            Present(settings);
            await WaitFor(() => ((FrameworkElement)settings.Content).IsLoaded, "Settings");
            foreach (string page in new[] { "general", "appearance", "shell", "shortcuts", "tools", "notifications", "connections", "catalog", "updates", "advanced" })
            {
                settings.ExerciseSettingsPage(page);
                if (page is "general" or "appearance" or "shell" or "connections" or "updates")
                {
                    await Task.Delay(160);
                    await Capture("ci-settings-" + page + ".png");
                }
            }
            settings.ExerciseSettingsSearch();
            settings.ExerciseSetup();
            await Task.Delay(450);
            await Capture("ci-setup.png");
            settings.ExerciseDashboard();
            await Task.Delay(420);
            await Capture("ci-diagnostics.png");
            File.WriteAllText(Path.Combine(output, "motion.txt"), await settings.ExerciseMotionAsync());
        }
        finally { settings.Close(); }

        island.CollapseForCapture();
        await Task.Delay(450);
        await Capture("desktop-full.png");
        await Capture("ci-izzy-notch.png", 380, 96);
        await Capture("island-collapsed.png", 800, 260);
        island.OpenExpandedTab(0, openedExternally: true);
        string[] names = ["status", "media", "controls", "clips", "focus", "drop", "alerts", "calendar", "phone", "shelf"];
        string smokePdf = Path.Combine(Path.GetTempPath(), "Nectar_Architecture_Brief.pdf");
        if (!File.Exists(smokePdf)) File.WriteAllText(smokePdf, "%PDF-1.4\n%Nectar visual smoke fixture\n");
        for (int index = 0; index < names.Length; index++)
        {
            if (index == 9)
            {
                // Stage realistic sample files (PNG screenshot + PDF + README) so the Shelf card strip renders populated cards.
                island.StageDropFilesAndOpen([Path.Combine(output, "island-collapsed.png"), smokePdf, Path.Combine(workspace, "README.md")]);
                await Task.Delay(180);
            }
            if (index != 0) island.InvokeSmokeTab(index);
            await WaitFor(() => island.SmokeTabVisible(index), names[index]);
            await Task.Delay(420);
            if (index == 1) await WaitFor(island.SmokeMediaFits, "full media controls");
            await Capture($"island-tab-{names[index]}.png", 900, 360);
            if (index == 0) await Capture("island-expanded.png", 900, 520);
            if (index == 8) await Burst("ci-notch-phone.png", 4);
            if (!island.SmokeTabVisible(index)) throw new InvalidOperationException("Tab changed during " + names[index]);
            if (index == 9) island.ClearSmokeDrop();
        }
        island.CollapseForCapture();
        await Task.Delay(350);

        var search = SearchPanel;
        dock.RevealForSearch();
        search.ShowPalette("blu");
        await Burst("ci-search-dock.png", 6);
        await Capture("dock-bottom.png", 1200, 180, Math.Max(0, height - 180));
        search.ShowPalette("onboarding");
        await WaitFor(() => search.SmokeQueryVisible("onboarding", "tools:Welcome"), "onboarding search");
        search.ShowPalette("? share");
        await Task.Delay(400);
        await Capture("ci-browse-share.png");
        search.ExerciseGuide();
        search.HidePalette();
        await Task.Delay(350);

        SetCursorPos(cx, cy);
        var ring = FileRing;
        ring.ShowAtCursor(null, openedForDrag: false);
        await Task.Delay(340);
        SetCursorPos(cx, cy - 114);
        await Burst("ci-radial-ring.png", 4);
        ring.HideRing();
        SetCursorPos(cx, cy);
        await Task.Delay(350);
        VolumePanel.ShowFromEdge();
        await Task.Delay(120);
        VolumePanel.HideFlyout();
        await Task.Delay(45);
        VolumePanel.ShowFromEdge();
        await Task.Delay(320);
        if (!W.IsWindowVisible(WinRT.Interop.WindowNative.GetWindowHandle(VolumePanel)))
            throw new InvalidOperationException("Volume flyout was hidden by stale close completion");
        await Task.Delay(130);
        await Capture("ci-volume.png");
        VolumePanel.HideFlyout();
        await Task.Delay(350);
        var brightness = LightPanel;
        brightness.ShowCompactPreview();
        await Burst("ci-brightness-compact.png", 3);
        brightness.ExpandFromCompact();
        await Task.Delay(100);
        brightness.DismissSmokePreview();
        await Task.Delay(45);
        brightness.ExpandFromCompact();
        await Burst("ci-brightness-flyout.png", 4);
        if (!W.IsWindowVisible(WinRT.Interop.WindowNative.GetWindowHandle(brightness)))
            throw new InvalidOperationException("Brightness flyout was hidden by stale close completion");
        brightness.DismissSmokePreview();
        await Task.Delay(380);
        AltTabHook.OpenForSmoke();
        await WaitFor(() => AltTabHook.SurfaceCreated, "first switcher request");
        var switcher = AltTabHook.SmokeSurface ?? throw new InvalidOperationException("Missing switcher");
        await WaitFor(() => W.IsWindowVisible(WinRT.Interop.WindowNative.GetWindowHandle(switcher)), "visible switcher");
        await Task.Delay(380);
        if (!switcher.SmokePreviewFits()) throw new InvalidOperationException("Switcher thumbnail overlaps title or is unavailable");
        await Capture("ci-alttab.png");
        int size = Math.Min(540, Math.Min(width, height));
        await Capture("ci-alttab-closeup.png", size, size, (height - size) / 2);
        switcher.CycleSelection(1);
        await Task.Delay(270);
        await Capture("ci-alttab-cycled.png", size, size, (height - size) / 2);
        switcher.CancelAndHide();
        var switcherHwnd = WinRT.Interop.WindowNative.GetWindowHandle(switcher);
        await WaitFor(() => !W.IsWindowVisible(switcherHwnd), "switcher closed");
        // Exercise the native Windows file payload, not just a simulated string.
        string badgeFixture = Path.Combine(output, "Sample download.pdf");
        string archiveFixture = Path.Combine(output, "Sample archive.zip");
        string imageFixture = Path.Combine(output, "Sample image.png");
        File.WriteAllText(badgeFixture, "%PDF-1.4\n% Local badge fixture");
        File.WriteAllText(archiveFixture, "Local badge fixture");
        File.Copy(Path.Combine(output, "ci-phone-connecting.png"), imageFixture, true);
        foreach (string file in new[] { badgeFixture, archiveFixture, imageFixture })
        {
            if (!string.Equals(Nectar.WinUI.Interop.ShellFileDrag.ReadHdropForSmoke(file), file, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Native CF_HDROP did not contain the full staged path");
            island.StageDropFileAndOpen(file);
            await WaitFor(() => island.SmokeDropContains(file), "file badge shelf");
        }
        await Task.Delay(650);
        await Capture("ci-file-badge-shelf.png");
        island.ClearSmokeDrop();
        if (!island.SmokeDropEmpty || !File.Exists(badgeFixture)) throw new InvalidOperationException("Clearing shelf removed a file");
        File.WriteAllText(Path.Combine(output, "file-badges.txt"), "PDF, archive, and image rows staged; real shell CF_HDROP returned all three absolute paths; clear kept files.");
        island.CollapseForCapture();
        using (var process = System.Diagnostics.Process.GetCurrentProcess())
        {
            string fixture = Path.Combine(output, "stress-fixture.txt");
            File.WriteAllText(fixture, "Local stress fixture only. Never transmitted.");
            var samples = new List<object>();
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            void Sample(int cycle, string phase = "active")
            {
                process.Refresh();
                samples.Add(new { Cycle = cycle, Phase = phase, WorkingSetMiB = process.WorkingSet64 / 1048576.0,
                    PrivateMiB = process.PrivateMemorySize64 / 1048576.0,
                    ManagedMiB = GC.GetTotalMemory(false) / 1048576.0, Handles = process.HandleCount,
                    GdiObjects = GetGuiResources(process.Handle, 0), UserObjects = GetGuiResources(process.Handle, 1),
                    Gen0 = GC.CollectionCount(0), Gen1 = GC.CollectionCount(1), Gen2 = GC.CollectionCount(2) });
            }
            Sample(0);
            var searchHwnd = WinRT.Interop.WindowNative.GetWindowHandle(search);
            var ringHwnd = WinRT.Interop.WindowNative.GetWindowHandle(ring);
            int cycles = 50;
            bool extended = Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted"
                && Environment.GetEnvironmentVariable("NECTAR_ACTIVE_SOAK") == "1";
            if (extended) cycles = 600;
            try
            {
                for (int i = 0; i < cycles; i++)
                {
                    // Four actual surface interactions per cycle, with a local staged-file check.
                    island.StageDropFileAndOpen(fixture);
                    await WaitFor(() => island.SmokeDropContains(fixture), "staging on cycle " + i);
                    island.StageDropFileAndOpen(fixture); // retry should not duplicate
                    await Task.Delay(50);
                    if (!island.SmokeDropContains(fixture)) throw new InvalidOperationException("Duplicate staged file");
                    island.ClearSmokeDrop();
                    if (!island.SmokeDropEmpty) throw new InvalidOperationException("File shelf did not clear");
                    island.CollapseForCapture();

                    search.ShowPalette("notification center");
                    await WaitFor(() => search.SmokeQueryVisible("notification center", "tab:6"), "search cycle " + i);
                    search.HidePalette();
                    await WaitFor(() => search.SmokeResultsReleased && !W.IsWindowVisible(searchHwnd), "search close cycle " + i);

                    ring.ShowAtCursor(fixture, openedForDrag: false);
                    await WaitFor(() => W.IsWindowVisible(ringHwnd), "file ring cycle " + i);
                    ring.HideRing();
                    await WaitFor(() => !W.IsWindowVisible(ringHwnd), "ring close cycle " + i);

                    AltTabHook.OpenForSmoke();
                    await WaitFor(() => W.IsWindowVisible(switcherHwnd), "switcher cycle " + i);
                    switcher.CycleSelection(1);
                    switcher.CancelAndHide();
                    await WaitFor(() => !W.IsWindowVisible(switcherHwnd), "switcher close cycle " + i);
                    if ((i + 1) % (extended ? 10 : 5) == 0) Sample(i + 1);
                    if (extended) await Task.Delay(500);

                }
                await Task.Delay(1000);
                Sample(cycles, "after-active");
                if (extended)
                {
                    // Let natural GC and native animation/dispatcher cleanup settle first.
                    for (int second = 15; second <= 90; second += 15)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(15));
                        Sample(cycles, $"cooldown-{second}s");
                    }
                    // Diagnostic only: separate retained objects from pending collection.
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    await Task.Delay(1000);
                    Sample(cycles, "diagnostic-gc");
                }
                File.WriteAllText(Path.Combine(output, "repeat-scenes.txt"),
                    $"{cycles} cycles, {cycles * 4} surface interactions passed. Local file staging and duplicate checks only; no files sent.");
            }
            finally
            {
                File.WriteAllText(Path.Combine(output, "active-stress.json"), System.Text.Json.JsonSerializer.Serialize(new
                {
                    ElapsedSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds,
                    Samples = samples
                }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                File.Delete(fixture);
            }
        }
        await Task.Delay(240);

        if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted") return;
        // Only the disposable hosted desktop may exercise taskbar ownership and recovery.
        int display = 0, wake = 0;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(island);
        using var probe = new W.DisplayChangeWatcher(hwnd, 909, () => { },
            onSystemResume: () => wake++, onTopologyChanged: () => display++);
        W.PostMessageW(hwnd, W.WM_DISPLAYCHANGE, 32, (height << 16) | width);
        W.PostMessageW(hwnd, 0x0218, 0x0012, 0); // WM_POWERBROADCAST / PBT_APMRESUMEAUTOMATIC
        await WaitFor(() => display > 0 && wake > 0, "display change and resume messages");

        const int conflict = 0x4E51;
        if (!W.RegisterHotKey(0, conflict, W.MOD_ALT | W.MOD_SHIFT, 0x4E))
            throw new InvalidOperationException("Could not set up a shortcut conflict");
        try
        {
            if (!DesktopTools.CheckWindowsShortcuts().Contains("Alt+Shift+N"))
                throw new InvalidOperationException("Missed a Windows shortcut conflict");
        }
        finally { W.UnregisterHotKey(0, conflict); }

        var tray = W.FindWindowW("Shell_TrayWnd", null);
        if (tray == 0 || !Taskbar.RecoveryAvailable || !AltTabHook.HookInstalled)
            throw new InvalidOperationException("Taskbar or recovery shortcut unavailable");
        try
        {
            Taskbar.HideTaskbar = true;
            await WaitFor(() => Taskbar.HideTaskbar && !W.IsWindowVisible(tray), "taskbar takeover");
            int generation = Taskbar.GuardGeneration;
            W.PostMessageW(hwnd, W.DisplayChangeWatcher.TaskbarCreated, 0, 0);
            await WaitFor(() => Taskbar.GuardGeneration > generation, "Explorer taskbar reattachment");
            if (!Taskbar.SendEmergencyTestMessage()) throw new InvalidOperationException("Emergency hotkey listener unavailable");
            await WaitFor(() => !Taskbar.HideTaskbar && W.IsWindowVisible(tray) && !AltTabHook.HookInstalled &&
                !AltTabHook.IsEnabled && !AltTabHook.ReplaceWinKeyWithSpotlight, "Windows keyboard and taskbar recovery");
            File.WriteAllText(Path.Combine(output, "recovery.txt"),
                "Display, resume and TaskbarCreated messages simulated. Windows shortcut conflict, taskbar takeover, emergency listener and hook release passed.");
        }
        finally { Taskbar.HideTaskbar = false; }
    }
}
#endif
