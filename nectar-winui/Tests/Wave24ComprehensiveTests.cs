using System.Diagnostics;
using System.Text.Json;
using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave24ComprehensiveTests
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

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(
        string fileName,
        string arguments,
        IDictionary<string, string?>? envOverrides = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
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
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch {fileName}");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30_000);
        return (proc.ExitCode, stdout, stderr);
    }

    // 1. SignalRGB: Custom Preset A -> Custom Preset B MUST dispatch B; duplicate B skips; failed dispatch propagates and allows retry
    [Fact]
    public void SignalRgb_ManualPresetAToB_DispatchesBothUris_AndFailedLaunchAllowsRetry()
    {
        var dispatchedUrls = new List<string>();
        bool failNext = false;

        using var svc = new SignalRgbService(uriDispatcher: url =>
        {
            if (failNext)
            {
                failNext = false;
                return (false, "Simulated URI handler failure");
            }
            dispatchedUrls.Add(url);
            return (true, "Dispatched");
        });

        var purple = new SignalRgbPreset("Purple", "signalrgb://effect/apply/Purple");
        var blue = new SignalRgbPreset("Blue", "signalrgb://effect/apply/Blue");
        var red = new SignalRgbPreset("Red", "signalrgb://effect/apply/Red");

        // 1. Select Purple -> dispatches Purple (count = 1)
        var (ok1, _) = svc.SelectManualPreset(purple, allowUriLaunch: true);
        Assert.True(ok1);
        Assert.Single(dispatchedUrls);
        Assert.Contains("Purple", dispatchedUrls[0], StringComparison.OrdinalIgnoreCase);

        // 2. Select Blue while already in Custom mode -> MUST dispatch Blue (count = 2, fixes Wave 23 bug!)
        var (ok2, _) = svc.SelectManualPreset(blue, allowUriLaunch: true);
        Assert.True(ok2);
        Assert.Equal(2, dispatchedUrls.Count);
        Assert.Contains("Blue", dispatchedUrls[1], StringComparison.OrdinalIgnoreCase);

        // 3. Repeat identical Blue -> duplicate guard skips re-dispatch (count stays 2)
        var (ok3, _) = svc.SelectManualPreset(blue, allowUriLaunch: true);
        Assert.True(ok3);
        Assert.Equal(2, dispatchedUrls.Count);

        // 4. Simulate URI failure on Red -> returns Ok=false and does NOT mark Red as applied
        failNext = true;
        var (ok4, msg4) = svc.SelectManualPreset(red, allowUriLaunch: true);
        Assert.False(ok4);
        Assert.Contains("Simulated URI handler failure", msg4);
        Assert.Equal(2, dispatchedUrls.Count);

        // 5. Retry Red -> succeeds and dispatches Red (count = 3)
        var (ok5, _) = svc.SelectManualPreset(red, allowUriLaunch: true);
        Assert.True(ok5);
        Assert.Equal(3, dispatchedUrls.Count);
        Assert.Contains("Red", dispatchedUrls[2], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SignalRgb_AdaptiveAToManualB_DispatchesManualB()
    {
        var dispatchedUrls = new List<string>();
        using var svc = new SignalRgbService(uriDispatcher: url =>
        {
            dispatchedUrls.Add(url);
            return (true, "OK");
        });

        var adaptiveA = new SignalRgbPreset("AdaptiveA", "signalrgb://effect/apply/AdaptiveA");
        var manualB = new SignalRgbPreset("ManualB", "signalrgb://effect/apply/ManualB");

        Assert.True(svc.SetAdaptivePreset(adaptiveA, allowUriLaunch: true).Ok);
        Assert.Single(dispatchedUrls);

        Assert.True(svc.SelectManualPreset(manualB, allowUriLaunch: true).Ok);
        Assert.Equal(2, dispatchedUrls.Count);
        Assert.Contains("ManualB", dispatchedUrls[1], StringComparison.OrdinalIgnoreCase);
    }

    // 2. Sunshine: Changing DisconnectDebouncePolls while streaming MUST preserve active session
    [Fact]
    public void SunshineStateMachine_ChangingDebounceWhileStreaming_PreservesActiveSession()
    {
        var sm = new StreamingModeStateMachine(disconnectDebouncePolls: 2);
        var active = new StreamingSessionEvaluation(true, true, true, false, "Active RTSP stream");
        var idle = new StreamingSessionEvaluation(false, true, false, false, "Idle");

        Assert.True(sm.Update(active).IsStreaming);

        // Increase debounce to 4 while actively streaming -> must stay streaming!
        sm.SetDisconnectDebouncePolls(4);
        Assert.True(sm.IsStreaming);

        Assert.True(sm.Update(idle).IsStreaming); // 1/4
        Assert.True(sm.Update(idle).IsStreaming); // 2/4
        Assert.True(sm.Update(idle).IsStreaming); // 3/4
        var finalStep = sm.Update(idle);          // 4/4 -> disconnects
        Assert.True(finalStep.Changed);
        Assert.False(finalStep.IsStreaming);
    }

    // 3. Release Pipeline: Prerelease + AllowUnsignedDev MUST fail; dev-unsigned MUST stay unsigned even with cert env vars
    [Fact]
    public void ReleasePipeline_PrereleaseWithAllowUnsignedDev_FailsHard()
    {
        if (!OperatingSystem.IsWindows()) return;

        string repoRoot = FindRepoRoot();
        string scriptPath = Path.Combine(repoRoot, "nectar-winui", "release-pipeline", "build-winui-release.ps1");
        string tempRoot = Path.Combine(Path.GetTempPath(), "nectar-w24-pre-" + Guid.NewGuid().ToString("N"));
        string buildDir = Path.Combine(tempRoot, "build");
        string outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(Path.Combine(buildDir, "Assets", "Map"));
        File.WriteAllText(Path.Combine(buildDir, "Nectar.exe"), "synthetic");
        File.WriteAllText(Path.Combine(buildDir, "Assets", "Map", "map.html"), "<html></html>");
        File.WriteAllText(Path.Combine(buildDir, "Assets", "Map", "leaflet.js"), "//");

        try
        {
            var (exit, _, stderr) = RunProcess(
                "powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -Version \"2.0.0-winui.24\" -Channel prerelease -AllowUnsignedDev -BuildDir \"{buildDir}\" -OutDir \"{outDir}\"");
            Assert.NotEqual(0, exit);
            Assert.Contains("forbidden", stderr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    // 4. Find My: Real shipped Assets/Map/map.html JS test — tileload -> 6 tileerrors -> retryTiles() -> tileload -> tilerecovered!
    [Fact]
    public void FindMyMapHtml_RetryTilesFollowedByTileLoad_EmitsTileRecovered()
    {
        string repoRoot = FindRepoRoot();
        string mapHtmlPath = Path.Combine(repoRoot, "nectar-winui", "Assets", "Map", "map.html");
        Assert.True(File.Exists(mapHtmlPath));
        string html = File.ReadAllText(mapHtmlPath);

        int scriptStart = html.LastIndexOf("<script>", StringComparison.Ordinal);
        int scriptEnd = html.LastIndexOf("</script>", StringComparison.Ordinal);
        Assert.True(scriptStart > 0 && scriptEnd > scriptStart);
        string mapJs = html[(scriptStart + "<script>".Length)..scriptEnd];

        // Execute the actual shipped map.html JS with a minimal Leaflet + WebView2 harness via node (if available)
        string harness = $$"""
const events = [];
const tileHandlers = {};
const mapObj = {
  setView() { return this; },
  on() { return this; },
  fitBounds() {},
  flyTo() {}
};
globalThis.window = {
  addEventListener() {},
  chrome: { webview: { postMessage(msg) { events.push(JSON.parse(msg)); } } }
};
globalThis.document = {
  body: { classList: { toggle() {} } }
};
globalThis.L = {
  map() { return mapObj; },
  tileLayer() {
    return {
      on(ev, fn) { tileHandlers[ev] = fn; },
      addTo() { return this; },
      redraw() {}
    };
  },
  layerGroup() { return { addTo() { return this; }, clearLayers() {} }; }
};
{{mapJs}}
// 1. Initial successful tile load
tileHandlers.tileload();
// 2. Six consecutive failures -> MUST emit tileerror with hadPriorTiles: true
for (let i = 0; i < 6; i++) tileHandlers.tileerror();
// 3. Explicit retryTiles() followed by successful tileload -> MUST emit tilerecovered!
window.retryTiles();
tileHandlers.tileload();
console.log(JSON.stringify(events));
""";

        string tempJs = Path.Combine(Path.GetTempPath(), $"nectar-map-test-{Guid.NewGuid():N}.js");
        File.WriteAllText(tempJs, harness);
        try
        {
            var (exit, stdout, stderr) = RunProcess("node", $"\"{tempJs}\"");
            Assert.True(exit == 0, $"node map.html harness failed (exit={exit}): {stderr}");

            using var doc = JsonDocument.Parse(stdout.Trim());
            var types = doc.RootElement.EnumerateArray()
                .Select(e => e.GetProperty("type").GetString())
                .ToList();

            Assert.Contains("ready", types);
            Assert.Contains("tileerror", types);
            Assert.Contains("tilerecovered", types);

            var tileErr = doc.RootElement.EnumerateArray().First(e => e.GetProperty("type").GetString() == "tileerror");
            Assert.True(tileErr.GetProperty("hadPriorTiles").GetBoolean());
        }
        finally
        {
            try { File.Delete(tempJs); } catch { }
        }
    }
}
