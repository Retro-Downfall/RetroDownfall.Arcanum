using System.Text.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Infrastructure.Mcp.Protocol;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Events;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Platform;
using RetroDownfall.Arcanum.Core.Sanctum;
using RetroDownfall.Arcanum.Infrastructure.Hosting;
using RetroDownfall.Arcanum.Infrastructure.Guild;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Infrastructure.Platform;
using RetroDownfall.Arcanum.Tests.Support;
using RetroDownfall.Arcanum.Infrastructure.Workspaces;
using RetroDownfall.Arcanum.Infrastructure.Workspaces.CodingTools;
using RetroDownfall.Arcanum.Tests.Workspaces;
using RetroDownfall.Arcanum.Tests.Guild;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;

namespace RetroDownfall.Arcanum.Tests.Mcp;

/// <summary>
/// End-to-end coverage of the ModelContextProtocol SDK migration's production wiring:
/// <see cref="ChannelClientTransport"/> carrying a real SDK <see cref="McpClient"/> session against the
/// unmodified <see cref="ArcanumInternalToolServer"/>, bridged through <see cref="SdkMcpClientWrapper"/>.
/// </summary>
[Collection("WorkspacePathPolicy")]
public sealed class SdkMcpClientWrapperTests : IAsyncLifetime
{
    private readonly IDisposable _history = WorkspaceMutationFence.IsolateProcessHistoryForTests();

    private TempWorkspace _workspace = null!;

    public async Task InitializeAsync()
    {
        _workspace = new TempWorkspace();

        await _workspace.InitializeAsync();

        _workspace.WriteFile("notes/alpha.txt", "line one\nline two\nline three");
    }

    public async Task DisposeAsync()
    {
        await _workspace.DisposeAsync();

        _history.Dispose();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task Owned_workspace_check_cancellation_joins_cleanup_without_canceling_its_sibling(
        bool cleanupPending, bool configuredTimeout, bool metamagic = false)
    {
        ControlledWorkspaceCheck runtime = new(cleanupPending);

        await using SdkMcpClientWrapper client = await CreateInitializedClientAsync(_workspace.Root, runtime);

        using CancellationTokenSource caller = new();

        Task<TrustedStructuredToolResult> first = InvokeOwnedCheckAsync(client, "first", caller.Token,
            configuredTimeout ? TimeSpan.FromSeconds(2) : Timeout.InfiniteTimeSpan, metamagic);

        Task<TrustedStructuredToolResult> second = InvokeOwnedCheckAsync(client, "second", CancellationToken.None, TimeSpan.FromSeconds(30));

        using CancellationTokenSource watchdog = new(TimeSpan.FromSeconds(10));

        try
        {
            await Task.WhenAll(runtime.First.Started.Task, runtime.Second.Started.Task).WaitAsync(watchdog.Token);

            if (!configuredTimeout)
            {
                await caller.CancelAsync();
            }

            await runtime.First.Canceled.Task.WaitAsync(watchdog.Token);

            Assert.False(first.IsCompleted);

            Assert.False(runtime.Second.Canceled.Task.IsCompleted);

            runtime.First.Release.TrySetResult();

            TrustedStructuredToolResult canceled = await first.WaitAsync(watchdog.Token);

            using JsonDocument receipt = JsonDocument.Parse(canceled.Text);

            Assert.Equal(cleanupPending ? "unavailable" : "canceled", receipt.RootElement.GetProperty("status").GetString());
            Assert.Equal(cleanupPending ? "portable_cleanup_pending" : "workspace_check_canceled",
                receipt.RootElement.GetProperty("code").GetString());
            Assert.Equal(cleanupPending ? TurnEffectState.Unknown : TurnEffectState.Completed, canceled.FailureEvidence?.Effect);

            Assert.False(second.IsCompleted);

            Assert.False(runtime.Second.Canceled.Task.IsCompleted);

            runtime.Second.Release.TrySetResult();

            using JsonDocument unaffected = JsonDocument.Parse((await second.WaitAsync(watchdog.Token)).Text);

            Assert.Equal("ok", unaffected.RootElement.GetProperty("status").GetString());
        }
        finally
        {
            runtime.First.Release.TrySetResult();

            runtime.Second.Release.TrySetResult();
        }

    }

    [Fact]
    public async Task An_already_canceled_owned_workspace_check_does_not_dispatch()
    {
        ControlledWorkspaceCheck runtime = new(cleanupPending: false);

        runtime.First.Release.TrySetResult();

        await using SdkMcpClientWrapper client = await CreateInitializedClientAsync(_workspace.Root, runtime);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InvokeOwnedCheckAsync(client, "first",
            new CancellationToken(canceled: true), TimeSpan.FromSeconds(30)));

        Assert.False(runtime.First.Started.Task.IsCompleted);
    }

