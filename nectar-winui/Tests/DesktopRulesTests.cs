using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;
public class DesktopRulesTests
{
    [Theory]
    [InlineData("foo.pdf.crdownload", "")]
    [InlineData("invoice_37.pdf", "Receipts")]
    [InlineData("test.jpg", "Images")]
    [InlineData("font.exe", "Installers")]
    public void Sorting(string file, string expected) => Assert.Equal(expected, DesktopRules.Category(file, null));

    [Fact]
    public void OriginIsExact()
    {
        Assert.Equal("Design exports", DesktopRules.Category("art.png", "figma.com"));
        Assert.Equal("Images", DesktopRules.Category("art.png", "fakefigma.com"));
    }

    [Theory]
    [InlineData("../pic")]
    [InlineData("nul")]
    [InlineData("C:foo")]
    public void RejectBadNames(string value) => Assert.Throws<ArgumentException>(() => DesktopRules.PngName(value));

    [Fact]
    public void CheckBindings() => Assert.Single(DesktopRules.Conflicts(
        "code.exe,Alt+Control+C,Copy\nother,Ctrl+Alt+C,Close", "code", ["Ctrl+Alt+C"]));

    [Fact]
    public void WaitForCompletion()
    {
        Assert.False(DesktopRules.Finished("10% complete", "100%"));
        Assert.False(DesktopRules.Finished("incomplete", "complete"));
        Assert.True(DesktopRules.Finished("Export Complete!", "complete"));
    }
}
