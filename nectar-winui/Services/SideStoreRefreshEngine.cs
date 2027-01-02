namespace Nectar.WinUI.Services;

public sealed record SideStoreRefreshStatus(
    bool IsTracked,
    bool IsExpired,
    bool IsDueSoon,
    double RemainingHours,
    string BadgeLabel,
    string Tooltip);

/// <summary>
/// Pure 7-day SideStore app-signing countdown evaluator for Nectar's Notch Phone tab.
/// </summary>
public static class SideStoreRefreshEngine
{
    public const int SigningWindowDays = 7;

    public static SideStoreRefreshStatus Evaluate(DateTimeOffset? lastRefreshUtc, DateTimeOffset nowUtc)
    {
        if (lastRefreshUtc is null)
        {
            return new SideStoreRefreshStatus(
                IsTracked: false,
                IsExpired: false,
                IsDueSoon: false,
                RemainingHours: 0,
                BadgeLabel: "SideStore · Track 7d",
                Tooltip: "Click when you refresh SideStore apps to start a 7-day countdown");
        }

        var expiresAt = lastRefreshUtc.Value.ToUniversalTime().AddDays(SigningWindowDays);
        double remHours = Math.Min((expiresAt - nowUtc.ToUniversalTime()).TotalHours, SigningWindowDays * 24.0);
        if (remHours <= 0)
        {
            return new SideStoreRefreshStatus(
                IsTracked: true,
                IsExpired: true,
                IsDueSoon: true,
                RemainingHours: 0,
                BadgeLabel: "SideStore · Refresh due",
                Tooltip: "7-day signing window elapsed — click after refreshing in SideStore");
        }

        if (remHours < 24.0)
        {
            int hrs = Math.Max(1, (int)Math.Ceiling(remHours));
            return new SideStoreRefreshStatus(
                IsTracked: true,
                IsExpired: false,
                IsDueSoon: true,
                RemainingHours: remHours,
                BadgeLabel: $"SideStore · {hrs}h left",
                Tooltip: $"Refresh SideStore within {hrs}h — click after refreshing to reset to 7d");
        }

        int days = (int)Math.Floor(remHours / 24.0);
        return new SideStoreRefreshStatus(
            IsTracked: true,
            IsExpired: false,
            IsDueSoon: false,
            RemainingHours: remHours,
            BadgeLabel: $"SideStore · {days}d left",
            Tooltip: $"SideStore apps valid for ~{days}d — click after refreshing to reset to 7d");
    }
}
