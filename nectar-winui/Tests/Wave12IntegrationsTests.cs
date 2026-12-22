using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave12IntegrationsTests
{
    [Fact]
    public void BrowserBookmarkService_ParsesNestedChromiumJson()
    {
        const string json = """
        {
          "roots": {
            "bookmark_bar": {
              "type": "folder",
              "name": "Bookmarks Bar",
              "children": [
                { "type": "url", "name": "GitHub", "url": "https://github.com/Catsarepro21/Nectar" },
                {
                  "type": "folder",
                  "name": "Dev",
                  "children": [
                    { "type": "url", "name": "WinUI Docs", "url": "https://learn.microsoft.com/windows/apps/winui" },
                    { "type": "url", "name": "Ignored JS", "url": "javascript:void(0)" }
                  ]
                }
              ]
            }
          }
        }
        """;

        var list = BrowserBookmarkService.ParseChromiumBookmarksJson(json, "Chrome");
        Assert.Equal(2, list.Count);
        Assert.Equal("GitHub", list[0].Title);
        Assert.Equal("Chrome", list[0].Browser);
        Assert.Equal("Bookmarks Bar/Dev", list[1].Folder);
    }

    [Theory]
    [InlineData("https://github.com/Catsarepro21/Nectar.git", "Catsarepro21", "Nectar")]
    [InlineData("git@github.com:Catsarepro21/Nectar.git", "Catsarepro21", "Nectar")]
    [InlineData("https://github.com/microsoft/PowerToys", "microsoft", "PowerToys")]
    public void GitHubIntegrationService_ParsesHttpsAndSshRemotes(string url, string expectedOwner, string expectedRepo)
    {
        Assert.True(GitHubIntegrationService.TryParseGitHubRemoteUrl(url, out string owner, out string repo, out string webUrl));
        Assert.Equal(expectedOwner, owner);
        Assert.Equal(expectedRepo, repo);
        Assert.Equal($"https://github.com/{expectedOwner}/{expectedRepo}", webUrl);
    }

    [Fact]
    public void GitHubIntegrationService_PrefersOriginInGitConfig()
    {
        const string config = """
        [core]
            repositoryformatversion = 0
        [remote "upstream"]
            url = https://github.com/other/repo.git
        [remote "origin"]
            url = git@github.com:Catsarepro21/Nectar.git
        """;

        Assert.True(GitHubIntegrationService.TryParseGitConfig(config, out string owner, out string repo, out string webUrl));
        Assert.Equal("Catsarepro21", owner);
        Assert.Equal("Nectar", repo);
        Assert.Equal("https://github.com/Catsarepro21/Nectar", webUrl);
    }

    [Fact]
    public void TailscaleService_ParsesSelfAndPeersFromStatusJson()
    {
        const string json = """
        {
          "Self": {
            "HostName": "rehan-pc",
            "DNSName": "rehan-pc.tailnet.ts.net.",
            "OS": "windows",
            "TailscaleIPs": ["100.64.0.10", "fd7a:115c::1"]
          },
          "Peer": {
            "nodekey:1": {
              "HostName": "macbook-air",
              "DNSName": "macbook-air.tailnet.ts.net.",
              "OS": "macOS",
              "Online": true,
              "TailscaleIPs": ["100.64.0.11"]
            },
            "nodekey:2": {
              "HostName": "pihole-pi",
              "DNSName": "pihole-pi.tailnet.ts.net.",
              "OS": "linux",
              "Online": false,
              "TailscaleIPs": ["100.64.0.12"]
            }
          }
        }
        """;

        var peers = TailscaleService.ParseStatusJson(json);
        Assert.Equal(3, peers.Count);
        Assert.Contains(peers, p => p.HostName == "rehan-pc" && p.IsSelf && p.IpAddress == "100.64.0.10");
        Assert.Contains(peers, p => p.HostName == "macbook-air" && p.Online && p.DnsName == "macbook-air.tailnet.ts.net");
        Assert.Contains(peers, p => p.HostName == "pihole-pi" && !p.Online);
    }

    [Fact]
    public void TerminalProfileService_ParsesProfilesAndSkipsHidden()
    {
        const string json = """
        {
          // JSONC comment should be tolerated
          "profiles": {
            "list": [
              { "name": "PowerShell 7", "commandline": "pwsh.exe" },
              { "name": "Ubuntu", "source": "Windows.Terminal.Wsl" },
              { "name": "Hidden Shell", "hidden": true, "commandline": "cmd.exe" }
            ]
          }
        }
        """;

        var profiles = TerminalProfileService.ParseSettingsJson(json);
        Assert.Equal(2, profiles.Count);
        Assert.Equal("PowerShell 7", profiles[0].Name);
        Assert.Equal("Ubuntu", profiles[1].Name);
        Assert.Equal("Windows.Terminal.Wsl", profiles[1].Source);
    }

    [Fact]
    public void PortProcessService_ParsesNetstatListeningEntriesAndProtectsSystem()
    {
        const string netstat = """
        Active Connections

          Proto  Local Address          Foreign Address        State           PID
          TCP    0.0.0.0:3000           0.0.0.0:0              LISTENING       14220
          TCP    127.0.0.1:5173         0.0.0.0:0              LISTENING       21904
          TCP    127.0.0.1:5173         127.0.0.1:50120        ESTABLISHED     21904
          TCP    [::]:8080              [::]:0                 LISTENING       9001
        """;

        var ports = PortProcessService.ParseNetstatOutput(netstat, pid => pid switch
        {
            14220 => "node",
            21904 => "vite",
            _ => "python"
        });

        Assert.Equal(3, ports.Count);
        Assert.Equal(3000, ports[0].Port);
        Assert.Equal("node", ports[0].ProcessName);
        Assert.Equal(5173, ports[1].Port);
        Assert.Equal(8080, ports[2].Port);

        Assert.True(PortProcessService.IsProtectedProcess("explorer"));
        Assert.True(PortProcessService.IsProtectedProcess("Nectar.WinUI"));
        Assert.False(PortProcessService.IsProtectedProcess("node"));
    }
}
