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
}
