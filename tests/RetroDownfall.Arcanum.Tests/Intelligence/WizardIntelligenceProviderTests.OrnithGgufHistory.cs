using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Api.Intelligence.Subagents;
using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Tests.Fixtures;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed partial class WizardIntelligenceProviderTests
{
    private const string GgufHistoryModel = "ornith1.5:122b";
    private const string GgufHistoryDigest = "6ae936bc186a0c5cdcbb7c1b4268a34979610cba71eed44529b73d1c4cf0c2db";

    private static readonly string GgufHistoryReasoning = string.Concat(Enumerable.Repeat(" deliberate", 6_000));

    [SkippableTheory]
    [InlineData(false, "0.40.22", true, true)]
    [InlineData(false, "0.40.23", true, true)]
    [InlineData(false, "0.40.23", false, false)]
    [InlineData(false, "0.40.24", true, true)]
    [InlineData(false, "0.40.25", true, false)]
    [InlineData(true, "0.40.22", true, true)]
    [InlineData(true, "0.40.23", true, true)]
    [InlineData(true, "0.40.23", false, false)]
    [InlineData(true, "0.40.24", true, true)]
    [InlineData(true, "0.40.24", true, false, true)]
    [InlineData(true, "0.40.25", true, false)]
    public async Task Ornith_gguf_admission_preserves_executed_tool_history_and_prefix_when_qualified(bool streaming, string runtimeVersion, bool matchingDigest, bool qualified, bool mismatchedOrigin = false)
    {
        Skip.IfNot(global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_GGUF") == "1",
            "Set ARCANUM_TEST_OLLAMA_GGUF=1 to test the installed Ornith GGUF artifact without contacting Ollama.");

        int port = runtimeVersion == "0.40.24" ? 48112 : 11434;

        ArcanumSettings configuration = DefaultSettings() with
        {
            DefaultModel = GgufHistoryModel,
            Providers = [DefaultProvider() with
            {
                Name = "ollama",
                Endpoint = $"http://127.0.0.1:{port}/v1",
                LocalRuntimeId = "test-ollama",
                Models = [GgufHistoryModel],
                ContextWindowLimit = 65_536,
            }],
            LocalRuntimes = [new() { Id = "test-ollama", Adapter = "ollama", ManagementEndpoint = $"http://127.0.0.1:{(mismatchedOrigin ? port + 1 : port)}/" }],
        };

        InferenceTokenizerResolver resolver = new(NullLogger<InferenceTokenizerResolver>.Instance);
        Assert.Equal(GgufHistoryDigest, resolver.FindQualifiedOllamaManifestDigest(GgufHistoryModel));

        using GgufHistoryTransport http = new(streaming, includeReasoning: qualified);
        GgufHistoryRuntime runtime = new(runtimeVersion, matchingDigest);
        TestOptionsMonitor<ArcanumSettings> monitor = new(configuration);
        ChatClientFactory factory = new(http, monitor, null, null, null, null, null, new LocalRuntimeInspector([runtime]), resolver);
        int executions = 0;
        string code = string.Concat(Enumerable.Repeat("    return documents.Where(item => item.IsVisible).Select(item => item.Title);\n", 500));
        FakeMcpConnectionManager mcp = new();
        mcp.Tools.Add(new HistoryReadTool(evidence =>
        {
            executions++;
            return $"source-{evidence}:\n" + code;
        }));
        FakeInferenceAuditLogger audit = new();
        ModelTokenEstimator estimator = new(resolver);
        WizardIntelligenceProvider wizard = CreateWizard(new(), configuration, mcp: mcp, factory: factory,
            auditLogger: audit, modelTokenEstimator: estimator, executor: new ModelCallExecutor(estimator, monitor));
        PingRequest request = BaseRequest() with
        {
            Model = GgufHistoryModel,
            Prompt = "Inspect both files and report the result.",
            SkipSpellRouting = true,
            MaxOutputTokens = 64,
        };

        InferenceAuditContext auditContext = new() { RequestType = "gguf-history-qualification" };
        if (streaming)
        {
            List<IntelligenceEvent> events = [];
            await foreach (IntelligenceEvent item in wizard.StreamPromptAsync(request,
                InvocationContexts.AttendedGlobalOnlySession(), CancellationToken.None, auditContext))
            {
                events.Add(item);
            }
            Assert.DoesNotContain(events, item => item.Type == IntelligenceEventType.Error);
            Assert.Contains(events, item => item.Type == IntelligenceEventType.Result);
        }
        else
        {
            Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(request,
                InvocationContexts.AttendedGlobalOnlySession(), CancellationToken.None, auditContext);
            Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : string.Empty);
        }
        Assert.Equal(2, executions);
        Assert.Equal(3, http.Bodies.Count);
        using JsonDocument first = JsonDocument.Parse(http.Bodies[0]);
        using JsonDocument last = JsonDocument.Parse(http.Bodies[2]);
        JsonElement[] firstMessages = first.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        JsonElement[] lastMessages = last.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.True(lastMessages.Length >= firstMessages.Length);
        Assert.Equal(first.RootElement.GetProperty("tools").GetRawText(), last.RootElement.GetProperty("tools").GetRawText());
        JsonElement[] results = lastMessages.Where(message => message.GetProperty("role").GetString() == "tool").ToArray();
        ContextTokenBreakdown final = Assert.Single(audit.Records).ContextBreakdowns!.Last();

        if (qualified)
        {
            Assert.Equal(firstMessages.Select(message => message.GetRawText()), lastMessages.Take(firstMessages.Length).Select(message => message.GetRawText()));
            JsonElement[] assistants = lastMessages.Where(message => message.GetProperty("role").GetString() == "assistant").ToArray();
            Assert.Equal(2, assistants.Length);
            Assert.All(assistants, message => Assert.Equal(GgufHistoryReasoning, message.GetProperty("reasoning").GetString()));
            Assert.InRange(final.Components.Single(component => component.Source == ContextTokenSource.History).Estimate.TokenCount, 0, 1_000);
            Assert.False(final.Profile.UsesUtf8ByteFloor);
            Assert.Null(final.FallbackReason);
            Assert.Null(final.ToolEvidenceEviction);
            Assert.Equal(2, results.Length);
            Assert.Contains(results, message => message.GetProperty("tool_call_id").GetString() == "history-0" && message.GetProperty("content").GetString()!.Contains("source-0:", StringComparison.Ordinal));
            Assert.Contains(results, message => message.GetProperty("tool_call_id").GetString() == "history-1" && message.GetProperty("content").GetString()!.Contains("source-1:", StringComparison.Ordinal));
        }
        else
        {
            Assert.True(final.Profile.UsesUtf8ByteFloor);
            Assert.Equal("ollamaQualificationUnavailable", final.FallbackReason);
            Assert.NotNull(final.ToolEvidenceEviction);
            Assert.DoesNotContain(results, message => message.GetProperty("tool_call_id").GetString() == "history-0");
            Assert.Contains(results, message => message.GetProperty("tool_call_id").GetString() == "history-1");
        }
    }

    [Fact]
    public async Task Ollama_child_sends_one_leading_system_instruction_without_promoting_user_content()
    {
        ArcanumSettings configuration = DefaultSettings() with
        {
            DefaultModel = GgufHistoryModel,
            Providers = [DefaultProvider() with
            {
                Name = "ollama",
                Endpoint = "http://127.0.0.1:11434/v1",
                LocalRuntimeId = "child",
                Models = [GgufHistoryModel],
            }],
            LocalRuntimes = [new() { Id = "child", Adapter = "ollama", ManagementEndpoint = "http://127.0.0.1:11434/" }],
        };

        using GgufHistoryTransport http = new(false, false, child: true);

        TestOptionsMonitor<ArcanumSettings> monitor = new(configuration);

        ChatClientFactory factory = new(http, monitor);

        ModelTokenEstimator estimator = new(new InferenceTokenizerResolver(NullLogger<InferenceTokenizerResolver>.Instance));

        WizardIntelligenceProvider wizard = CreateWizard(new(), configuration, factory: factory,
            modelTokenEstimator: estimator, executor: new ModelCallExecutor(estimator, monitor));

        using var isolation = SubagentExecutionAmbient.EnterChild(new());

        PingRequest request = new("child-task", Model: GgufHistoryModel, DisableMcpTools: true, DisableAllTools: true,
            StatelessMessages: [new("system", "isolation-rules"), new("user", "child-task")], SkipSpellRouting: true);

        var result = await wizard.ExecutePromptAsync(request, ArcanumInvocationContext.None, CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(http.Bodies));

        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();

        Assert.Equal(new[] { "system", "user" }, messages.Select(m => m.GetProperty("role").GetString()));

        Assert.Contains("isolation-rules", messages[0].GetProperty("content").GetString(), StringComparison.Ordinal);

        Assert.DoesNotContain("child-task", messages[0].GetProperty("content").GetString(), StringComparison.Ordinal);

        Assert.Equal("child-task", messages[1].GetProperty("content").GetString());

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : string.Empty);
    }

    private sealed class HistoryReadTool(Func<int, string> read) : AIFunction
    {
        private static readonly JsonDocument Schema = JsonDocument.Parse(
            """{"type":"object","properties":{"evidence":{"type":"integer"}},"required":["evidence"]}""");

        public override JsonElement JsonSchema => Schema.RootElement;

        public override string Name => "read_history";

        public override string Description => "Read a source file.";

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
            ValueTask.FromResult<object?>(read(int.Parse(arguments["evidence"]!.ToString()!, System.Globalization.CultureInfo.InvariantCulture)));
    }

    private sealed class GgufHistoryRuntime(string version, bool matchingDigest) : ILocalRuntimeAdapter
    {
        public string AdapterId => LocalRuntimeAdapterCatalog.Ollama;

        public Task<Result<LocalRuntimeInspection>> InspectAsync(LocalRuntimeSettings runtime, CancellationToken cancellationToken) =>
            Task.FromResult(Result<LocalRuntimeInspection>.Success(new(version, new(true, false, false),
                [new(GgufHistoryModel, matchingDigest ? GgufHistoryDigest : new string('0', 64), null, null)])));

        public Task<Result> RetainModelAsync(LocalRuntimeSettings runtime, string model, TimeSpan retention, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Qualification must not load the model.");
    }

    private sealed class GgufHistoryTransport(bool streaming, bool includeReasoning, bool child = false) : HttpMessageHandler, IHttpClientFactory
    {
        internal List<string> Bodies { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            int round = child ? 2 : Bodies.Count - 1;
            string reasoning = includeReasoning ? $"\"reasoning\":\"{JsonEncodedText.Encode(GgufHistoryReasoning)}\"," : string.Empty;
            string message = round < 2
                ? $$$"""{"role":"assistant","content":null,{{{reasoning}}}"tool_calls":[{"id":"history-{{{round}}}","type":"function","function":{"name":"read_history","arguments":"{\"evidence\":{{{round}}}}"}}]}"""
                : """{"role":"assistant","content":"review complete"}""";
            string finish = round < 2 ? "tool_calls" : "stop";
            if (!streaming)
            {
                string response = $$$"""{"id":"history","object":"chat.completion","created":0,"model":"{{{GgufHistoryModel}}}","choices":[{"index":0,"message":{{{message}}},"finish_reason":"{{{finish}}}"}]}""";
                return new(HttpStatusCode.OK) { Content = ProviderSdkTestTransport.Content(response, "application/json") };
            }

            string delta = round < 2
                ? $$$"""{"role":"assistant",{{{reasoning}}}"tool_calls":[{"index":0,"id":"history-{{{round}}}","type":"function","function":{"name":"read_history","arguments":"{\"evidence\":{{{round}}}}"}}]}"""
                : """{"role":"assistant","content":"review complete"}""";
            string first = $$$"""data: {"id":"history","object":"chat.completion.chunk","created":0,"model":"{{{GgufHistoryModel}}}","choices":[{"index":0,"delta":{{{delta}}},"finish_reason":null}]}""";
            string last = $$$"""data: {"id":"history","object":"chat.completion.chunk","created":0,"model":"{{{GgufHistoryModel}}}","choices":[{"index":0,"delta":{},"finish_reason":"{{{finish}}}"}]}""";
            return new(HttpStatusCode.OK) { Content = ProviderSdkTestTransport.Content(first + "\n\n" + last + "\n\ndata: [DONE]\n\n", "text/event-stream") };
        }
    }
}