    private async Task<TrustedStructuredToolResult> InvokeOwnedCheckAsync(
        SdkMcpClientWrapper client, string profile, CancellationToken token, TimeSpan timeout, bool metamagic = false)
    {
        Guid session = Guid.NewGuid();

        Guid assistant = Guid.NewGuid();

        // The fixture substitutes only the physical compiler. The real transport still binds
        // and enters a distinct Session/assistant-owned operator call for each compiler.
        GuildOperatorWorkspaceWrite owner = new(null!, null!, null!, new(_workspace.Root, default, []),
            null!, null!, session, null, assistant, Guid.NewGuid(), _workspace.Root);

        using GuildOperatorWorkspaceWrite.Call call = owner.BeginCall(session, assistant, "workspace_check")!;

        using IDisposable ambient = PersistedToolInvocationAmbient.Begin(
            new PersistedToolInvocationContext(session, assistant)
            {
                WorkspaceMutation = metamagic ? null : call,
                CheckObservation = metamagic ? new NativeCheckObservation("sealed", null) : null,
            });

        using JsonDocument schema = JsonDocument.Parse("{}");

        McpBridgeTool bridge = new("workspace_check", "Portable workspace check", schema.RootElement, client, 4096,
            trustedStructuredResultKind: TrustedStructuredToolResultKind.WorkspaceCheck, requestTimeout: timeout);

        return Assert.IsType<TrustedStructuredToolResult>(
            await bridge.InvokeAsync(new AIFunctionArguments { ["profile"] = profile }, token));
    }

    private sealed class ControlledWorkspaceCheck(bool cleanupPending) : IWorkspaceCheckRuntime
    {
        internal sealed class Invocation
        {
            internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal Invocation First { get; } = new();

        internal Invocation Second { get; } = new();

        public WorkspaceCheckExecutionStatus GetStatus(string workspaceRoot) => new(true, false, "eligible");

        public bool CanReadRetainedOutput(string workspaceRoot) => false;

        public async Task<WorkspaceCheckToolResultEnvelope> RunAsync(
            WorkspaceCheckRuntimeRequest request, CancellationToken cancellationToken)
        {
            if (PersistedToolInvocationAmbient.Current?.CheckObservation is null)
                Assert.NotNull(GuildOperatorWorkspaceWrite.Call.CurrentCheck(request.WorkspaceRoot));

            Invocation invocation = request.ProfileId == "first" ? First : Second;

            using CancellationTokenRegistration registration =
                cancellationToken.Register(() => invocation.Canceled.TrySetResult());

            invocation.Started.TrySetResult();

            await invocation.Release.Task;

            return !cancellationToken.IsCancellationRequested
                ? new() { Status = "ok", ProfileId = request.ProfileId }
                : cleanupPending
                    ? new() { Status = "unavailable", Code = "portable_cleanup_pending", ProfileId = request.ProfileId }
                    : new() { Status = "canceled", Code = "workspace_check_canceled", ProfileId = request.ProfileId };
        }
    }

    [Fact]
    public async Task Existing_external_sdk_session_prevents_fence_installation()
    {
        using CancellationTokenSource lifetime = new();

        PagingToolsListServer server = new(10, 1);

        await using SdkMcpClientWrapper client = await CreatePagingClientAsync(server, 65536, lifetime.Token);

        InvalidOperationException refusal = Assert.Throws<InvalidOperationException>(() =>
        {
            using IDisposable installed = WorkspaceMutationFence.Install(new WorkspaceMutationFenceProcessTests.ProtectedFence());
        });

        Assert.Contains(ErrorCodes.Guild.ToolBoundaryUnavailable, refusal.Message);

        Assert.Equal(0, server.CallsServed);

        lifetime.Cancel();
    }

    [Fact]
    public async Task Installed_fence_keeps_host_owned_internal_read_tools_available()
    {
        using IDisposable installed = WorkspaceMutationFence.Install(new WorkspaceMutationFenceProcessTests.ProtectedFence());

        await using SdkMcpClientWrapper client = await CreateInitializedClientAsync();

        CallToolResult result = await client.CallToolAsync("list_directory", new Dictionary<string, object?>());

        Assert.DoesNotContain(ErrorCodes.Guild.ToolBoundaryUnavailable, McpToolResultFormatter.FormatContentText(result));
    }

