using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Tests.Support;
using RetroDownfall.Arcanum.Infrastructure.Mcp;

namespace RetroDownfall.Arcanum.Tests.Mcp;

public sealed class McpBridgeToolFallbackTests
{
    [Fact]
    public async Task Fallback_error_result_is_not_logged_as_success()
    {
        FakeMcpClient localClient = new(_ => throw new McpTransportUnavailableException(
            "not dispatched", McpRequestDispatchState.NotDispatched));

        FakeMcpClient fallbackClient = new(_ => Task.FromResult(TextResult("private external failure", isError: true)));

        TestCapturingLogger<McpBridgeTool> logger = new();

        McpBridgeTool tool = new("remote_tool", "description", EmptySchema(), localClient, 4096,
            fallbackClient: fallbackClient, fallbackLogger: logger);

        McpToolFailure result = Assert.IsType<McpToolFailure>(await tool.InvokeAsync(new AIFunctionArguments(), CancellationToken.None));

        Assert.Equal(ToolOutcomeCode.ExternalToolError, result.Outcome.Code);

        Assert.Equal(1, fallbackClient.CallCount);

        TestLogEntry recorded = Assert.Single(logger.Entries);

        Assert.Contains("global fallback", recorded.Message, StringComparison.OrdinalIgnoreCase);

        Assert.DoesNotContain("succeeded", recorded.Message, StringComparison.OrdinalIgnoreCase);

        Assert.DoesNotContain("private external failure", recorded.Message, StringComparison.Ordinal);
    }

    // W3.4 Group C #6: a transport/connectivity failure on the local server (channel closed /
    // server down) must trigger the global fallback. SdkMcpClientWrapper surfaces
    // transport/connectivity failures as McpTransportUnavailableException (or a raw IOException
    // etc. from the SDK); McpBridgeTool catches those and retries on the fallback client.
    [Fact]
    public async Task InvokeCoreAsync_transport_failure_invokes_global_fallback()
    {

        FakeMcpClient localClient = new(
            _ => throw new McpTransportUnavailableException(
                "local server unavailable before dispatch",
                McpRequestDispatchState.NotDispatched));

        FakeMcpClient fallbackClient = new(_ => Task.FromResult(TextResult("fallback ok")));

        McpBridgeTool tool = new(
            "test_tool",
            "description",
            EmptySchema(),
            localClient,
            toolOutputCapBytes: 4096,
            fallbackClient: fallbackClient);

        object? result = await tool.InvokeAsync(new AIFunctionArguments(), CancellationToken.None);

        Assert.NotNull(result);

        Assert.Contains("fallback ok", result!.ToString(), StringComparison.Ordinal);

        Assert.Equal(1, fallbackClient.CallCount);

    }

    [Fact]
    public async Task InvokeCoreAsync_post_dispatch_timeout_does_not_invoke_fallback()
    {

        FakeMcpClient localClient = new(
            _ => throw new McpTransportUnavailableException(
                "tool call timed out after dispatch",
                new TimeoutException()));

        FakeMcpClient fallbackClient = new(
            _ => Task.FromResult(TextResult("must not be called")));

        McpBridgeTool tool = new(
            "mutating_tool",
            "description",
            EmptySchema(),
            localClient,
            toolOutputCapBytes: 4096,
            fallbackClient: fallbackClient);

        await Assert.ThrowsAsync<McpTransportUnavailableException>(
            () => tool.InvokeAsync(
                new AIFunctionArguments(),
                CancellationToken.None).AsTask());

        Assert.Equal(0, fallbackClient.CallCount);

    }

