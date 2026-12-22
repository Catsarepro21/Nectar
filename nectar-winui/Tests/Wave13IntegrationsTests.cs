using System.Text.Json;
using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave13IntegrationsTests
{
    [Fact]
    public void ObsidianService_ParsesVaultConfigAndPrioritizesOpenVault()
    {
        const string json = """
        {
          "vaults": {
            "a1": { "path": "C:\\Users\\Rehan\\Notes\\Archive", "ts": 1700000000000 },
            "b2": { "path": "C:\\Users\\Rehan\\Notes\\SecondBrain", "ts": 1710000000000, "open": true }
          }
        }
        """;

        var vaults = ObsidianService.ParseObsidianConfigJson(json);
        Assert.Equal(2, vaults.Count);
        Assert.Equal("SecondBrain", vaults[0].Name);
        Assert.True(vaults[0].IsOpen);
        Assert.Equal("Archive", vaults[1].Name);
    }

    [Fact]
    public void ObsidianService_SearchesTempVaultAndSkipsDotFolders()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nectar_obs_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, ".obsidian"));
            Directory.CreateDirectory(Path.Combine(tempDir, "Rocketry"));
            File.WriteAllText(Path.Combine(tempDir, ".obsidian", "hidden.md"), "ignore");
            File.WriteAllText(Path.Combine(tempDir, "Rocketry", "ARC 2027 Fin Sizing.md"), "# ARC");
            File.WriteAllText(Path.Combine(tempDir, "Daily Note.md"), "# Daily");

            var results = ObsidianService.SearchNotes(tempDir, "ARC");
            Assert.Single(results);
            Assert.Equal("ARC 2027 Fin Sizing", results[0].Title);
            Assert.StartsWith("obsidian://open?path=", results[0].OpenUri);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ObsidianService_BuildsEncodedNewNoteUri()
    {
        string uri = ObsidianService.BuildNewNoteUri("My Vault", "Wave 13 Plan");
        Assert.Equal("obsidian://new?vault=My%20Vault&name=Wave%2013%20Plan", uri);
    }

    [Fact]
    public void AppIntegrationService_BuildsSpotifyAndDiscordUris()
    {
        Assert.Equal("spotify:", AppIntegrationService.BuildSpotifySearchUri(""));
        Assert.Equal("spotify:search:Daft%20Punk", AppIntegrationService.BuildSpotifySearchUri("Daft Punk"));

        var dcLinks = AppIntegrationService.ParseDiscordQuickLinks(
        [
            "ARC Team | https://discord.com/channels/12345/67890",
            "Dev Server | discord://-/channels/999/888",
            "Invalid Line Without Pipe"
        ]);
        Assert.Equal(2, dcLinks.Count);
        Assert.Equal("discord://-/channels/12345/67890", dcLinks[0].Uri);
        Assert.Equal("discord://-/channels/999/888", dcLinks[1].Uri);
    }

    [Fact]
    public void AppIntegrationService_ClaudeHookSnippetIsValidJson()
    {
        string snippet = AppIntegrationService.BuildClaudeCodeHookSnippet();
        using var doc = JsonDocument.Parse(snippet);
        Assert.True(doc.RootElement.TryGetProperty("hooks", out var hooks));
        Assert.True(hooks.TryGetProperty("Stop", out _));
    }
}