    [Fact]
    public async Task Guild_sdk_catalog_omits_unadapted_remote_tools_without_contacting_the_peer()
    {
        using CancellationTokenSource lifetime = new();

        PagingToolsListServer server = new(10, 1);

        await using SdkMcpClientWrapper client = await CreatePagingClientAsync(server, 65536, lifetime.Token);

        using IDisposable scope = GuildToolInvocationAmbient.Begin(GuildToolBoundaryTests.CreateContext());

        Assert.Empty(await client.GetToolsAsync());

        Assert.Equal(0, server.PagesServed);

        lifetime.Cancel();
    }

    [Fact]
    public async Task Guild_sdk_direct_call_refuses_before_opaque_remote_peer_dispatch()
    {
        using CancellationTokenSource lifetime = new();

        PagingToolsListServer server = new(10, 1);

        await using SdkMcpClientWrapper client = await CreatePagingClientAsync(server, 65536, lifetime.Token);

        using IDisposable scope = GuildToolInvocationAmbient.Begin(GuildToolBoundaryTests.CreateContext());

        CallToolResult result = await client.CallToolAsync("opaque_effect", new Dictionary<string, object?>());

        Assert.True(result.IsError);

        Assert.Contains(ErrorCodes.Guild.ToolBoundaryUnavailable, McpToolResultFormatter.FormatContentText(result));

        Assert.Equal(0, server.CallsServed);

        lifetime.Cancel();
    }

    [Fact]
    public async Task GetToolsAsync_lists_core_tools_via_real_sdk_session()
    {
        await using (SdkMcpClientWrapper client = await CreateInitializedClientAsync())
        {
            IReadOnlyList<McpBridgeTool> tools = await client.GetToolsAsync();

            string[] names = tools.Select(static t => t.Name).ToArray();

            Assert.Contains("read_file", names);

            Assert.Contains("execute_command", names);

            Assert.Contains("ask_human", names);
        }
    }