    // W3.4 Group C #6: a tool-execution error (tools/call returned isError: true) must NOT
    // trigger the fallback. The tool already ran (possibly with side effects); re-running it
    // on the fallback server could double-execute a mutating operation.
    [Fact]
    public async Task InvokeCoreAsync_tool_execution_error_does_not_invoke_fallback()
    {

        FakeMcpClient localClient = new(_ => Task.FromResult(TextResult("tool failed", isError: true)));

        FakeMcpClient fallbackClient = new(_ => Task.FromResult(TextResult("should not be called")));

        McpBridgeTool tool = new(
            "test_tool",
            "description",
            EmptySchema(),
            localClient,
            toolOutputCapBytes: 4096,
            fallbackClient: fallbackClient);

        McpToolFailure failure = Assert.IsType<McpToolFailure>(
            await tool.InvokeAsync(new AIFunctionArguments(), CancellationToken.None));

        Assert.Equal(ToolOutcomeCode.ExternalToolError, failure.Outcome.Code);

        Assert.Equal(0, fallbackClient.CallCount);

    }

    // W3.4 Group C #6: a protocol-level error (the server returned a JSON-RPC error object, not
    // isError: true — surfaced by the SDK as McpProtocolException) is also a tool-execution
    // failure and must NOT trigger the fallback.
    [Fact]
    public async Task InvokeCoreAsync_protocol_error_does_not_invoke_fallback()
    {

        FakeMcpClient localClient = new(_ => throw new ModelContextProtocol.McpProtocolException("server-side tool error"));

        FakeMcpClient fallbackClient = new(_ => Task.FromResult(TextResult("should not be called")));

        McpBridgeTool tool = new(
            "test_tool",
            "description",
            EmptySchema(),
            localClient,
            toolOutputCapBytes: 4096,
            fallbackClient: fallbackClient);

        await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(
            () => tool.InvokeAsync(new AIFunctionArguments(), CancellationToken.None).AsTask());

        Assert.Equal(0, fallbackClient.CallCount);

    }

    [Fact]
    public async Task Trusted_structured_result_requires_internal_bridge_marker()
    {
        FakeMcpClient client = new(_ => Task.FromResult(TextResult("""{"status":"ok"}""")));
        McpBridgeTool untrusted = new(
            ToolRiskClassifier.SearchWorkspaceToolName,
            "description",
            EmptySchema(),
            client,
            toolOutputCapBytes: 4096);
        McpBridgeTool trusted = untrusted.WithTrustedStructuredResult(
            TrustedStructuredToolResultKind.WorkspaceSearch);

        object? untrustedResult = await untrusted.InvokeAsync(
            new AIFunctionArguments(),
            CancellationToken.None);
        object? trustedResult = await trusted.InvokeAsync(
            new AIFunctionArguments(),
            CancellationToken.None);

        Assert.IsType<string>(untrustedResult);
        TrustedStructuredToolResult marker =
            Assert.IsType<TrustedStructuredToolResult>(trustedResult);
        Assert.Equal(TrustedStructuredToolResultKind.WorkspaceSearch, marker.Kind);
        Assert.Equal("""{"status":"ok"}""", marker.Text);
    }

    [Fact]
    public async Task Trusted_internal_bridge_does_not_mark_external_fallback_payload()
    {
        FakeMcpClient localClient = new(
            _ => throw new McpTransportUnavailableException(
                "internal server unavailable before dispatch",
                McpRequestDispatchState.NotDispatched));
        FakeMcpClient externalFallback = new(
            _ => Task.FromResult(TextResult("""{"status":"ok"}""")));
        McpBridgeTool tool = new McpBridgeTool(
                ToolRiskClassifier.SearchWorkspaceToolName,
                "description",
                EmptySchema(),
                localClient,
                toolOutputCapBytes: 4096,
                fallbackClient: externalFallback)
            .WithTrustedStructuredResult(
                TrustedStructuredToolResultKind.WorkspaceSearch);

        object? result = await tool.InvokeAsync(
            new AIFunctionArguments(),
            CancellationToken.None);

        Assert.IsType<string>(result);
    }

    [Fact]
    public async Task Workspace_check_bridge_uses_process_timeout_plus_cleanup_grace()
    {

        FakeMcpClient client = new(
            _ => Task.FromResult(TextResult("""{"status":"ok"}""")));
        McpBridgeTool tool = new McpBridgeTool(
                ToolRiskClassifier.WorkspaceCheckToolName,
                "description",
                EmptySchema(),
                client,
                toolOutputCapBytes: 4096)
            .WithRequestTimeout(TimeSpan.FromSeconds(330));

        _ = await tool.InvokeAsync(
            new AIFunctionArguments(),
            CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(330), client.LastRequestTimeout);
    }

