using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class RealDesktopFeedbackTests
{
    [Theory]
    [InlineData(0xA4, true, false, true)]
    [InlineData(0xA5, false, true, true)]
    [InlineData(0xA4, true, true, false)]
    [InlineData(0xA5, true, true, false)]
    [InlineData(0x12, true, false, true)]
    [InlineData(0x09, false, false, false)]
    public void ReleaseIgnoresPreEventStateOfReleasedAlt(int key, bool left, bool right, bool expected)
        => Assert.Equal(expected, SwitcherRelease.ShouldCommit(key, left, right));

    [Fact]
    public void ClearingRecentsOnlyHidesOldEntriesAndNewDownloadsStillAppear()
    {
        var cutoff = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var old = cutoff.AddMinutes(-1);
        var fresh = cutoff.AddMinutes(1);
        Assert.False(RecentDownloads.IsVisible(old, old, cutoff));
        Assert.False(RecentDownloads.IsVisible(cutoff, cutoff, cutoff));
        Assert.True(RecentDownloads.IsVisible(fresh, old, cutoff)); // copied file preserving old timestamp
        Assert.True(RecentDownloads.IsVisible(old, fresh, cutoff)); // existing download updated later
        Assert.True(RecentDownloads.IsVisible(old, old, DateTime.MinValue)); // Show all
    }
}
