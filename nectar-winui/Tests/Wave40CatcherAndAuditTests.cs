using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public class Wave40CatcherAndAuditTests
{
    [Theory]
    [InlineData(@"C:\Users\Rehan\Downloads\archive.zip.crdownload", true)]
    [InlineData(@"C:\Users\Rehan\Downloads\video.mp4.part", true)]
    [InlineData(@"C:\Users\Rehan\Downloads\~$report.docx", true)]
    [InlineData(@"C:\Users\Rehan\Downloads\desktop.ini", true)]
    [InlineData(@"C:\Users\Rehan\Downloads\report.pdf", false)]
    [InlineData(@"C:\Users\Rehan\Pictures\Screenshots\Screenshot 2026-12-26.png", false)]
    public void Catcher_FiltersPartialAndHiddenTempFiles(string path, bool expectedIgnored)
    {
        Assert.Equal(expectedIgnored, RecentFileCatcherEngine.IsIgnoredTempFile(path));
    }

    [Theory]
    [InlineData(@"C:\Users\Rehan\Pictures\Screenshots\Screenshot 2026-12-26.png", true)]
    [InlineData(@"C:\Users\Rehan\AppData\Local\Temp\NectarDrop\snip_20261226.png", true)]
    [InlineData(@"C:\Users\Rehan\AppData\Local\Temp\NectarDrop\redacted_20261226.png", true)]
    [InlineData(@"C:\Users\Rehan\Downloads\invoice.pdf", false)]
    [InlineData(@"C:\Users\Rehan\Downloads\setup.exe", false)]
    public void Catcher_IdentifiesScreenshotsAndSnips(string path, bool expectedScreenshot)
    {
        Assert.Equal(expectedScreenshot, RecentFileCatcherEngine.IsScreenshotPath(path));
    }

    [Fact]
    public void Catcher_TogglesStateCleanlyAndHandlesMissingScreenshot()
    {
        using var svc = new RecentFileCatcherService();
        Assert.True(svc.IsEnabled);
        Assert.False(svc.ToggleEnabled());
        Assert.True(svc.ToggleEnabled());

        Assert.False(svc.AutoDeleteUsedScreenshots);
        Assert.True(svc.ToggleAutoDeleteUsedScreenshots());
        Assert.False(svc.ToggleAutoDeleteUsedScreenshots());

        Assert.False(svc.QuickDeleteScreenshot(null, out string msg));
        Assert.Contains("No recent screenshot", msg);
    }

    [Fact]
    public void Catcher_RefusesPathTraversalAndNonScreenshotPaths()
    {
        using var svc = new RecentFileCatcherService();

        Assert.False(svc.QuickDeleteScreenshot(@"C:\Windows\System32\notepad.exe", out string msg1));
        Assert.Contains("Refused", msg1);

        string siblingPrefix = Path.Combine(Path.GetTempPath(), "NectarDrop_evil", "snip_1.png");
        Assert.False(svc.QuickDeleteScreenshot(siblingPrefix, out string msg2));
        Assert.Contains("Refused", msg2);

        string traversal = Path.Combine(Path.GetTempPath(), "NectarDrop", "..", "important.png");
        Assert.False(svc.QuickDeleteScreenshot(traversal, out string msg3));
        Assert.Contains("Refused", msg3);
    }

    [Fact]
    public void AuditHardening_DictationLoopbackAndPercentEncodedUrlScrubbing()
    {
        Assert.True(DictationAudioMath.TryNormalizeLocalEndpoint("http://127.0.0.1:8178/inference/", out string okUrl));
        Assert.Equal("http://127.0.0.1:8178/inference", okUrl);

        Assert.False(DictationAudioMath.TryNormalizeLocalEndpoint("https://evil.example.com/steal", out _));
        Assert.False(DictationAudioMath.TryNormalizeLocalEndpoint("file:///C:/Windows/win.ini", out _));

        // Percent-encoded tracking param is stripped, OAuth state/code preserved
        string encodedTracking = "https://example.com/page?id=42&%75tm_source=news";
        Assert.Equal("https://example.com/page?id=42", SmartLensEngine.StripTrackingParameters(encodedTracking));

        string oauth = "https://app.example.com/cb?code=abc&state=xyz&utm_source=login";
        Assert.Equal(oauth, SmartLensEngine.StripTrackingParameters(oauth));
    }
}
