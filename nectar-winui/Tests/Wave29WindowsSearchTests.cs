using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave29WindowsSearchTests
{
    [Fact]
    public void WindowsSettingsCatalog_CoversCoreSettingsAdminToolsAndPower()
    {
        var catalog = WindowsSearchEngine.BuildWindowsSettingsCatalog();

        Assert.True(catalog.Count >= 45);
        Assert.Contains(catalog, i => i.Payload == "uri:ms-settings:bluetooth");
        Assert.Contains(catalog, i => i.Payload == "uri:ms-settings:network-wifi");
        Assert.Contains(catalog, i => i.Payload == "uri:ms-settings:display");
        Assert.Contains(catalog, i => i.Payload == "launch:devmgmt.msc");
        Assert.Contains(catalog, i => i.Payload == "launch:rundll32.exe|sysdm.cpl,EditEnvironmentVariables");
        Assert.Contains(catalog, i => i.Payload == "power_action:sleep");
        Assert.Contains(catalog, i => i.Payload == "power_action:startmenu");
    }

    [Theory]
    [InlineData(@"C:\Users\Rehan\Documents", "openpath:C:\\Users\\Rehan\\Documents", "Path")]
    [InlineData(@"\\nas\media\photos", @"openpath:\\nas\media\photos", "Path")]
    [InlineData("ms-settings:display", "uri:ms-settings:display", "Run")]
    [InlineData("github.com/Catsarepro21/Nectar", "web:https://github.com/Catsarepro21/Nectar", "Web")]
    [InlineData("https://lens.google.com", "web:https://lens.google.com", "Web")]
    public void TryResolveDirectTarget_DetectsPathsUrisAndUrls(string query, string expectedPayload, string expectedBadge)
    {
        var item = WindowsSearchEngine.TryResolveDirectTarget(query);

        Assert.NotNull(item);
        Assert.Equal(expectedPayload, item!.Payload);
        Assert.Equal(expectedBadge, item.Badge);
    }

    [Fact]
    public void IndexLocalFiles_SkipsIgnoredDirsAndTempFiles_AndMatchesWithoutPrefix()
    {
        string root = Path.Combine(Path.GetTempPath(), $"nectar_w29_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "Projects"));
        Directory.CreateDirectory(Path.Combine(root, "node_modules"));
        Directory.CreateDirectory(Path.Combine(root, ".git"));

        try
        {
            string targetPdf = Path.Combine(root, "Projects", "BedsideHub_Rev3Q_Schematic.pdf");
            string ignoredTemp = Path.Combine(root, "scratch.tmp");
            string ignoredNode = Path.Combine(root, "node_modules", "BedsideHub_Fake.js");
            string ignoredGit = Path.Combine(root, ".git", "HEAD");

            File.WriteAllText(targetPdf, "pdf");
            File.WriteAllText(ignoredTemp, "tmp");
            File.WriteAllText(ignoredNode, "js");
            File.WriteAllText(ignoredGit, "ref");

            var indexed = WindowsSearchEngine.IndexLocalFiles([root], maxDepth: 2, maxFiles: 100);
            Assert.Single(indexed);
            Assert.Equal("BedsideHub_Rev3Q_Schematic.pdf", indexed[0].FileName);

            var matches = WindowsSearchEngine.SearchLocalFiles("BedsideHub", indexed, maxResults: 3);
            Assert.Single(matches);
            Assert.Equal($"openpath:{targetPdf}", matches[0].Payload);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Frecency_BoostsFrequentAppToTop_AndRoundTripsJson()
    {
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var frecency = new WindowsSearchFrecency();

        for (int i = 0; i < 6; i++)
        {
            frecency.RecordLaunch("app:Chrome", now.AddMinutes(-i * 10));
        }
        frecency.RecordLaunch("app:Chromium Canary", now.AddDays(-20));

        string json = frecency.SerializeJson();
        var reloaded = new WindowsSearchFrecency();
        reloaded.LoadFromJson(json);

        Assert.True(reloaded.GetBoost("app:Chrome", now) > reloaded.GetBoost("app:Chromium Canary", now));

        var catalog = new List<PaletteItem>
        {
            new("app:Chromium Canary", "Chromium Canary", "Application", "\uE71D", PaletteItemKind.App, "App", @"C:\canary.lnk"),
            new("app:Chrome", "Chrome", "Application", "\uE71D", PaletteItemKind.App, "App", @"C:\chrome.lnk"),
            new("winset:bluetooth", "Bluetooth & Devices", "Settings", "\uE702", PaletteItemKind.Action, "Settings", "uri:ms-settings:bluetooth")
        };

        var emptyView = WindowsSearchEngine.SearchUnified(string.Empty, catalog, [], reloaded, now, maxResults: 5);
        Assert.Equal("app:Chrome", emptyView[0].Id);
        Assert.Equal("Recent", emptyView[0].Badge);

        var typedView = WindowsSearchEngine.SearchUnified("chr", catalog, [], reloaded, now, maxResults: 5);
        Assert.Equal("app:Chrome", typedView[0].Id);
    }

    [Fact]
    public void SearchUnified_BlendsCalculatorDirectTargetAndLocalFiles()
    {
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var catalog = WindowsSearchEngine.BuildWindowsSettingsCatalog();
        var files = new List<LocalFileEntry>
        {
            new(@"C:\Users\Rehan\Documents\PhysicsNotes.pdf", "PhysicsNotes.pdf", "Documents", now.UtcDateTime)
        };
        var frecency = new WindowsSearchFrecency();

        var mathRes = WindowsSearchEngine.SearchUnified("25 * 4", catalog, files, frecency, now, maxResults: 6);
        Assert.Equal(PaletteItemKind.Calculator, mathRes[0].Kind);
        Assert.Equal("100", mathRes[0].Payload);

        var fileRes = WindowsSearchEngine.SearchUnified("PhysicsNotes", catalog, files, frecency, now, maxResults: 6);
        Assert.Contains(fileRes, i => i.Title == "PhysicsNotes.pdf" && i.Badge == "File");

        var settingRes = WindowsSearchEngine.SearchUnified("bluetooth", catalog, files, frecency, now, maxResults: 6);
        Assert.Equal("winset:bluetooth", settingRes[0].Id);
    }
}