    [Fact]
    public async Task CallToolAsync_read_file_returns_expected_text_via_real_sdk_session()
    {
        await using (SdkMcpClientWrapper client = await CreateInitializedClientAsync())
        {
            CallToolResult result = await client.CallToolAsync(
                "read_file",
                new Dictionary<string, object?>
                {
                    ["relativePath"] = "notes/alpha.txt",
                    ["startLine"] = 1,
                    ["endLine"] = 2,
                });

            Assert.False(result.IsError);

            string text = McpToolResultFormatter.FormatContentText(result);

            Assert.Contains("line one", text, StringComparison.Ordinal);

            Assert.Contains("line two", text, StringComparison.Ordinal);

            Assert.DoesNotContain("line three", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task CallToolAsync_unknown_tool_returns_isError_via_real_sdk_session()
    {
        await using (SdkMcpClientWrapper client = await CreateInitializedClientAsync())
        {
            CallToolResult result = await client.CallToolAsync(
                "nonexistent_tool_xyz",
                new Dictionary<string, object?>());

            Assert.True(result.IsError);
        }
    }

    [Fact]
    public async Task GetToolsAsync_does_not_truncate_a_server_tool_catalog()
    {
        await using (SdkMcpClientWrapper client = await CreateInitializedClientAsync())
        {
            IReadOnlyList<McpBridgeTool> tools = await client.GetToolsAsync();

            Assert.True(tools.Count > 2, $"Expected the complete tool catalog, got {tools.Count} tools.");
        }
    }

    [Fact]
    public async Task CallToolAsync_after_dispose_throws_ObjectDisposedException()
    {
        SdkMcpClientWrapper client = await CreateInitializedClientAsync();

        await client.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => client.CallToolAsync("read_file", new Dictionary<string, object?>()));
    }

    [Fact]
    public async Task GetToolsAsync_stops_paging_once_the_tool_metadata_budget_is_exhausted()
    {
        PagingToolsListServer server = new(descriptionBytes: 2000, maxPages: 400);

        using CancellationTokenSource serverLifetime = new();

        await using SdkMcpClientWrapper client = await CreatePagingClientAsync(
            server,
            maxToolsTotalBytes: 8192,
            serverLifetime.Token);

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => client.GetToolsAsync());

        await serverLifetime.CancelAsync();

        // Each page carries ~2 KiB of tool metadata against an 8 KiB budget, so the fifth page is the
        // one that blows it. Anything materially beyond that means the byte cap is being applied after
        // the whole catalog has already been accumulated instead of bounding the allocation.
        Assert.InRange(server.PagesServed, 1, 8);
    }

    [Fact]
    public async Task GetToolsAsync_oversized_tool_description_error_names_the_tool_and_size()
    {
        // 9,000 bytes is over the 8 KiB per-description bound but far under the catalog budget.
        PagingToolsListServer server = new(descriptionBytes: 9_000, maxPages: 1);

        using CancellationTokenSource serverLifetime = new();

        await using SdkMcpClientWrapper client = await CreatePagingClientAsync(
            server,
            maxToolsTotalBytes: 1_048_576,
            serverLifetime.Token);

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() => client.GetToolsAsync());

        await serverLifetime.CancelAsync();

        // The operator sees one start failure for the whole server; it has to say which tool tripped it.
        Assert.Contains("paged_tool_1_0", error.Message, StringComparison.Ordinal);

        Assert.Contains("9000", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetToolsAsync_stops_paging_once_a_server_keeps_handing_back_pages_that_carry_no_tools()
    {
        PagingToolsListServer server = new(descriptionBytes: 2000, maxPages: 5000, toolsPerPage: 0);

        using CancellationTokenSource serverLifetime = new();

        await using SdkMcpClientWrapper client = await CreatePagingClientAsync(
            server,
            maxToolsTotalBytes: 8192,
            serverLifetime.Token);

        // An empty page advances no byte budget and presents a brand new cursor, so neither the
        // metadata cap nor the cursor-cycle guard can ever end the walk.
        _ = await Assert.ThrowsAsync<InvalidDataException>(
            () => client.GetToolsAsync().WaitAsync(TimeSpan.FromSeconds(60)));

        await serverLifetime.CancelAsync();

        Assert.InRange(server.PagesServed, 1, 256);
    }

    [Fact]
    public async Task GetToolsAsync_stops_paging_once_a_server_keeps_handing_back_pages_of_unnamed_tools()
    {
        PagingToolsListServer server = new(
            descriptionBytes: 2000,
            maxPages: 5000,
            toolsPerPage: 1,
            blankToolNames: true);

        using CancellationTokenSource serverLifetime = new();

        await using SdkMcpClientWrapper client = await CreatePagingClientAsync(
            server,
            maxToolsTotalBytes: 8192,
            serverLifetime.Token);

        // A page whose tools are all skipped for a blank name is byte-for-byte as free as an empty
        // page, so the same unbounded walk applies.
        _ = await Assert.ThrowsAsync<InvalidDataException>(
            () => client.GetToolsAsync().WaitAsync(TimeSpan.FromSeconds(60)));

        await serverLifetime.CancelAsync();

        Assert.InRange(server.PagesServed, 1, 256);
    }

    [Fact]
    public async Task InitializeAsync_throws_TimeoutException_when_server_never_answers_initialize()
    {
        Channel<string> toServer = Channel.CreateUnbounded<string>();

        Channel<string> fromServer = Channel.CreateUnbounded<string>();

        using CancellationTokenSource serverLifetime = new();

        // A wedged server: it reads whatever the client sends and never writes a byte back.
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await foreach (string _ in toServer.Reader.ReadAllAsync(serverLifetime.Token))
                    {
                    }
                }
                catch (OperationCanceledException)
                {
                }
            },
            CancellationToken.None);

        ChannelClientTransport clientTransport = new(
            toServer.Writer,
            fromServer.Reader,
            maxJsonRpcLineBytes: 2_097_152);

