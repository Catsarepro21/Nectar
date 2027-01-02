using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public class Wave19BehavioralTests
{
    [Fact]
    public void SelectBestRelease_RejectsLegacyTauriReleasesAndGenericInstallers()
    {
        const string tauriOnlyJson = """
        [
          {
            "tag_name": "v2.5.0",
            "draft": false,
            "prerelease": false,
            "body": "Legacy Tauri release",
            "html_url": "https://github.com/Catsarepro21/Nectar/releases/tag/v2.5.0",
            "assets": [
              { "name": "Nectar-Setup-2.5.0.exe", "browser_download_url": "https://example.com/tauri.exe" },
              { "name": "Nectar-Portable-2.5.0.zip", "browser_download_url": "https://example.com/tauri.zip" },
              { "name": "Nectar-tauri-x64.exe", "browser_download_url": "https://example.com/tauri-x64.exe" }
            ]
          }
        ]
        """;

        var result = ReliabilityHelpers.SelectBestRelease(tauriOnlyJson, "2.0.0-winui.1", includePrerelease: true, preferPortableZip: false);
        Assert.Null(result);
    }

    [Fact]
    public void SelectBestRelease_AcceptsStrictWinUiX64AssetWithManifest()
    {
        const string winuiJson = """
        [
          {
            "tag_name": "v2.1.0",
            "draft": false,
            "prerelease": false,
            "body": "WinUI 3 release",
            "html_url": "https://github.com/Catsarepro21/Nectar/releases/tag/v2.1.0",
            "assets": [
              { "name": "Nectar-WinUI-x64-2.1.0.exe", "browser_download_url": "https://example.com/winui.exe" },
              { "name": "Nectar-WinUI-x64-2.1.0.zip", "browser_download_url": "https://example.com/winui.zip" },
              { "name": "nectar-winui-manifest.json", "browser_download_url": "https://example.com/nectar-winui-manifest.json" }
            ]
          }
        ]
        """;

        var installer = ReliabilityHelpers.SelectBestRelease(winuiJson, "2.0.0-winui.1", includePrerelease: false, preferPortableZip: false);
        Assert.NotNull(installer);
        Assert.Equal("Nectar-WinUI-x64-2.1.0.exe", installer!.AssetName);
        Assert.Equal("https://example.com/nectar-winui-manifest.json", installer.ManifestUrl);

        var portable = ReliabilityHelpers.SelectBestRelease(winuiJson, "2.0.0-winui.1", includePrerelease: false, preferPortableZip: true);
        Assert.NotNull(portable);
        Assert.Equal("Nectar-WinUI-x64-2.1.0.zip", portable!.AssetName);
    }

    [Fact]
    public void CompareSemVer_OrdersNumericPrereleaseIdentifiersProperly()
    {
        Assert.True(ReliabilityHelpers.CompareSemVer("2.0.0-beta.10", "2.0.0-beta.2") > 0);
        Assert.True(ReliabilityHelpers.CompareSemVer("2.0.0-rc.1", "2.0.0-beta.99") > 0);
        Assert.True(ReliabilityHelpers.CompareSemVer("2.0.0", "2.0.0-rc.1") > 0);
        Assert.True(ReliabilityHelpers.CompareSemVer("2.0.0-winui.10", "2.0.0-winui.2") > 0);
    }

    [Fact]
    public void TryValidateWinUiManifest_RejectsWrongShellArchOrMissingHash()
    {
        string validHash = new string('f', 64);
        string okManifest = $$"""
        {"shell":"winui3","arch":"x64","version":"2.1.0","assetName":"Nectar-WinUI-x64-2.1.0.exe","sha256":"{{validHash}}"}
        """;
        Assert.True(ReliabilityHelpers.TryValidateWinUiManifest(okManifest, "Nectar-WinUI-x64-2.1.0.exe", out var m, out _));
        Assert.NotNull(m);

        string tauriManifest = $$"""
        {"shell":"tauri","arch":"x64","version":"2.1.0","assetName":"Nectar-WinUI-x64-2.1.0.exe","sha256":"{{validHash}}"}
        """;
        Assert.False(ReliabilityHelpers.TryValidateWinUiManifest(tauriManifest, "Nectar-WinUI-x64-2.1.0.exe", out _, out string err));
        Assert.Contains("shell mismatch", err);

        string armManifest = $$"""
        {"shell":"winui3","arch":"arm64","version":"2.1.0","assetName":"Nectar-WinUI-x64-2.1.0.exe","sha256":"{{validHash}}"}
        """;
        Assert.False(ReliabilityHelpers.TryValidateWinUiManifest(armManifest, "Nectar-WinUI-x64-2.1.0.exe", out _, out _));
    }

    [Theory]
    [InlineData("Valid", true)]
    [InlineData("NotSigned", false)]
    [InlineData("HashMismatch", false)]
    [InlineData("NotTrusted", false)]
    [InlineData("Unknown", false)]
    [InlineData("", false)]
    public void IsTrustedAuthenticodeStatus_StrictlyRequiresValid(string status, bool expected)
    {
        Assert.Equal(expected, ReliabilityHelpers.IsTrustedAuthenticodeStatus(status));
    }

    [Fact]
    public void BuildLocalBuilderSwapScript_RollbackOnlyDeletesAttemptedUpdateFiles()
    {
        string script = ReliabilityHelpers.BuildLocalBuilderSwapScript(
            @"C:\src\Nectar",
            @"C:\Apps\Nectar",
            999,
            @"C:\Temp\swap.log");

        Assert.Contains("$attemptedSet", script);
        Assert.Contains("foreach ($rel in $attemptedSet)", script);
        Assert.Contains("if (-not $backupSet.Contains($rel))", script);
        Assert.DoesNotContain("Get-ChildItem -LiteralPath $dst -Recurse -Force -File", script);
    }
}
