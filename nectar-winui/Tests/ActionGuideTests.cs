using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public class ActionGuideTests
{
    private static readonly PaletteItem Share = new("act:share","Share files","Windows chooser","",
        PaletteItemKind.Action,"Files","share_files");

    [Fact]
    public void BrowseOnlyPublicActionsAndMatchAcrossFields()
    {
        PaletteItem[] items = [Share, Share with { Kind = PaletteItemKind.Clipboard },
            Share with { Id = "file:0" }, Share with { Kind = PaletteItemKind.Window }];
        Assert.Equal(Share, Assert.Single(ActionGuide.Find(items, "?")));
        Assert.Equal(Share, Assert.Single(ActionGuide.Find(items, "? WINDOWS   share")));
        Assert.Empty(ActionGuide.Find(items, "? missing"));
    }

    [Theory]
    [InlineData(PaletteItemKind.Action, "openpath:C:\\photo.jpg", "C:\\photo.jpg")]
    [InlineData(PaletteItemKind.Action, "copy:hello", "hello")]
    [InlineData(PaletteItemKind.Action, "tab:3", "Share files")]
    [InlineData(PaletteItemKind.Window, "45667", "Share files")]
    [InlineData(PaletteItemKind.Clipboard, "copy:hello ", "copy:hello ")]
    public void CopyOnlyUserFacingValues(PaletteItemKind kind, string payload, string expected) =>
        Assert.Equal(expected, ActionGuide.CopyText(Share with { Kind = kind, Payload = payload }));
}
