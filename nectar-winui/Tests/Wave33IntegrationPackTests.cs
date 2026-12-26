using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave33IntegrationPackTests
{
    [Fact]
    public void SideStoreRefreshEngine_EvaluatesUntrackedValidDueSoonAndExpired()
    {
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

        var untracked = SideStoreRefreshEngine.Evaluate(null, now);
        Assert.False(untracked.IsTracked);
        Assert.Contains("Track", untracked.BadgeLabel);

        var fresh = SideStoreRefreshEngine.Evaluate(now.AddDays(-1), now);
        Assert.True(fresh.IsTracked);
        Assert.False(fresh.IsDueSoon);
        Assert.Equal("SideStore · 6d left", fresh.BadgeLabel);

        var dueSoon = SideStoreRefreshEngine.Evaluate(now.AddDays(-6).AddHours(-12), now);
        Assert.True(dueSoon.IsDueSoon);
        Assert.False(dueSoon.IsExpired);
        Assert.Contains("h left", dueSoon.BadgeLabel);

        var expired = SideStoreRefreshEngine.Evaluate(now.AddDays(-8), now);
        Assert.True(expired.IsExpired);
        Assert.True(expired.IsDueSoon);
        Assert.Contains("due", expired.BadgeLabel);
    }

    [Fact]
    public void DisplayRefreshService_FilterAndSortRates_CapsAtFiveAndKeepsNotableRates()
    {
        var rates = DisplayRefreshService.FilterAndSortRates([24, 50, 59, 60, 100, 120, 144, 165, 180], currentHz: 180);
        Assert.InRange(rates.Count, 1, 5);
        Assert.Contains(60, rates);
        Assert.Contains(180, rates);
        Assert.Equal(rates.OrderBy(x => x).ToList(), rates.ToList());
    }

    [Fact]
    public void AgentHookService_ApplyEventForState_TracksApprovalAndClearsOnCompletion()
    {
        using var svc = new AgentHookService();
        Assert.False(svc.IsTaskRunning);
        Assert.False(svc.HasPendingApproval);

        svc.ApplyEventForState(new AgentHookEvent("Codex", "waiting_approval", "Approve command", "req-1", RequiresApproval: true));
        Assert.True(svc.IsTaskRunning);
        Assert.True(svc.HasPendingApproval);
        Assert.Equal("Codex", svc.LastAgentName);

        svc.ApplyEventForState(new AgentHookEvent("Codex", "completed", "Done", "req-1", RequiresApproval: false));
        Assert.False(svc.IsTaskRunning);
        Assert.False(svc.HasPendingApproval);
    }
}
