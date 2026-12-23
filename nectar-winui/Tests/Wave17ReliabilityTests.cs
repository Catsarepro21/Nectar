using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public class Wave17ReliabilityTests
{
    private sealed record FakeMsg(string Guid, string Text, bool IsFromMe);

    [Fact]
    public void ShouldReuseSavedBlueBubblesPassword_AllowsStartupLoad()
    {
        Assert.True(ReliabilityHelpers.ShouldReuseSavedBlueBubblesPassword(
            isStartupLoad: true,
            currentServerUrl: "",
            importedServerUrl: "https://bb.example.com"));
    }

    [Fact]
    public void ShouldReuseSavedBlueBubblesPassword_AllowsSameNormalizedServerUrlOnImport()
    {
        Assert.True(ReliabilityHelpers.ShouldReuseSavedBlueBubblesPassword(
            isStartupLoad: false,
            currentServerUrl: "https://bb.example.com/",
            importedServerUrl: "  HTTPS://BB.EXAMPLE.COM  "));
    }

    [Fact]
    public void ShouldReuseSavedBlueBubblesPassword_RejectsChangedServerUrlOnImport()
    {
        Assert.False(ReliabilityHelpers.ShouldReuseSavedBlueBubblesPassword(
            isStartupLoad: false,
            currentServerUrl: "https://bb.example.com",
            importedServerUrl: "https://attacker.example.net"));
    }

    [Fact]
    public void ShouldReuseSavedBlueBubblesPassword_RejectsWhenNoCurrentServerConfigured()
    {
        Assert.False(ReliabilityHelpers.ShouldReuseSavedBlueBubblesPassword(
            isStartupLoad: false,
            currentServerUrl: "",
            importedServerUrl: "https://bb.example.com"));
    }

    [Fact]
    public void ServerBoundSecret_RejectsDifferentServerUrlEvenOnStartup()
    {
        string serialized = ReliabilityHelpers.SerializeServerBoundSecret("https://my-mac.ts.net/", "ENCRYPTED_B64");

        Assert.True(ReliabilityHelpers.TryExtractServerBoundSecret(
            serialized, "HTTPS://MY-MAC.TS.NET", allowLegacyUnbound: true, out string okPwd));
        Assert.Equal("ENCRYPTED_B64", okPwd);

        // Even with allowLegacyUnbound: true (startup load), a mismatched server URL MUST be rejected
        Assert.False(ReliabilityHelpers.TryExtractServerBoundSecret(
            serialized, "https://attacker.example.net", allowLegacyUnbound: true, out string badPwd));
        Assert.Equal(string.Empty, badPwd);
    }

    [Fact]
    public void ExtractNewIncomingMessages_ReturnsAllNewMessagesInChronologicalOrder()
    {
        var seenGuids = new HashSet<string>(StringComparer.Ordinal);
        var seenOrder = new Queue<string>();

        var initial = new[]
        {
            new FakeMsg("m2", "older", false),
            new FakeMsg("m1", "oldest", false),
        };
        var initialOut = ReliabilityHelpers.ExtractNewIncomingMessages(
            initial, m => m.Guid, m => !m.IsFromMe && !string.IsNullOrWhiteSpace(m.Text),
            seenGuids, seenOrder, emitNew: false);
        Assert.Empty(initialOut);
        Assert.Equal(2, seenGuids.Count);

        var poll = new[]
        {
            new FakeMsg("m6", "third new", false),
            new FakeMsg("m5", "my reply", true),
            new FakeMsg("m4", "second new", false),
            new FakeMsg("m3", "first new", false),
            new FakeMsg("m2", "older", false),
        };
        var arrived = ReliabilityHelpers.ExtractNewIncomingMessages(
            poll, m => m.Guid, m => !m.IsFromMe && !string.IsNullOrWhiteSpace(m.Text),
            seenGuids, seenOrder, emitNew: true);

        Assert.Equal(3, arrived.Count);
        Assert.Equal("m3", arrived[0].Guid);
        Assert.Equal("m4", arrived[1].Guid);
        Assert.Equal("m6", arrived[2].Guid);
    }

    [Fact]
    public void ExtractNewIncomingMessages_RespectsBoundedSeenCapacity()
    {
        var seenGuids = new HashSet<string>(StringComparer.Ordinal);
        var seenOrder = new Queue<string>();

        var msgs = Enumerable.Range(1, 10).Select(i => new FakeMsg($"g{i}", $"msg {i}", false)).ToList();
        var emitted = ReliabilityHelpers.ExtractNewIncomingMessages(
            msgs, m => m.Guid, _ => true, seenGuids, seenOrder, emitNew: true, maxSeen: 4);

        Assert.Equal(10, emitted.Count);
        Assert.Equal(4, seenGuids.Count);
        Assert.Equal(4, seenOrder.Count);
    }

    [Fact]
    public void BuildLocalBuilderSwapScript_IncludesRollbackCleanupAndBackupPreservation()
    {
        string script = ReliabilityHelpers.BuildLocalBuilderSwapScript(
            @"C:\src\Nectar",
            @"C:\Users\Rehan\AppData\Local\Programs\Nectar",
            12345,
            @"C:\Users\Rehan\AppData\Local\Nectar\swap.log");

        Assert.Contains("nectar-swap-backup-", script);
        Assert.Contains("rolling back from $backup", script);
        Assert.Contains("Remove any partially installed new files", script);
        Assert.Contains("Preserving recovery backup at $backup", script);
        Assert.Contains("if (($copied -or $rolledBack) -and (Test-Path -LiteralPath $exe))", script);
    }

    [Fact]
    public void CompareSemVer_OrdersStableAndPrereleaseCorrectly()
    {
        Assert.True(ReliabilityHelpers.CompareSemVer("v1.15.0", "1.14.1") > 0);
        Assert.True(ReliabilityHelpers.CompareSemVer("1.15.0", "1.15.0-beta.1") > 0);
        Assert.True(ReliabilityHelpers.CompareSemVer("1.15.0-beta.2", "1.15.0-beta.1") > 0);
        Assert.Equal(0, ReliabilityHelpers.CompareSemVer("v1.14.1", "1.14.1"));
    }

    [Fact]
    public void SelectBestRelease_RespectsChannelAndPortablePreference()
    {
        const string json = """
        [
          {
            "tag_name": "v1.16.0-beta.1",
            "draft": false,
            "prerelease": true,
            "body": "Beta notes",
            "html_url": "https://github.com/Catsarepro21/Nectar/releases/tag/v1.16.0-beta.1",
            "assets": [
              { "name": "Nectar-Setup-1.16.0-beta.1.exe", "browser_download_url": "https://example.com/beta.exe" },
              { "name": "Nectar-Portable-1.16.0-beta.1.zip", "browser_download_url": "https://example.com/beta.zip" }
            ]
          },
          {
            "tag_name": "v1.15.0",
            "draft": false,
            "prerelease": false,
            "body": "Stable notes",
            "html_url": "https://github.com/Catsarepro21/Nectar/releases/tag/v1.15.0",
            "assets": [
              { "name": "Nectar-Setup-1.15.0.exe", "browser_download_url": "https://example.com/stable.exe" },
              { "name": "SHA256SUMS.txt", "browser_download_url": "https://example.com/SHA256SUMS.txt" }
            ]
          }
        ]
        """;

        var stable = ReliabilityHelpers.SelectBestRelease(json, "1.14.1", includePrerelease: false, preferPortableZip: false);
        Assert.NotNull(stable);
        Assert.Equal("v1.15.0", stable!.TagName);
        Assert.Equal("Nectar-Setup-1.15.0.exe", stable.AssetName);
        Assert.Equal("https://example.com/SHA256SUMS.txt", stable.Sha256SumsUrl);

        var prePortable = ReliabilityHelpers.SelectBestRelease(json, "1.14.1", includePrerelease: true, preferPortableZip: true);
        Assert.NotNull(prePortable);
        Assert.Equal("v1.16.0-beta.1", prePortable!.TagName);
        Assert.Equal("Nectar-Portable-1.16.0-beta.1.zip", prePortable.AssetName);
    }

    [Fact]
    public void ParseSha256Sums_ExtractsMatchingHash()
    {
        string hash = new string('a', 64);
        string sums = $"{hash}  Nectar-Setup-1.15.0.exe\n{new string('b', 64)} *other.zip\n";
        Assert.Equal(hash, ReliabilityHelpers.ParseSha256Sums(sums, "Nectar-Setup-1.15.0.exe"));
        Assert.Null(ReliabilityHelpers.ParseSha256Sums(sums, "missing.exe"));
    }

    [Fact]
    public void RedactDiagnosticsText_StripsSecretsAndUserPaths()
    {
        string raw = @"Failed https://mac.ts.net/api?password=topsecret Bearer eyJhbGciOi in C:\Users\Rehan\AppData\Local";
        string redacted = ReliabilityHelpers.RedactDiagnosticsText(raw);
        Assert.DoesNotContain("topsecret", redacted);
        Assert.DoesNotContain("eyJhbGciOi", redacted);
        Assert.DoesNotContain("Rehan", redacted);
        Assert.Contains("password=***", redacted);
        Assert.Contains(@"C:\Users\<redacted>", redacted);
    }
}
