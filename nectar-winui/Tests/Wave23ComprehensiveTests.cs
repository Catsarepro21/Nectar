using System.Diagnostics;
using System.Text.Json;
using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave23ComprehensiveTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "nectar-winui", "Nectar.WinUI.csproj")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Nectar repository root from " + AppContext.BaseDirectory);
    }

    private static (int ExitCode, string StdOut, string StdErr) RunPowerShell(
        string arguments,
        IDictionary<string, string?>? envOverrides = null)
    {
        string shell = OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh";
        var psi = new ProcessStartInfo
        {
            FileName = shell,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (envOverrides is not null)
        {
            foreach (var kv in envOverrides)
            {
                if (kv.Value is null) psi.Environment.Remove(kv.Key);
                else psi.Environment[kv.Key] = kv.Value;
            }
        }
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch {shell}");
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(30_000))
        {
            proc.Kill(entireProcessTree: true);
            throw new TimeoutException("PowerShell contract test timed out");
        }
        return (proc.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    // 1. End-to-End Release Pipeline Producer -> Consumer Contract Test
    [Fact]
    public void ReleasePipeline_GeneratedManifest_ValidatesWithProductionUpdater()
    {
        if (!OperatingSystem.IsWindows()) return;

        string repoRoot = FindRepoRoot();
        string scriptPath = Path.Combine(repoRoot, "nectar-winui", "release-pipeline", "build-winui-release.ps1");
        Assert.True(File.Exists(scriptPath), $"Missing script: {scriptPath}");

        string tempRoot = Path.Combine(Path.GetTempPath(), "nectar-w23-contract-" + Guid.NewGuid().ToString("N"));
        string buildDir = Path.Combine(tempRoot, "build");
        string outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(buildDir);
        File.WriteAllText(Path.Combine(buildDir, "Nectar.exe"), "synthetic-winui-binary-placeholder");
        File.WriteAllText(Path.Combine(buildDir, "Nectar.deps.json"), "{}");
        Directory.CreateDirectory(Path.Combine(buildDir, "scripts"));
        File.WriteAllText(Path.Combine(buildDir, "scripts", "measure-nectar-perf.ps1"), "# test");
        Directory.CreateDirectory(Path.Combine(buildDir, "Assets", "Map"));
        File.WriteAllText(Path.Combine(buildDir, "Assets", "Map", "map.html"), "<html></html>");
        File.WriteAllText(Path.Combine(buildDir, "Assets", "Map", "leaflet.js"), "//");
        File.WriteAllText(Path.Combine(buildDir, "Assets", "Map", "leaflet.css"), "/* test */");
        foreach (var required in new[] { "Nectar.dll", "Nectar.deps.json", "Nectar.runtimeconfig.json",
            "Restore-Taskbar.exe", "hostfxr.dll", "coreclr.dll", "Microsoft.ui.xaml.dll", "WebView2Loader.dll" })
            File.WriteAllText(Path.Combine(buildDir, required), "synthetic");

        try
        {
            const string version = "2.0.0-winui.23";
            var (exit, stdout, stderr) = RunPowerShell(
                $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -Version \"{version}\" -Channel dev-unsigned -AllowUnsignedDev -BuildDir \"{buildDir}\" -OutDir \"{outDir}\" -CommitSha \"826893c\"",
                new Dictionary<string, string?>
                {
                    ["WINUI_SIGN_CERT_BASE64"] = null,
                    ["WINUI_SIGN_CERT_PASSWORD"] = null
                });

            Assert.True(exit == 0, $"Packaging script failed (exit={exit}):\nSTDOUT: {stdout}\nSTDERR: {stderr}");

            string manifestPath = Path.Combine(outDir, "nectar-winui-manifest.json");
            string sumsPath = Path.Combine(outDir, "SHA256SUMS.txt");
            Assert.True(File.Exists(manifestPath));
            Assert.True(File.Exists(sumsPath));

            Assert.Equal((byte)'{', File.ReadAllBytes(manifestPath)[0]);
            var (denied, _, detail) = RunPowerShell(
                $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -Version \"{version}\" -Channel dev-unsigned -BuildDir \"{buildDir}\" -OutDir \"{outDir}\"");
            Assert.NotEqual(0, denied);
            Assert.Contains("AllowUnsignedDev", detail);
            File.Delete(Path.Combine(buildDir, "coreclr.dll"));
            var (missingExit, _, missingError) = RunPowerShell(
                $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -Version \"{version}\" -Channel dev-unsigned -AllowUnsignedDev -BuildDir \"{buildDir}\" -OutDir \"{outDir}\"");
            Assert.NotEqual(0, missingExit);
            Assert.Contains("coreclr.dll", missingError);
            string manifestJson = File.ReadAllText(manifestPath);
            string expectedZipName = $"Nectar-{version}-winui3-x64-portable-unsigned-dev.zip";
            Assert.True(File.Exists(Path.Combine(outDir, expectedZipName)));

            // Pass REAL generated manifest directly into production C# updater validator!
            bool valid = ReliabilityHelpers.TryValidateWinUiManifest(
                manifestJson,
                expectedZipName,
                version,
                out var manifest,
                out string err);

            Assert.True(valid, $"Production updater rejected generated manifest: {err}\nJSON:\n{manifestJson}");
            Assert.NotNull(manifest);
            Assert.Equal("winui3", manifest!.Shell);
            Assert.Equal("x64", manifest.Arch);
            Assert.Equal(version, manifest.Version);
            Assert.Equal(expectedZipName, manifest.AssetName);
            Assert.Equal(64, manifest.Sha256!.Length);

            // Verify SHA256SUMS.txt matches manifest hash
            string sumsContent = File.ReadAllText(sumsPath);
            Assert.Contains(manifest.Sha256, sumsContent, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(expectedZipName, sumsContent, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ReleasePipeline_StableChannelWithoutSigningCert_FailsHard()
    {
        if (!OperatingSystem.IsWindows()) return;

        string repoRoot = FindRepoRoot();
        string scriptPath = Path.Combine(repoRoot, "nectar-winui", "release-pipeline", "build-winui-release.ps1");
        string tempRoot = Path.Combine(Path.GetTempPath(), "nectar-w23-nosign-" + Guid.NewGuid().ToString("N"));
        string buildDir = Path.Combine(tempRoot, "build");
        string outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(buildDir);
        File.WriteAllText(Path.Combine(buildDir, "Nectar.exe"), "synthetic");
        Directory.CreateDirectory(Path.Combine(buildDir, "scripts"));
        File.WriteAllText(Path.Combine(buildDir, "scripts", "measure-nectar-perf.ps1"), "# test");
        Directory.CreateDirectory(Path.Combine(buildDir, "Assets", "Map"));
        File.WriteAllText(Path.Combine(buildDir, "Assets", "Map", "map.html"), "<html></html>");
        File.WriteAllText(Path.Combine(buildDir, "Assets", "Map", "leaflet.js"), "//");
        File.WriteAllText(Path.Combine(buildDir, "Assets", "Map", "leaflet.css"), "/* test */");
        foreach (var required in new[] { "Nectar.dll", "Nectar.deps.json", "Nectar.runtimeconfig.json",
            "Restore-Taskbar.exe", "hostfxr.dll", "coreclr.dll", "Microsoft.ui.xaml.dll", "WebView2Loader.dll" })
            File.WriteAllText(Path.Combine(buildDir, required), "synthetic");

        try
        {
            var (exit, _, stderr) = RunPowerShell(
                $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -Version \"2.0.0\" -Channel stable -BuildDir \"{buildDir}\" -OutDir \"{outDir}\"",
                new Dictionary<string, string?>
                {
                    ["WINUI_SIGN_CERT_BASE64"] = null,
                    ["WINUI_SIGN_CERT_PASSWORD"] = null
                });

            Assert.NotEqual(0, exit);
            Assert.Contains("Authenticode", stderr, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(outDir, "nectar-winui-manifest.json")));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    // 2. BlueBubbles: 100 Unchanged Polls = 0 Disk Writes & 0 UI Refreshes
    [Fact]
    public async Task BlueBubblesSync_100UnchangedPolls_ProduceZeroStateWritesAndZeroUiRefreshes()
    {
        var engine = new BlueBubblesSyncEngine(maxSeenCapacity: 256);
        var serverMessages = new List<BlueBubblesSyncMessage>
        {
            new("m-3", "c1", "Alex", "Third", 300_000, false),
            new("m-2", "c1", "Alex", "Second", 200_000, false),
            new("m-1", "c1", "Alex", "First", 100_000, false)
        };

        Task<BlueBubblesQueryPage> Fetch(BlueBubblesQueryRequest req, CancellationToken _)
        {
            var filtered = serverMessages.AsEnumerable();
            if (req.AfterMs.HasValue) filtered = filtered.Where(m => m.DateCreatedMs >= req.AfterMs.Value);
            if (req.BeforeMs.HasValue) filtered = filtered.Where(m => m.DateCreatedMs <= req.BeforeMs.Value);
            var ordered = filtered.OrderByDescending(m => m.DateCreatedMs).ToList();
            var page = ordered.Skip(req.Offset).Take(req.Limit).ToList();
            return Task.FromResult(new BlueBubblesQueryPage(true, 200, page, ordered.Count));
        }

        // Initial cold start populates state
        var cold = await engine.RunSyncCycleAsync(Fetch, () => 1, 1, 350_000, raiseBannerForNew: false);
        Assert.True(cold.Ok);
        Assert.True(cold.StateChanged);

        // 100 consecutive unchanged polls MUST report StateChanged=false and RecentWindowChanged=false
        int stateWrites = 0;
        int uiRefreshes = 0;
        for (int i = 0; i < 100; i++)
        {
            var poll = await engine.RunSyncCycleAsync(Fetch, () => 1, 1, 400_000 + (i * 15_000L), raiseBannerForNew: true);
            Assert.True(poll.Ok);
            Assert.Empty(poll.NewlyArrivedIncoming);
            if (poll.StateChanged) stateWrites++;
            if (poll.RecentWindowChanged) uiRefreshes++;
        }

        Assert.Equal(0, stateWrites);
        Assert.Equal(0, uiRefreshes);
    }

    [Fact]
    public async Task BlueBubblesSync_MalformedDataNullPage_FailsWithoutAdvancingCursor()
    {
        var engine = new BlueBubblesSyncEngine(maxSeenCapacity: 512);
        engine.RestoreState(["m-0"], new BlueBubblesSyncCheckpoint(LastCompletedSyncMs: 100_000));

        int callCount = 0;
        Task<BlueBubblesQueryPage> FetchWithMalformedSecondPage(BlueBubblesQueryRequest req, CancellationToken _)
        {
            callCount++;
            if (callCount == 1)
            {
                var page1 = Enumerable.Range(0, 25)
                    .Select(i => new BlueBubblesSyncMessage($"m-{200 - i}", "c1", "Sam", $"Msg {i}", 200_000 - i * 100, false))
                    .ToList();
                return Task.FromResult(new BlueBubblesQueryPage(true, 200, page1, 50));
            }
            // Simulate data: null malformed response -> Ok = false
            return Task.FromResult(new BlueBubblesQueryPage(false, 200, [], null, "BlueBubbles response malformed (data array missing or null)"));
        }

        var outcome = await engine.RunSyncCycleAsync(FetchWithMalformedSecondPage, () => 1, 1, 250_000, raiseBannerForNew: true);
        Assert.True(outcome.Ok);
        Assert.False(outcome.PaginationComplete);
        Assert.True(outcome.BacklogRemaining);
        Assert.Equal(100_000, outcome.Checkpoint.LastCompletedSyncMs);
        Assert.Equal(25, outcome.Checkpoint.NextOffset);
    }

    // 3. SignalRGB Full Coordinator Priority Matrix (Adaptive + Manual + Gaming + Streaming)
    [Fact]
    public void SignalRgbCoordinator_ManualAndStreamingAndGaming_PreemptAdaptivePreset_AndRestoreCleanly()
    {
        using var svc = new SignalRgbService();
        var adaptivePreset = new SignalRgbPreset("Focus Blue", "signalrgb://effect/apply/FocusBlue");
        var manualPreset = new SignalRgbPreset("Custom Warm", "signalrgb://effect/apply/CustomWarm");

        // 1. Adaptive Engine sets a preset while idle -> applies Custom
        var (ok1, _) = svc.SetAdaptivePreset(adaptivePreset, allowUriLaunch: false);
        Assert.True(ok1);
        Assert.Equal(SignalRgbMode.Custom, svc.CurrentMode);
        Assert.Equal(adaptivePreset.Url, svc.ResolveCoordinatedTarget().CustomPresetUrl);

        // 2. Gaming Mode enters -> preempts Adaptive
        svc.SetGamingActive(true, allowUriLaunch: false);
        Assert.Equal(SignalRgbMode.Gaming, svc.CurrentMode);

        // 3. Adaptive tries to fire while Gaming is active -> deferred, does NOT overwrite Gaming!
        var otherAdaptive = new SignalRgbPreset("Study", "signalrgb://effect/apply/Study");
        var (ok2, msg2) = svc.SetAdaptivePreset(otherAdaptive, allowUriLaunch: false);
        Assert.True(ok2);
        Assert.Contains("Deferred", msg2, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SignalRgbMode.Gaming, svc.CurrentMode);

        // 4. Streaming starts while Gaming -> Streaming preempts Gaming
        svc.SetStreamingActive(true, allowUriLaunch: false);
        Assert.Equal(SignalRgbMode.Streaming, svc.CurrentMode);

        // 5. Manual preset selected -> preempts Streaming!
        var (ok3, _) = svc.SelectManualPreset(manualPreset, allowUriLaunch: false);
        Assert.True(ok3);
        Assert.True(svc.HasManualOverride);
        Assert.Equal(SignalRgbMode.Custom, svc.CurrentMode);
        Assert.Equal(manualPreset.Url, svc.ResolveCoordinatedTarget().CustomPresetUrl);

        // 6. Clear manual override -> returns to Streaming (still active)
        svc.ClearManualOverride(allowUriLaunch: false);
        Assert.False(svc.HasManualOverride);
        Assert.Equal(SignalRgbMode.Streaming, svc.CurrentMode);

        // 7. Streaming ends while Gaming still active -> returns to Gaming
        svc.SetStreamingActive(false, allowUriLaunch: false);
        Assert.Equal(SignalRgbMode.Gaming, svc.CurrentMode);

        // 8. Gaming ends -> returns to latest deferred Adaptive preset
        svc.SetGamingActive(false, allowUriLaunch: false);
        Assert.Equal(SignalRgbMode.Custom, svc.CurrentMode);
        Assert.Equal(otherAdaptive.Url, svc.ResolveCoordinatedTarget().CustomPresetUrl);

        // 9. Adaptive clears -> returns to baseline custom preset saved by SelectManualPreset
        svc.SetAdaptivePreset(null, allowUriLaunch: false);
        Assert.Equal(SignalRgbMode.Custom, svc.CurrentMode);
        Assert.Equal(manualPreset.Url, svc.ResolveCoordinatedTarget().CustomPresetUrl);
    }

    // 4. Sunshine Generated Prep-Cmd Snippet Actually Expands $env:LOCALAPPDATA and Creates/Removes Flag
    [Fact]
    public void SunshinePrepCommandSnippet_ExecutesDoAndUndo_WithExpandedLocalAppData()
    {
        string snippet = StreamingModeEvaluator.GetOptionalPrepCommandSnippet();
        using var doc = JsonDocument.Parse(snippet);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        var entry = doc.RootElement[0];
        string doCmd = entry.GetProperty("do").GetString()!;
        string undoCmd = entry.GetProperty("undo").GetString()!;

        Assert.DoesNotContain("'$env:LOCALAPPDATA", doCmd, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("'$env:LOCALAPPDATA", undoCmd, StringComparison.OrdinalIgnoreCase);

        if (!OperatingSystem.IsWindows()) return;

        string fakeLocalAppData = Path.Combine(Path.GetTempPath(), "nectar-w23-sunshine-" + Guid.NewGuid().ToString("N"));
        string expectedFlag = Path.Combine(fakeLocalAppData, "Nectar", "sunshine-session.flag");
        Directory.CreateDirectory(fakeLocalAppData);

        try
        {
            // Strip leading "powershell " prefix so we pass exact args to powershell.exe
            string doArgs = doCmd.StartsWith("powershell ", StringComparison.OrdinalIgnoreCase)
                ? doCmd["powershell ".Length..]
                : doCmd;
            string undoArgs = undoCmd.StartsWith("powershell ", StringComparison.OrdinalIgnoreCase)
                ? undoCmd["powershell ".Length..]
                : undoCmd;

            var env = new Dictionary<string, string?> { ["LOCALAPPDATA"] = fakeLocalAppData };

            var (doExit, _, doErr) = RunPowerShell(doArgs, env);
            Assert.True(doExit == 0, $"do command failed: {doErr}");
            Assert.True(File.Exists(expectedFlag), $"Expected flag file was not created at {expectedFlag}");
            Assert.Equal("active", File.ReadAllText(expectedFlag).Trim());

            var (undoExit, _, undoErr) = RunPowerShell(undoArgs, env);
            Assert.True(undoExit == 0, $"undo command failed: {undoErr}");
            Assert.False(File.Exists(expectedFlag), $"Expected flag file to be removed at {expectedFlag}");
        }
        finally
        {
            try { Directory.Delete(fakeLocalAppData, recursive: true); } catch { }
        }
    }

    // 5. Self-Test Builder Honest Status Accounting & Clipboard Summary Redaction
    [Fact]
    public void SelfTestReportBuilder_TracksAllSevenHonestStatuses_AndRedactsSummary()
    {
        var checks = new[]
        {
            new SelfTestCheckResult("c1", "Env", "OS", SelfTestStatus.Pass, "Windows 11 x64"),
            new SelfTestCheckResult("c2", "Shell", "Notifs", SelfTestStatus.Unavailable, "Access denied", Remediation: "Enable in Windows Settings"),
            new SelfTestCheckResult("c3", "Apple", "BB", SelfTestStatus.Disabled, "Not configured"),
            new SelfTestCheckResult("c4", "HW", "SignalRGB", SelfTestStatus.RequiresHardware, "UDP fire-and-forget password=my-secret-pw"),
            new SelfTestCheckResult("c5", "Perf", "CPU", SelfTestStatus.NotTested, "Sample unavailable"),
            new SelfTestCheckResult("c6", "Map", "Tiles", SelfTestStatus.Warning, "Slow response"),
            new SelfTestCheckResult("c7", "Map", "Bundle", SelfTestStatus.Fail, "Missing file")
        };

        var report = SelfTestReportBuilder.Build(
            "Quick", "Windows 11", "X64", 180.0, 5.56, false, 112.4, 95.2, 18.1, 14, 420, checks, appVersion: "2.0.0-winui.1");

        Assert.Equal(1, report.PassCount);
        Assert.Equal(1, report.WarningCount);
        Assert.Equal(1, report.FailCount);
        Assert.Equal(1, report.UnavailableCount);
        Assert.Equal(1, report.DisabledCount);
        Assert.Equal(1, report.RequiresHardwareCount);
        Assert.Equal(1, report.NotTestedCount);

        string summary = SelfTestReportBuilder.FormatClipboardSummary(report);
        Assert.Contains("REQUIRESHARDWARE", summary);
        Assert.Contains("NOTTESTED", summary);
        Assert.DoesNotContain("my-secret-pw", summary);
    }
}
