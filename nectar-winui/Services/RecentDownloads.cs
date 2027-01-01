namespace Nectar.WinUI.Services;

/// <summary>Timestamp-only view filter; clearing recents never modifies or deletes a file.</summary>
public static class RecentDownloads
{
    public static DateTime ActivityTime(DateTime createdUtc, DateTime writtenUtc) =>
        createdUtc > writtenUtc ? createdUtc : writtenUtc;

    public static bool IsVisible(DateTime createdUtc, DateTime writtenUtc, DateTime clearedUtc) =>
        clearedUtc == DateTime.MinValue || ActivityTime(createdUtc, writtenUtc) > clearedUtc;
}