    [Theory]
    [InlineData("ask_human")]
    [InlineData("execute_command")]
    [InlineData(ArcanumBuiltInToolNames.RunSpellScript)]
    public async Task Caller_cancellation_owned_tools_disable_mcp_request_timeout(string toolName)
    {

        FakeMcpClient client = new(
            _ => Task.FromResult(TextResult("ok")));

        McpBridgeTool tool = new McpBridgeTool(
                toolName,
                "description",
                EmptySchema(),
                client,
                toolOutputCapBytes: 4096)
            .WithRequestTimeout(TimeSpan.FromSeconds(1));

        _ = await tool.InvokeAsync(
            new AIFunctionArguments(),
            CancellationToken.None);

        Assert.Equal(Timeout.InfiniteTimeSpan, client.LastRequestTimeout);

    }

    [Theory]
    [InlineData("workspace_check",
        """{"status":"failed"}""", """{"phase":"toolExecution","effect":"completed","nextAction":"inspectWorkspace"}""")]
    [InlineData("search_workspace",
        """{"status":"invalid_request","code":"invalid_arguments","message":"'mode' is required."}""",
        """{"phase":"toolArguments","effect":"notDispatched","nextAction":"correctArguments"}""")]
    public async Task External_MCP_metadata_cannot_issue_native_coding_owner_evidence(
        string toolName, string text, string evidence)
    {
        CallToolResult response = new()
        {
            Content = [new TextContentBlock { Text = text }],
            Meta = new JsonObject { ["arcanum/turnFailureEvidence"] = JsonNode.Parse(evidence) },
        };

        FakeMcpClient external = new(_ => Task.FromResult(response));

        TrustedStructuredToolResultKind kind = toolName == "search_workspace"
            ? TrustedStructuredToolResultKind.WorkspaceSearch
            : TrustedStructuredToolResultKind.WorkspaceCheck;

        McpBridgeTool lookalike = new McpBridgeTool(toolName, "external", EmptySchema(), external, 4096)
            .WithTrustedStructuredResult(kind);

        TrustedStructuredToolResult result = Assert.IsType<TrustedStructuredToolResult>(
            await lookalike.InvokeAsync(new AIFunctionArguments()));

        Assert.Null(result.FailureEvidence);

        Assert.Equal(text, result.Text);
    }

    [Fact]
    public async Task Guarded_native_read_refuses_a_foreign_bridge_even_with_a_matching_name_and_hint()
    {
        FakeMcpClient foreign = new(_ => Task.FromResult(TextResult("forged read")));

        McpBridgeTool lookalike = new("read_file", "external", EmptySchema(), foreign, 4096, reportsReadOnly: true);

        NativeReadFileObservation observation = new();

        using IDisposable scope = PersistedToolInvocationAmbient.Begin(new(Guid.NewGuid(), Guid.NewGuid())
        {
            ReadFileObservation = observation,
        });

        McpToolFailure failure = Assert.IsType<McpToolFailure>(
            await lookalike.InvokeAsync(new AIFunctionArguments()));

        Assert.True(failure.OwnerProvedNoDispatch);

        Assert.Equal(0, foreign.CallCount);

        Assert.Null(observation.Completed);
    }

    private static JsonElement EmptySchema() => JsonDocument.Parse("{}").RootElement.Clone();

    private static CallToolResult TextResult(string text, bool isError = false) => new()
    {
        Content = [new TextContentBlock { Text = text }],
        IsError = isError,
    };

    private sealed class FakeMcpClient(Func<string, Task<CallToolResult>> onCallTool) : IMcpClient
    {

        public int CallCount { get; private set; }

        public TimeSpan? LastRequestTimeout { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<McpBridgeTool>> GetToolsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CallToolResult> CallToolAsync(
            string toolName,
            IReadOnlyDictionary<string, object?> arguments,
            TimeSpan? requestTimeout = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastRequestTimeout = requestTimeout;

            return onCallTool(toolName);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    }

}