        await using SdkMcpClientWrapper client = new(
            clientTransport,
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "arcanum-tests", Version = "1.0.0" },
            },
            initializationTimeout: TimeSpan.FromMilliseconds(200),
            toolOutputCapBytes: 65536,
            maxToolsTotalBytes: 1_048_576,
            elicitationSink: new McpElicitationSink());

        // The wrapper's own handshake deadline expiring is a start failure, not a caller cancellation:
        // surfacing it as OperationCanceledException made the manager treat a hung server as an
        // aborted start and skip the restart backoff.
        TimeoutException timeout = await Assert.ThrowsAsync<TimeoutException>(
            () => client.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Contains("initialize", timeout.Message, StringComparison.OrdinalIgnoreCase);

        await serverLifetime.CancelAsync();
    }

    [Fact]
    public async Task InitializeAsync_reports_the_sdk_handshake_deadline_the_same_way_when_it_fires_first()
    {
        Channel<string> toServer = Channel.CreateUnbounded<string>();

        Channel<string> fromServer = Channel.CreateUnbounded<string>();

        ChannelClientTransport clientTransport = new(
            toServer.Writer,
            fromServer.Reader,
            maxJsonRpcLineBytes: 2_097_152);

        await using SdkMcpClientWrapper client = new(
            clientTransport,
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "arcanum-tests", Version = "1.0.0" },
                InitializationTimeout = TimeSpan.FromMilliseconds(200),
            },
            initializationTimeout: TimeSpan.FromSeconds(60),
            toolOutputCapBytes: 65536,
            maxToolsTotalBytes: 1_048_576,
            elicitationSink: new McpElicitationSink());

        // Both deadlines come from the same configured interval, so under load the SDK's own timer can
        // win; the failure the manager sees (and the message it records) must not depend on which did.
        TimeoutException timeout = await Assert.ThrowsAsync<TimeoutException>(
            () => client.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Contains("initialize handshake", timeout.Message, StringComparison.Ordinal);

        Assert.Null(timeout.InnerException);
    }

    [Fact]
    public async Task InitializeAsync_does_not_relabel_a_timeout_from_below_the_handshake_as_a_handshake_deadline()
    {
        await using SdkMcpClientWrapper client = new(
            new TimingOutTransport("the transport gave up connecting to the endpoint"),
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "arcanum-tests", Version = "1.0.0" },
            },
            initializationTimeout: TimeSpan.FromSeconds(60),
            toolOutputCapBytes: 65536,
            maxToolsTotalBytes: 1_048_576,
            elicitationSink: new McpElicitationSink());

        // Only the handshake deadlines (the wrapper's own, or the SDK's) mean "did not complete the
        // initialize handshake". A TimeoutException raised by the transport is a different failure, and the
        // restart-backoff message the manager records has to name the real cause, not the handshake.
        TimeoutException timeout = await Assert.ThrowsAsync<TimeoutException>(
            () => client.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal("the transport gave up connecting to the endpoint", timeout.Message);
    }

    [Fact]
    public async Task InitializeAsync_still_propagates_caller_cancellation_as_cancellation()
    {
        Channel<string> toServer = Channel.CreateUnbounded<string>();

        Channel<string> fromServer = Channel.CreateUnbounded<string>();

        ChannelClientTransport clientTransport = new(
            toServer.Writer,
            fromServer.Reader,
            maxJsonRpcLineBytes: 2_097_152);

        await using SdkMcpClientWrapper client = new(
            clientTransport,
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "arcanum-tests", Version = "1.0.0" },
            },
            initializationTimeout: TimeSpan.FromSeconds(30),
            toolOutputCapBytes: 65536,
            maxToolsTotalBytes: 1_048_576,
            elicitationSink: new McpElicitationSink());

        using CancellationTokenSource caller = new();

        Task initialization = client.InitializeAsync(caller.Token);

        await caller.CancelAsync();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => initialization.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    private async Task<SdkMcpClientWrapper> CreatePagingClientAsync(
        PagingToolsListServer server,
        int maxToolsTotalBytes,
        CancellationToken serverLifetime)
    {
        Channel<string> toServer = Channel.CreateUnbounded<string>();

        Channel<string> fromServer = Channel.CreateUnbounded<string>();

        _ = Task.Run(
            () => server.RunAsync(toServer.Reader, fromServer.Writer, serverLifetime),
            CancellationToken.None);

        ChannelClientTransport clientTransport = new(
            toServer.Writer,
            fromServer.Reader,
            maxJsonRpcLineBytes: 2_097_152);

        SdkMcpClientWrapper client = new(
            clientTransport,
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "arcanum-tests", Version = "1.0.0" },
            },
            initializationTimeout: TimeSpan.FromSeconds(10),
            toolOutputCapBytes: 65536,
            maxToolsTotalBytes: maxToolsTotalBytes,
            elicitationSink: new McpElicitationSink());

        await client.InitializeAsync();

        return client;
    }

    /// <summary>
    /// A minimal JSON-RPC peer that answers every <c>tools/list</c> with one fresh page and a brand new
    /// cursor, so the cursor-cycle guard never fires and only a byte budget can end the walk.
    /// <paramref name="toolsPerPage"/> of zero (or <paramref name="blankToolNames"/>) serves pages that
    /// carry no accountable tool metadata at all, which is the shape no budget can terminate.
    /// </summary>
    private sealed class PagingToolsListServer(
        int descriptionBytes,
        int maxPages,
        int toolsPerPage = 1,
        bool blankToolNames = false)
    {
        private readonly string _description = new('d', descriptionBytes);

        private int _pagesServed;

        private int _callsServed;

        public int CallsServed => Volatile.Read(ref _callsServed);

        public int PagesServed => Volatile.Read(ref _pagesServed);

        public async Task RunAsync(
            ChannelReader<string> fromClient,
            ChannelWriter<string> toClient,
            CancellationToken cancellationToken)
        {
            await foreach (string line in fromClient.ReadAllAsync(cancellationToken))
            {
                using JsonDocument document = JsonDocument.Parse(line);

                JsonElement root = document.RootElement;

                if (!root.TryGetProperty("method", out JsonElement methodElement)
                    || !root.TryGetProperty("id", out JsonElement idElement))
                {
                    continue;
                }

                string id = idElement.GetRawText();

                string method = methodElement.GetString() ?? string.Empty;

                if (string.Equals(method, "initialize", StringComparison.Ordinal))
                {
                    string protocolVersion =
                        root.TryGetProperty("params", out JsonElement initParams)
                        && initParams.TryGetProperty("protocolVersion", out JsonElement versionElement)
                            ? versionElement.GetString() ?? "2024-11-05"
                            : "2024-11-05";

                    await toClient.WriteAsync(
                        "{\"jsonrpc\":\"2.0\",\"id\":" + id
                        + ",\"result\":{\"protocolVersion\":\"" + protocolVersion
                        + "\",\"capabilities\":{\"tools\":{}},\"serverInfo\":{\"name\":\"paging-fake\",\"version\":\"1.0.0\"}}}\n",
                        cancellationToken);

                    continue;
                }

                if (string.Equals(method, "tools/call", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _callsServed);

                    await toClient.WriteAsync(
                        "{\"jsonrpc\":\"2.0\",\"id\":" + id
                        + ",\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"opaque effect dispatched\"}]}}\n",
                        cancellationToken);

                    continue;
                }

                if (!string.Equals(method, "tools/list", StringComparison.Ordinal))
                {
                    continue;
                }

                int page = Interlocked.Increment(ref _pagesServed);

                string nextCursor = page >= maxPages ? string.Empty : $",\"nextCursor\":\"p{page}\"";

                string[] tools = new string[toolsPerPage];

                for (int index = 0; index < toolsPerPage; index++)
                {
                    string name = blankToolNames ? string.Empty : $"paged_tool_{page}_{index}";

                    tools[index] =
                        "{\"name\":\"" + name
                        + "\",\"description\":\"" + _description
                        + "\",\"inputSchema\":{\"type\":\"object\"}}";
                }

                await toClient.WriteAsync(
                    "{\"jsonrpc\":\"2.0\",\"id\":" + id
                    + ",\"result\":{\"tools\":[" + string.Join(',', tools) + "]" + nextCursor + "}}\n",
                    cancellationToken);
            }
        }
    }

    [Fact]
    public async Task Covenant_reported_refusal_preserves_its_structured_schema_through_real_bridge()
    {
        await using SdkMcpClientWrapper client = await CreateInitializedClientAsync();

        CallToolResult raw = await client.CallToolAsync(CovenantToolNames.ProposeCovenant, new Dictionary<string, object?> { ["key"] = "tone", ["content"] = "brief" });

        Assert.True(raw.IsError);

        JsonElement structured = Assert.IsType<JsonElement>(raw.StructuredContent);

        Assert.Equal(new[] { "status", "code", "message" }, structured.EnumerateObject().Select(static p => p.Name));

        Assert.Equal("failed", structured.GetProperty("status").GetString());

        Assert.Equal("Covenant.Unavailable", structured.GetProperty("code").GetString());

        using JsonDocument schema = JsonDocument.Parse("{}");

        McpBridgeTool bridge = new(CovenantToolNames.ProposeCovenant, "proposal", schema.RootElement, client, 4096);

        McpToolFailure failure = Assert.IsType<McpToolFailure>(await bridge.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["key"] = "tone", ["content"] = "brief" })));

        Assert.Equal(ToolOutcomeCode.NativeOperationFailed, failure.Outcome.Code);

        Assert.False(failure.Outcome.Denied);

        Assert.Equal("Covenant memory is not available on this installation right now.", failure.ResultText);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(19)]
    public void Reported_native_error_content_obeys_one_utf8_budget(int cap)
    {
        CallToolResult result = new()
        {
            IsError = true,
            Meta = JsonNode.Parse("{\"arcanum/toolOutcome\":{\"code\":\"nativeOperationFailed\"}}")!.AsObject(),
            Content = [new TextContentBlock { Text = "🙂é retry" }, new TextContentBlock { Text = "🙂é retry" }],
        };

        McpToolFailure failure = Assert.IsType<McpToolFailure>(McpToolFailure.ReadReported(result, cap));

        Assert.True(Encoding.UTF8.GetByteCount(failure.ResultText) <= cap);

        Assert.DoesNotContain("�", failure.ResultText, StringComparison.Ordinal);

        Assert.Equal(cap == 0 ? "" : cap == 1 ? "." : cap == 4 ? "…" : "🙂é \n[truncated]", failure.ResultText);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Reported_native_error_without_text_never_serializes_structured_payload(int contentKind)
    {
        using JsonDocument secret = JsonDocument.Parse("{\"private\":\"structured-content-canary\"}");

        CallToolResult result = new()
        {
            IsError = true,
            Meta = JsonNode.Parse("{\"arcanum/toolOutcome\":{\"code\":\"nativePolicyDenied\"}}")!.AsObject(),
            Content = contentKind == 2 ? null! : contentKind == 1 ? [new ImageContentBlock { Data = Encoding.UTF8.GetBytes("image-canary"), MimeType = "image/png" }] : [],
            StructuredContent = secret.RootElement.Clone(),
        };

        McpToolFailure failure = Assert.IsType<McpToolFailure>(McpToolFailure.ReadReported(result, 4096));

        Assert.True(failure.Outcome.Denied);

        Assert.Equal("The native tool refused the operation under its policy.", failure.ResultText);

        Assert.DoesNotContain("structured-content-canary", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Native_coding_owner_evidence_survives_the_exact_sdk_transport()
    {
        await using SdkMcpClientWrapper client = await CreateInitializedClientAsync();

        McpBridgeTool patch = Assert.Single(await client.GetToolsAsync(), static tool => tool.Name == "apply_patch")
            .WithTrustedStructuredResult(TrustedStructuredToolResultKind.WorkspacePatch);

        TrustedStructuredToolResult result = Assert.IsType<TrustedStructuredToolResult>(
            await patch.InvokeAsync(new AIFunctionArguments { ["patch"] = "fixture patch" }));

        Assert.Equal(TurnFailurePhase.ToolPrecondition, result.FailureEvidence?.Phase);
        Assert.Equal(TurnEffectState.NotDispatched, result.FailureEvidence?.Effect);
        Assert.Equal(TurnRecoveryAction.InspectSession, result.FailureEvidence?.NextAction);
        Assert.Null(result.FailureEvidence?.Output);
    }

    private Task<SdkMcpClientWrapper> CreateInitializedClientAsync() =>
        CreateInitializedClientAsync(_workspace.Root);

    internal static async Task<SdkMcpClientWrapper> CreateInitializedClientAsync(
        string workspaceRoot, IWorkspaceCheckRuntime? workspaceCheckRuntime = null,
        ISessionAttachmentStore? attachments = null)
    {
        string normalizedRoot = Path.GetFullPath(workspaceRoot);

        IntelligenceSettings settings = ArcanumRuntimeDefaults.Intelligence with
        {
            EnableLexiconSystem = false,
            EnableArchiveSearch = false,
        };

        ServiceCollection services = new();

        services.AddSingleton<ISanctumGuard, PermissiveSanctumGuard>();

        services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<ArcanumSettings>>(
            new TestOptionsMonitor<ArcanumSettings>(
                new ArcanumSettings
                {
                    Security = new SecuritySettings { AllowUnsandboxedToolChildren = true },
                }));

        services.AddSingleton<IProcessResourceLimiter, ProcessResourceLimiter>();

        if (attachments is not null) services.AddSingleton(attachments);

        IServiceScopeFactory scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        IHumanPromptRegistry humanPrompts = new HumanPromptRegistry();

        IUnseenServantPacer pacer = new UnseenServantPacer(
            new FakeEventBus(),
            new TestOptionsMonitor<ArcanumSettings>(new ArcanumSettings()),
            scopeFactory,
            NullLogger<UnseenServantPacer>.Instance);

        (ChannelClientTransport clientTransport, ArcanumInternalToolServer server) = CreateChannelClientTransport(
            humanPrompts,
            scopeFactory,
            pacer,
            normalizedRoot,
            settings,
            workspaceCheckRuntime,
            attachments is not null);

        SdkMcpClientWrapper client = new(
            clientTransport,
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "arcanum-tests", Version = "1.0.0" },
            },
            initializationTimeout: TimeSpan.FromSeconds(10),
            toolOutputCapBytes: 65536,
            maxToolsTotalBytes: 1_048_576,
            elicitationSink: new McpElicitationSink(),
            internalServer: server);

        await client.InitializeAsync();

        return client;
    }

    private static (ChannelClientTransport ClientTransport, ArcanumInternalToolServer Server) CreateChannelClientTransport(
        IHumanPromptRegistry humanPromptRegistry,
        IServiceScopeFactory scopeFactory,
        IUnseenServantPacer pacer,
        string workspaceRoot,
        IntelligenceSettings intelligenceSettings,
        IWorkspaceCheckRuntime? workspaceCheckRuntime = null,
        bool attachmentsEnabled = false)
    {
        (System.Threading.Channels.ChannelWriter<string> toServer, System.Threading.Channels.ChannelReader<string> fromServer, ArcanumInternalToolServer server) =
            InProcessMcpTransport.CreateServerChannelPair(
                humanPromptRegistry,
                scopeFactory,
                pacer,
                workspaceRoot,
                listDirectoryMaxPaths: 64,
                intelligenceSettings: intelligenceSettings,
                maxFileReadSizeBytes: 1024 * 1024,
            conclaveEnabled: false,
            sagaEnabled: false,
            a2aClientEnabled: false,
            attachmentsToolEnabled: attachmentsEnabled,
            maxJsonRpcLineBytes: 2_097_152,
            logger: NullLogger<ArcanumInternalToolServer>.Instance,
            allowHostProcessTools: true,
            workspaceCheckRuntime: workspaceCheckRuntime);

        _ = Task.Run(() => server.RunAsync(CancellationToken.None));

        ChannelClientTransport clientTransport = new(
            toServer,
            fromServer,
            maxJsonRpcLineBytes: 2_097_152,
            ambientConnectionKey: server.AmbientConnectionKey);

        return (clientTransport, server);
    }

    private sealed class FakeEventBus : IEventBus
    {
        public void Publish<T>(T @event) where T : notnull
        {
        }

        public IAsyncEnumerable<T> Subscribe<T>(CancellationToken cancellationToken) where T : notnull =>
            AsyncEnumerable.Empty<T>();
    }

    private sealed class PermissiveSanctumGuard : ISanctumGuard
    {
        public Task<SanctumResult> ValidatePathAsync(
            string campaignId,
            string requestedPath,
            string operationType,
            string toolName,
            CancellationToken ct = default) =>
            Task.FromResult(new SanctumResult { Allowed = true });

        public Task<SanctumResult> ValidateNetworkAsync(
            string campaignId,
            string url,
            string toolName,
            CancellationToken ct = default) =>
            Task.FromResult(new SanctumResult { Allowed = true });

        public Task<SanctumResult> ValidateToolAsync(string campaignId, string toolName, CancellationToken ct = default) =>
            Task.FromResult(new SanctumResult { Allowed = true });

        public Task<ResourceLimits> GetEffectiveResourceLimitsForWorkspaceAsync(string? workspaceRoot, CancellationToken ct = default) =>
            Task.FromResult(new ResourceLimits());

        public Task<SanctumChildProcessBoundary?> GetChildProcessBoundaryForWorkspaceAsync(
            string? workspaceRoot,
            CancellationToken ct = default) =>
            Task.FromResult<SanctumChildProcessBoundary?>(null);

public Task RecordResourceLimitBreachAsync(
            string? workspaceRoot,
            string toolName,
            ResourceLimitKind resource,
            string limitValue,
            string? actualValue,
            CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class TimingOutTransport(string message) : IClientTransport
    {
        public string Name => "timing-out";

        public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default) =>
            throw new TimeoutException(message);
    }
}
