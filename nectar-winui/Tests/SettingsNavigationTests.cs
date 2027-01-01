using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class SettingsNavigationTests
{
    [Fact]
    public void PagesHaveStableUniqueIdsAndGeneralFirst()
    {
        var pages = SettingsNavigation.Pages;
        Assert.Equal("general", pages[0].Id);
        Assert.Equal(pages.Count, pages.Select(p => p.Id).Distinct().Count());
        Assert.Contains(pages, p => p.Id == "updates");
        Assert.Contains(pages, p => p.Id == "connections");
        Assert.Contains(pages, p => p.Id == "advanced");
    }

    [Theory]
    [InlineData("Performance & diagnostics", "performance diagnostics", true)]
    [InlineData("BlueBubbles for Find My", "find my", true)]
    [InlineData("Dock window previews", "window preview", true)]
    [InlineData("Time and temperature", "download", false)]
    [InlineData("Developer builds", "local source builder", true)]
    [InlineData("Learn Nectar", "onboarding", true)]
    public void SearchMatchesLabelsAndAliases(string labels, string query, bool expected)
    {
        Assert.Equal(expected, SettingsNavigation.Matches(labels + " " + SettingsNavigation.Aliases(labels), SettingsNavigation.Terms(query)));
    }
}
