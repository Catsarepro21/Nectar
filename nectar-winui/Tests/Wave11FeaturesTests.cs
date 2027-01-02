using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave11FeaturesTests
{
    [Fact]
    public void ParseScriptMetadata_ExtractsPowerShellAndBatchHeaders()
    {
        var ps = ScriptAndSnippetService.ParseScriptMetadata(
            @"C:\Scripts\deploy.ps1",
            ["# @name: Deploy Staging", "# @description: Push build to staging", "# @arg1: Branch name"]);
        Assert.Equal("Deploy Staging", ps.Name);
        Assert.Equal("Push build to staging", ps.Description);
        Assert.Equal("Branch name", ps.Arg1Prompt);
        Assert.Equal(".ps1", ps.Extension);

        var bat = ScriptAndSnippetService.ParseScriptMetadata(
            @"C:\Scripts\flush_dns.bat",
            [":: @name Flush DNS", ":: @description Clear Windows DNS cache"]);
        Assert.Equal("Flush DNS", bat.Name);
        Assert.Equal("Clear Windows DNS cache", bat.Description);
        Assert.Null(bat.Arg1Prompt);
    }

    [Fact]
    public void ExpandSnippetTemplate_ReplacesDynamicPlaceholders()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 22, 14, 30, 0, TimeSpan.Zero);
        string result = ScriptAndSnippetService.ExpandSnippetTemplate(
            "Date={date} Time={time} Clip={clipboard} Id={uuid} Arg={arg}",
            clipboardText: "hello-clip",
            arg: "prod",
            nowOverride: fixedNow,
            guidFactory: () => "11111111-2222-3333-4444-555555555555");

        Assert.Equal("Date=2026-12-22 Time=14:30 Clip=hello-clip Id=11111111-2222-3333-4444-555555555555 Arg=prod", result);
    }

    [Fact]
    public void BuildQuicklinkUrl_EscapesQueryArg()
    {
        string url = ScriptAndSnippetService.BuildQuicklinkUrl("https://github.com/{arg}", "Catsarepro21/Nectar");
        Assert.Equal("https://github.com/Catsarepro21%2FNectar", url);
    }

    [Fact]
    public void ParseSshConfig_ExtractsHostsAndSkipsWildcards()
    {
        const string cfg = """
            # Home servers
            Host pi-adguard
                HostName 100.64.0.12
                User rehan

            Host *
                ServerAliveInterval 60

            Host macbook-air
                HostName 100.64.0.15
                User admin
            """;

        var hosts = WorkspaceJumpService.ParseSshConfig(cfg);
        Assert.Equal(2, hosts.Count);
        Assert.Equal("pi-adguard", hosts[0].Alias);
        Assert.Equal("100.64.0.12", hosts[0].HostName);
        Assert.Equal("rehan", hosts[0].User);
        Assert.Equal("macbook-air", hosts[1].Alias);
    }

    [Fact]
    public void ParseVsCodeStorageJson_DecodesFileUrisAndDeduplicates()
    {
        const string json = """
            {
              "profileAssociations": {
                "workspaces": {
                  "file:///c%3A/Users/rehan/Nectar": "__default__profile__",
                  "file:///c%3A/Users/rehan/My%20Project": "__default__profile__"
                }
              },
              "windowsState": {
                "lastActiveWindow": {
                  "folder": "file:///c%3A/Users/rehan/Nectar"
                }
              }
            }
            """;

        var spaces = WorkspaceJumpService.ParseVsCodeStorageJson(json);
        Assert.Equal(2, spaces.Count);
        Assert.Contains(spaces, w => w.Name == "Nectar");
        Assert.Contains(spaces, w => w.Name == "My Project");
    }

    [Fact]
    public void ParseAgentEvent_ParsesClaudeCodeAndRejectsInvalidJson()
    {
        var ev = AgentHookService.ParseAgentEvent(
            """{"agent":"Claude Code","status":"Needs Approval","detail":"Run dotnet test","requestId":"req-42","requiresApproval":true}""");
        Assert.NotNull(ev);
        Assert.Equal("Claude Code", ev!.Agent);
        Assert.Equal("Needs Approval", ev.Status);
        Assert.Equal("Run dotnet test", ev.Detail);
        Assert.Equal("req-42", ev.RequestId);
        Assert.True(ev.RequiresApproval);

        Assert.Null(AgentHookService.ParseAgentEvent("not json"));
        Assert.Null(AgentHookService.ParseAgentEvent("   "));
    }

    [Theory]
    [InlineData("0x80070005", "E_ACCESSDENIED", "HRESULT")]
    [InlineData("0xC0000005", "STATUS_ACCESS_VIOLATION", "NTSTATUS")]
    [InlineData("0x80070002", "ERROR_FILE_NOT_FOUND", "HRESULT")]
    public void TryEvaluateWindowsErrorCode_DecodesHresultAndNtstatus(string input, string expectedSymbol, string expectedBadge)
    {
        Assert.True(CommandPaletteEngine.TryEvaluateWindowsErrorCode(input, out string title, out _, out _, out string badge));
        Assert.Contains(expectedSymbol, title);
        Assert.Equal(expectedBadge, badge);
    }

    [Fact]
    public void TryEvaluateWebBang_SupportsWinGet()
    {
        Assert.True(CommandPaletteEngine.TryEvaluateWebBang("winget powertoys", out _, out _, out string payload, out string badge));
        Assert.Equal("WinGet", badge);
        Assert.Equal("url:https://winget.run/search?query=powertoys", payload);
    }
}
