using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public class Wave17ReliabilityTests
{
    private sealed record FakeMsg(string Guid, string Text, bool IsFromMe);

    [Fact]
    public void ShouldReuseSavedBlueBubblesPassword_AllowsStartupLoad()
    {
        Assert.True(ReliabilityHelpers.ShouldReuseSavedBlueBubblesPassword(
            isStartupLoad: true,
            currentServerUrl: "",
            importedServerUrl: "https://bb.example.com"));
    }

    [Fact]
    public void ShouldReuseSavedBlueBubblesPassword_AllowsSameNormalizedServerUrlOnImport()
    {
        Assert.True(ReliabilityHelpers.ShouldReuseSavedBlueBubblesPassword(
            isStartupLoad: false,
            currentServerUrl: "https://bb.example.com/",
            importedServerUrl: "  HTTPS://BB.EXAMPLE.COM  "));
    }

    [Fact]
    public void ShouldReuseSavedBlueBubblesPassword_RejectsChangedServerUrlOnImport()
    {
        Assert.False(ReliabilityHelpers.ShouldReuseSavedBlueBubblesPassword(
            isStartupLoad: false,
            currentServerUrl: "https://bb.example.com",
            importedServerUrl: "https://attacker.example.net"));
    }

    [Fact]
    public void ShouldReuseSavedBlueBubblesPassword_RejectsWhenNoCurrentServerConfigured()
    {
        Assert.False(ReliabilityHelpers.ShouldReuseSavedBlueBubblesPassword(
            isStartupLoad: false,
            currentServerUrl: "",
            importedServerUrl: "https://bb.example.com"));
    }

    [Fact]
    public void ExtractNewIncomingMessages_ReturnsAllNewMessagesInChronologicalOrder()
    {
        var seenGuids = new HashSet<string>(StringComparer.Ordinal);
        var seenOrder = new Queue<string>();

        // Cold-start seed (emitNew: false)
        var initial = new[]
        {
            new FakeMsg("m2", "older", false),
            new FakeMsg("m1", "oldest", false),
        };
        var initialOut = ReliabilityHelpers.ExtractNewIncomingMessages(
            initial, m => m.Guid, m => !m.IsFromMe && !string.IsNullOrWhiteSpace(m.Text),
            seenGuids, seenOrder, emitNew: false);
        Assert.Empty(initialOut);
        Assert.Equal(2, seenGuids.Count);

        // Next poll receives 3 new messages in DESC order + 1 outgoing + 1 already-seen
        var poll = new[]
        {
            new FakeMsg("m6", "third new", false),
            new FakeMsg("m5", "my reply", true),
            new FakeMsg("m4", "second new", false),
            new FakeMsg("m3", "first new", false),
            new FakeMsg("m2", "older", false),
        };
        var arrived = ReliabilityHelpers.ExtractNewIncomingMessages(
            poll, m => m.Guid, m => !m.IsFromMe && !string.IsNullOrWhiteSpace(m.Text),
            seenGuids, seenOrder, emitNew: true);

        Assert.Equal(3, arrived.Count);
        Assert.Equal("m3", arrived[0].Guid);
        Assert.Equal("m4", arrived[1].Guid);
        Assert.Equal("m6", arrived[2].Guid);
    }

    [Fact]
    public void ExtractNewIncomingMessages_RespectsBoundedSeenCapacity()
    {
        var seenGuids = new HashSet<string>(StringComparer.Ordinal);
        var seenOrder = new Queue<string>();

        var msgs = Enumerable.Range(1, 10).Select(i => new FakeMsg($"g{i}", $"msg {i}", false)).ToList();
        var emitted = ReliabilityHelpers.ExtractNewIncomingMessages(
            msgs, m => m.Guid, _ => true, seenGuids, seenOrder, emitNew: true, maxSeen: 4);

        Assert.Equal(10, emitted.Count);
        Assert.Equal(4, seenGuids.Count);
        Assert.Equal(4, seenOrder.Count);
    }

    [Fact]
    public void BuildLocalBuilderSwapScript_IncludesBackupRollbackAndGuardedRelaunch()
    {
        string script = ReliabilityHelpers.BuildLocalBuilderSwapScript(
            @"C:\src\Nectar",
            @"C:\Users\Rehan\AppData\Local\Programs\Nectar",
            12345,
            @"C:\Users\Rehan\AppData\Local\Nectar\swap.log");

        Assert.Contains("nectar-swap-backup-", script);
        Assert.Contains("rolling back from $backup", script);
        Assert.Contains("if (($copied -or $rolledBack) -and (Test-Path -LiteralPath $exe))", script);
        Assert.Contains("Skipping relaunch", script);
    }
}
