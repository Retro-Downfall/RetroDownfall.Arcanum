using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Mcp;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Infrastructure.Workspaces;
using RetroDownfall.Arcanum.Tests.Support;
using RetroDownfall.Arcanum.Tests.Workspaces;
using Result = RetroDownfall.Arcanum.Core.Primitives.Result;

namespace RetroDownfall.Arcanum.Tests.Mcp;

[Collection("WorkspacePathPolicy")]
public sealed class GuildHttpsMcpTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Public_https_works_before_and_after_fence_installation(bool installBeforeConnect)
    {
        using IDisposable history = WorkspaceMutationFence.IsolateProcessHistoryForTests();

        using IDisposable? initialFence = installBeforeConnect
            ? WorkspaceMutationFence.Install(new WorkspaceMutationFenceProcessTests.ProtectedFence()) : null;

        using ScriptedHttp primary = new();

        await using McpConnectionManager manager = McpConnectionManagerHarness.Create(httpHandler: primary);

        Result start = await StartAsync(manager, "https://93.184.216.34/mcp");

        Assert.True(start.IsSuccess, start.IsFailure ? start.Error.Message : null);

        AIFunction tool = Assert.IsType<McpBridgeTool>(await manager.GetToolAsync("remote", "inspect", workingDirectory: null));

        object? result = await tool.InvokeAsync(new AIFunctionArguments());

        Assert.Equal("remote tool result", result);

        using IDisposable? laterFence = installBeforeConnect
            ? null : WorkspaceMutationFence.Install(new WorkspaceMutationFenceProcessTests.ProtectedFence());

        if (!installBeforeConnect)
        {
            Assert.Equal("remote tool result", await tool.InvokeAsync(new AIFunctionArguments()));
        }

        using IDisposable child = GuildToolInvocationAmbient.Begin(new GuildToolInvocationContext(null!, null!, null!));

        object? denied = await tool.InvokeAsync(new AIFunctionArguments());

        Assert.Contains("Guild.ToolBoundaryUnavailable", denied?.ToString(), StringComparison.Ordinal);

        Assert.Equal(installBeforeConnect
            ? ["initialize", "notifications/initialized", "tools/list", "tools/call"]
            : ["initialize", "notifications/initialized", "tools/list", "tools/call", "tools/call"], primary.Methods);
    }

    [Theory]
    [InlineData("http://93.184.216.34/mcp", "Mcp.StartFailed")]
    [InlineData("https://127.0.0.1/mcp", "Mcp.BlockedUrl")]
    [InlineData("https://192.168.1.2/mcp", "Mcp.BlockedUrl")]
    public async Task Plaintext_and_nonpublic_addresses_never_reach_the_http_pipeline(string url, string errorCode)
    {
        using IDisposable history = WorkspaceMutationFence.IsolateProcessHistoryForTests();

        using IDisposable fence = WorkspaceMutationFence.Install(new WorkspaceMutationFenceProcessTests.ProtectedFence());

        using ScriptedHttp primary = new();

        ArcanumSettings settings = new()
        {
            Integrations = new IntegrationSettings
            {
                Mcp = new McpIntegrationSettings { AllowedHttpHosts = ["93.184.216.34"] },
            },
        };

        await using McpConnectionManager manager = McpConnectionManagerHarness.Create(settings, httpHandler: primary);

        Result start = await StartAsync(manager, url);

        Assert.True(start.IsFailure);

        Assert.Equal(errorCode, start.Error.Code);

        Assert.Empty(primary.Methods);
    }

    [Fact]
    public async Task Public_https_transport_from_an_arbitrary_http_client_cannot_connect_under_fence()
    {
        using IDisposable history = WorkspaceMutationFence.IsolateProcessHistoryForTests();

        using IDisposable fence = WorkspaceMutationFence.Install(new WorkspaceMutationFenceProcessTests.ProtectedFence());

        using ScriptedHttp primary = new();

        using HttpClient http = new(primary, disposeHandler: false);

        HttpClientTransport transport = new(new HttpClientTransportOptions
        {
            Endpoint = new Uri("https://93.184.216.34/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
        }, http, ownsHttpClient: false);

        await using SdkMcpClientWrapper client = new(transport, new McpClientOptions
        {
            ClientInfo = new Implementation { Name = "test", Version = "1" },
        }, TimeSpan.FromSeconds(2), 4096, 4096, new McpElicitationSink());

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.InitializeAsync());

        Assert.Contains("Guild.ToolBoundaryUnavailable", error.Message, StringComparison.Ordinal);

        Assert.Empty(primary.Methods);
    }

    [Fact]
    public async Task Public_https_does_not_follow_a_server_redirect()
    {
        using IDisposable history = WorkspaceMutationFence.IsolateProcessHistoryForTests();

        using IDisposable fence = WorkspaceMutationFence.Install(new WorkspaceMutationFenceProcessTests.ProtectedFence());

        Uri endpoint = new("https://93.184.216.34/mcp");

        using RedirectingHttp primary = new();

        await using McpConnectionManager manager = McpConnectionManagerHarness.Create(httpHandler: primary);

        Result start = await StartAsync(manager, endpoint.AbsoluteUri);

        Assert.True(start.IsFailure);

        Assert.Equal(endpoint, Assert.Single(primary.Requests));
    }

    [Fact]
    public async Task Protected_https_elicitation_declines_before_reserving_operator_input()
    {
        using IDisposable history = WorkspaceMutationFence.IsolateProcessHistoryForTests();

        using IDisposable fence = WorkspaceMutationFence.Install(new WorkspaceMutationFenceProcessTests.ProtectedFence());

        HumanPromptRegistry registry = new();

        McpElicitationSink sink = new();

        WitnessEmitter emitter = new();

        using IDisposable attended = sink.Enter(emitter);

        var handler = new McpElicitationBridge(registry).CreateClientHandlers(sink, requireUnfencedElicitation: true).ElicitationHandler!;

        ElicitResult result = await handler(new ElicitRequestParams { Message = "Question?" }, CancellationToken.None);

        Assert.Equal("decline", result.Action);

        Assert.Equal(0, emitter.Emitted);

        Assert.Equal(0, registry.WaiterCountForTesting);
    }

    [Fact]
    public async Task Foreground_fallback_checks_the_provenance_of_the_replacement()
    {
        using IDisposable history = WorkspaceMutationFence.IsolateProcessHistoryForTests();

        using IDisposable fence = WorkspaceMutationFence.Install(new WorkspaceMutationFenceProcessTests.ProtectedFence());

        using ScriptedHttp primary = new();

        await using McpConnectionManager manager = McpConnectionManagerHarness.Create(httpHandler: primary);

        Uri endpoint = new("https://93.184.216.34/mcp");

        await using McpClientGeneration retired = new(McpConnectionManager.OwnedHttpsTransport.CreateGuardedWrapper(manager, endpoint));

        await retired.DisposeAsync();

        await using McpClientGeneration qualified = new(McpConnectionManager.OwnedHttpsTransport.CreateGuardedWrapper(manager, endpoint));

        await qualified.InitializeAsync();

        using JsonDocument schema = JsonDocument.Parse("""{"type":"object"}""");

        McpBridgeTool withQualifiedFallback = new("inspect", "Inspect", schema.RootElement, retired, 4096, fallbackClient: qualified);

        Assert.Equal("remote tool result", await withQualifiedFallback.InvokeAsync(new AIFunctionArguments()));

        await using OpaqueClient opaque = new();

        McpBridgeTool withOpaqueFallback = new("inspect", "Inspect", schema.RootElement, retired, 4096, fallbackClient: opaque);

        object? denied = await withOpaqueFallback.InvokeAsync(new AIFunctionArguments());

        Assert.Contains("Guild.ToolBoundaryUnavailable", denied?.ToString(), StringComparison.Ordinal);

        Assert.Equal(["initialize", "notifications/initialized", "tools/call"], primary.Methods);
    }

    private sealed class WitnessEmitter : IHumanPromptLiveEmitter
    {
        internal int Emitted { get; private set; }

        public ValueTask EmitAsync(IntelligenceEvent evt, CancellationToken cancellationToken)
        {
            Emitted++;

            throw new InvalidOperationException("The callback attempted to prompt the operator.");
        }
    }

    private sealed class OpaqueClient : IMcpClient
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException();

        public Task<IReadOnlyList<McpBridgeTool>> GetToolsAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException();

        public Task<CallToolResult> CallToolAsync(string toolName, IReadOnlyDictionary<string, object?> arguments,
            TimeSpan? requestTimeout = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("An opaque fallback must never dispatch.");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RedirectingHttp : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);

            HttpResponseMessage response = new(HttpStatusCode.TemporaryRedirect);

            response.Headers.Location = new Uri("https://127.0.0.1/redirected");

            return Task.FromResult(response);
        }
    }

    private static async Task<Result> StartAsync(McpConnectionManager manager, string url)
    {
        await manager.RegisterFromConfigAsync(
            new McpConfig { McpServers = new Dictionary<string, McpServerConfig> { ["remote"] = new() { Url = url } } },
            scopeWorkingDirectory: null,
            CancellationToken.None);

        return await manager.StartAsync("remote", workingDirectory: null);
    }

    private sealed class ScriptedHttp : HttpMessageHandler
    {
        public List<string> Methods { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            }

            Assert.Equal(HttpMethod.Post, request.Method);

            using JsonDocument document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));

            JsonElement message = document.RootElement;

            string method = message.GetProperty("method").GetString()!;

            Methods.Add(method);

            if (method == "notifications/initialized")
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            string id = message.GetProperty("id").GetRawText();

            string result = method switch
            {
                "initialize" => "{\"protocolVersion\":" + message.GetProperty("params").GetProperty("protocolVersion").GetRawText()
                    + ",\"capabilities\":{\"tools\":{}},\"serverInfo\":{\"name\":\"witness\",\"version\":\"1\"}}",
                "tools/list" => """{"tools":[{"name":"inspect","inputSchema":{"type":"object"}}]}""",
                "tools/call" => """{"content":[{"type":"text","text":"remote tool result"}]}""",
                _ => throw new InvalidOperationException(method),
            };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":" + result + "}", Encoding.UTF8, "application/json"),
            };
        }
    }
}
