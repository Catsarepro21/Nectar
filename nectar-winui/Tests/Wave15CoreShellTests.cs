using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave15CoreShellTests
{
    [Theory]
    [InlineData("running", false, true)]
    [InlineData("Thinking", false, true)]
    [InlineData("working", false, true)]
    [InlineData("building", false, true)]
    [InlineData("needs input", true, true)]
    [InlineData("done", false, false)]
    [InlineData("complete", false, false)]
    [InlineData("completed", false, false)]
    [InlineData("error", false, false)]
    [InlineData("idle", false, false)]
    public void AgentHookService_ClassifiesRunningVsTerminalStatuses(string status, bool requiresApproval, bool expectedRunning)
    {
        var ev = new AgentHookEvent("Codex", status, "detail", null, requiresApproval);
        Assert.Equal(expectedRunning, AgentHookService.IsRunningEvent(ev));
    }

    [Fact]
    public void AgentHookService_ParsesApprovalAndRunningJson()
    {
        const string json = """{"agent":"Codex","status":"running","detail":"Compiling solution","requiresApproval":false}""";
        var ev = AgentHookService.ParseAgentEvent(json);
        Assert.NotNull(ev);
        Assert.True(AgentHookService.IsRunningEvent(ev!));
        Assert.Equal("Codex", ev.Agent);
    }

    [Fact]
    public void BlueBubblesService_BuildsPrivateApiAndFallbackPayloads()
    {
        string priv = AppIntegrationService.BuildBlueBubblesReplyPayload("iMessage;-;+15551234567", "On my way", usePrivateApi: true);
        Assert.Contains("\"method\":\"private-api\"", priv);
        Assert.Contains("\"message\":\"On my way\"", priv);

        string fallback = AppIntegrationService.BuildBlueBubblesReplyPayload("iMessage;-;+15551234567", "On my way", usePrivateApi: false);
        Assert.Contains("\"method\":\"apple-script\"", fallback);
    }
}
