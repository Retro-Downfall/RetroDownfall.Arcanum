using System.Text.Json;
using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Sanctum;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Infrastructure.Repositories;
using RetroDownfall.Arcanum.Infrastructure.Workspaces.CodingTools;
using RetroDownfall.Arcanum.Tests.Mcp;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed partial class WizardIntelligenceProviderTests
{
    [Theory]
    [InlineData("native", true)]
    [InlineData("absent", false)]
    [InlineData("same-name", false)]
    [InlineData("other-connection", false)]
    [InlineData("unreadable", false)]
    [InlineData("unparsed", false)]
    [InlineData("sanctum-disabled", false)]
    public async Task Workspace_check_keeps_console_in_client_result_and_defers_recoverable_console_for_model(
        string scenario, bool expectCompact)
    {
        const string consoleMarker = "compiler fixture raw console";

        var runtime = new CheckModelResultRuntime(consoleMarker, scenario != "unreadable", scenario != "unparsed");

        await using var native = await SdkMcpClientWrapperTests.CreateInitializedClientAsync(_workspace.Root, runtime);

        await using var other = await SdkMcpClientWrapperTests.CreateInitializedClientAsync(_workspace.Root, runtime);

        var tools = new FakeMcpConnectionManager();

        tools.Tools.Add(Assert.Single(await native.GetToolsAsync(), tool => tool.Name == "workspace_check")
            .WithTrustedStructuredResult(TrustedStructuredToolResultKind.WorkspaceCheck));

        if (scenario is "same-name")
        {
            tools.Tools.Add(AIFunctionFactory.Create(() => "unrelated result", "read_tool_output"));
        }
        else if (scenario is not "absent")
        {
            var read = Assert.Single(await (scenario == "other-connection" ? other : native).GetToolsAsync(),
                tool => tool.Name == "read_tool_output");

            ReadOnlyToolProvenance.IssueFinalInternalTool(read);

            tools.Tools.Add(read);
        }

        var campaign = scenario == "sanctum-disabled" ? StrictSanctumCampaign(_workspace.Root) : null;

        ConfigurableSanctumGuard? sanctum = null;

        if (campaign is not null)
        {
            var policy = CampaignRepository.GetSanctumConfig(campaign) with { DisabledTools = ["read_tool_output"] };

            CampaignRepository.SetSanctumConfig(campaign, policy);

            sanctum = new ConfigurableSanctumGuard
            {
                ToolValidator = (campaignId, toolName, _) =>
                {
                    Assert.Equal(campaign.Id.ToString(), campaignId);

                    return Task.FromResult(policy.DisabledTools.Contains(toolName, StringComparer.OrdinalIgnoreCase)
                        ? new SanctumResult { Allowed = false, DenyReason = "The Campaign disables this tool." }
                        : new SanctumResult { Allowed = true });
                },
            };
        }

        var chat = new ScriptingChatClient();

        chat.EnqueueStreamToolCall("workspace_check", "failed-check-model", new() { ["profile"] = "dotnet-build" });

        chat.BeforeCall = () =>
        {
            if (chat.AllStreamingCalls.Count != 2) return;

            if (expectCompact || campaign is not null)
            {
                var check = Assert.Single(chat.LastBufferedMessages.SelectMany(message => message.Contents)
                    .OfType<FunctionResultContent>(), content => content.CallId == "failed-check-model");

                using var result = JsonDocument.Parse(Assert.IsType<string>(check.Result));

                chat.EnqueueStreamToolCall("read_tool_output", "check-console", new()
                {
                    ["handle"] = result.RootElement.GetProperty("output").GetProperty("handle").GetString(),
                    ["stream"] = "diagnostics",
                    ["offset"] = 0,
                });
            }

            chat.EnqueueStreamTokens("I inspected the compiler error.");
        };

        var settings = DefaultSettings() with { Providers = [DefaultProvider() with { ContextWindowLimit = 65_536 }] };

        var wizard = CreateWizard(chat, settings, mcp: tools,
            campaignRepository: campaign is null ? null : new FakeCampaignRepository(campaign), sanctumGuard: sanctum);

        var frames = await CollectStreamAsync(wizard, WorkspaceOutcomeRequest(_workspace.Root) with { CampaignId = campaign?.Id });

        if (campaign is not null)
        {
            var deniedRead = Assert.Single(frames,
                frame => frame is { Type: IntelligenceEventType.ToolResult, ToolCall.Name: "read_tool_output" });

            Assert.Contains(SanctumBlockedMessage, deniedRead.Data, StringComparison.Ordinal);
        }

        var failed = Assert.Single(frames, frame => frame is { Type: IntelligenceEventType.ToolResult, ToolCall.Name: "workspace_check" });

        Assert.Contains(consoleMarker, failed.Data, StringComparison.Ordinal);

        var output = Assert.IsType<TurnFailureOutput>(failed.FailureEvidence?.Output);

        var continuation = Assert.Single(chat.AllStreamingCalls[1].SelectMany(message => message.Contents)
            .OfType<FunctionResultContent>(), content => content.CallId == "failed-check-model");

        string modelText = Assert.IsType<string>(continuation.Result);

        string? diagnosticGuidance = chat.AllStreamingCalls[1].SelectMany(message => message.Contents)
            .OfType<TextContent>().Select(content => content.Text)
            .SingleOrDefault(text => text.StartsWith("Arcanum recovery guidance", StringComparison.Ordinal)
                && text.Contains(output.Handle, StringComparison.Ordinal));

        if (!expectCompact)
        {
            Assert.Contains(consoleMarker, modelText, StringComparison.Ordinal);

            if (scenario == "unparsed")
                Assert.Contains("Inspect the failed workspace_check using read_tool_output", diagnosticGuidance, StringComparison.Ordinal);
            else
                Assert.Null(diagnosticGuidance);

            return;
        }

        Assert.Contains("If the console output is needed", diagnosticGuidance, StringComparison.Ordinal);

        Assert.DoesNotContain(consoleMarker, modelText, StringComparison.Ordinal);

        using var modelResult = JsonDocument.Parse(modelText);

        Assert.Equal(1, modelResult.RootElement.GetProperty("exitCode").GetInt32());

        Assert.Equal("CS0029", modelResult.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString());

        Assert.Equal(output.Handle, modelResult.RootElement.GetProperty("output").GetProperty("handle").GetString());

        var readback = Assert.Single(frames,
            frame => frame is { Type: IntelligenceEventType.ToolResult, ToolCall.Name: "read_tool_output" });

        Assert.Contains(consoleMarker, readback.Data, StringComparison.Ordinal);
    }

    private sealed class CheckModelResultRuntime(string consoleMarker, bool readable, bool parsed) : IWorkspaceCheckRuntime
    {
        public WorkspaceCheckExecutionStatus GetStatus(string workspaceRoot) => new(true, false, "available");

        public bool CanReadRetainedOutput(string workspaceRoot) => readable;

        public Task<WorkspaceCheckToolResultEnvelope> RunAsync(WorkspaceCheckRuntimeRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new WorkspaceCheckToolResultEnvelope
            {
                Status = "failed",
                Code = "check_failed",
                ExitCode = 1,
                ProfileId = "dotnet-build",
                Diagnostics = parsed ? [new("Program.cs", 17, 2, "error", "CS0029", "Cannot convert string to int.")] : [],
                ErrorCount = parsed ? 1 : 0,
                TotalDiagnosticCount = parsed ? 1 : 0,
                StandardError = consoleMarker,
                StandardOutput = string.Join('\n', Enumerable.Repeat(consoleMarker, 1000)),
            });
    }
}
