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
    [Theory]
    [InlineData("gesture:peek", "spacebar preview")]
    [InlineData("gesture:explorer", "show more options")]
    [InlineData("tools:Files", "move here")]
    [InlineData("tools:Basket", "collect files")]
    [InlineData("tools:Keys", "hotkey conflicts")]
    [InlineData("session_dashboard", "resource usage")]
    [InlineData("wake_anchor_restore", "monitor reconnect")]
    [InlineData("tab:6", "notification center")]
    [InlineData("integration_checklist", "connect services")]
    public void EverydayAliasesFindExistingCommands(string payload, string query)
    {
        var action = Share with { Id = "act:fixture", Title = "Distinct command", Subtitle = "Description", Payload = payload };
        Assert.Equal(action, Assert.Single(ActionGuide.Find([action], "? " + query)));
        Assert.Equal(action, Assert.Single(CommandPaletteEngine.Search(query, [action])));
        Assert.Equal(action, Assert.Single(WindowsSearchEngine.SearchUnified(query, [action], [],
            new WindowsSearchFrecency(), DateTimeOffset.UtcNow)));
        Assert.Equal(0, ActionGuide.AliasScore(query, action with { Kind = PaletteItemKind.Clipboard }));
    }

}
