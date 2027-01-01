using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class FileBadgeRulesTests
{
    [Theory]
    [InlineData("report.pdf", FileBadgeKind.Pdf, "PDF", ".pdf")]
    [InlineData(@"C:\Users\Me\REPORT.PDF", FileBadgeKind.Pdf, "PDF", ".pdf")]
    [InlineData("photo.JpG", FileBadgeKind.Image, "JPG", ".jpg")]
    [InlineData("archive.7Z", FileBadgeKind.Archive, "7Z", ".7z")]
    [InlineData("movie.mov", FileBadgeKind.Video, "MOV", ".mov")]
    [InlineData("notes.docx", FileBadgeKind.Document, "DOCX", ".docx")]
    [InlineData("data.xlsx", FileBadgeKind.Spreadsheet, "XLSX", ".xlsx")]
    [InlineData("setup.msi", FileBadgeKind.Installer, "MSI", ".msi")]
    [InlineData("test.odd", FileBadgeKind.Generic, "ODD", ".odd")]
    [InlineData(null, FileBadgeKind.Generic, "", "file")]
    [InlineData("", FileBadgeKind.Generic, "", "file")]
    [InlineData("   ", FileBadgeKind.Generic, "", "file")]
    [InlineData("no-extension", FileBadgeKind.Generic, "", "file")]
    [InlineData("https://example.com/file.pdf", FileBadgeKind.Link, "LINK", "link")]
    public void MapsTypesAndNormalizesKey(string? path, FileBadgeKind kind, string label, string key)
    {
        var result = FileBadgeRules.Resolve(path);
        Assert.Equal(new FileBadgeDescriptor(kind, label, key), result);
    }

    [Fact] public void KeysIgnoreParentDirectoryAndCase()
    {
        Assert.Equal(FileBadgeRules.Resolve(@"C:\One.PDF\Report.Pdf").CacheKey, FileBadgeRules.Resolve("different.pdf").CacheKey);
        Assert.Equal("folder", FileBadgeRules.Resolve("folder.pdf", directory: true).CacheKey);
        Assert.Equal("", FileBadgeRules.NormalizeExtension(@"C:\folder.with.dot\noext"));
        Assert.Equal("", FileBadgeRules.NormalizeExtension("file.bad:stream"));
    }
}
