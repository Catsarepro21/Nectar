using System.Text.Json;
using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave14PersonalIntegrationsTests
{
    [Fact]
    public void PlayniteService_ParsesGameJsonAndSkipsHidden()
    {
        const string visibleJson = """
        {
          "Id": "a1b2c3d4-0000-1111-2222-333344445555",
          "Name": "Cyberpunk 2077",
          "IsInstalled": true,
          "Hidden": false,
          "Playtime": 14400
        }
        """;
        const string hiddenJson = """
        {
          "Id": "99999999-0000-1111-2222-333344445555",
          "Name": "Hidden Demo",
          "IsInstalled": false,
          "Hidden": true
        }
        """;

        var g = PlayniteService.ParseGameJson(visibleJson);
        Assert.NotNull(g);
        Assert.Equal("Cyberpunk 2077", g!.Name);
        Assert.True(g.IsInstalled);
        Assert.Equal("playnite://playnite/start/a1b2c3d4-0000-1111-2222-333344445555", g.LaunchUri);

        Assert.Null(PlayniteService.ParseGameJson(hiddenJson));
    }

    [Fact]
    public void AdGuardHomeService_NormalizesUrlAndParsesStatusAndPayload()
    {
        Assert.Equal("http://100.80.92.18:8104", AdGuardHomeService.NormalizeBaseUrl("100.80.92.18:8104/"));
        Assert.Equal("https://adguard.local:443", AdGuardHomeService.NormalizeBaseUrl("https://adguard.local:443/control"));

        const string statusJson = """
        {
          "version": "v0.107.52",
          "protection_enabled": true
        }
        """;
        var status = AdGuardHomeService.ParseStatusJson(statusJson);
        Assert.NotNull(status);
        Assert.True(status!.ProtectionEnabled);
        Assert.Contains("v0.107.52", status.Detail);

        string pausePayload = AdGuardHomeService.BuildProtectionPayload(enabled: false, durationMinutes: 5);
        using var doc = JsonDocument.Parse(pausePayload);
        Assert.False(doc.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(300000, doc.RootElement.GetProperty("duration").GetInt64());
    }

    [Fact]
    public void AppIntegrationService_NormalizesSunshineAndDiscordLinksAndHookJson()
    {
        Assert.Equal("https://localhost:47990", AppIntegrationService.NormalizeSunshineUrl(""));
        Assert.Equal("https://100.92.12.70:47990", AppIntegrationService.NormalizeSunshineUrl("100.92.12.70:47990"));

        var dcLinks = AppIntegrationService.ParseDiscordQuickLinks(
        [
            "ARC #general | https://discord.com/channels/12345/67890",
            "Dev Server | discord://-/channels/999/888"
        ]);
        Assert.Equal(2, dcLinks.Count);
        Assert.Equal("discord://-/channels/12345/67890", dcLinks[0].Uri);

        using var hookDoc = JsonDocument.Parse(AppIntegrationService.BuildAgentHookSnippet());
        Assert.True(hookDoc.RootElement.TryGetProperty("hooks", out _));
    }
}
