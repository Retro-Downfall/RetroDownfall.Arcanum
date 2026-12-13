using System.Net;

using System.Text.Json;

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
    private const string ColdOllamaModel = "ornith1.5:122b";

    private const string ColdOllamaDigest = "f0df8c3e9efc1c5a583b03d4885a55a9695fef5a96e5eebca1e6abeb65ae3e0a";

    [SkippableTheory]
    [InlineData(false, "verified")]
    [InlineData(true, "verified")]
    [InlineData(false, "wrong-digest")]
    [InlineData(true, "wrong-version")]
    public async Task Cold_Ollama_turn_rechecks_tokenizer_before_the_next_tool_dispatch(bool streaming, string residency)
    {
        Skip.IfNot(global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_TOKENIZER") == "1",
            "Set ARCANUM_TEST_OLLAMA_TOKENIZER=1 to qualify the actual installed Ollama tokenizer bundle.");

        ArcanumSettings configuration = DefaultSettings() with
        {
            DefaultModel = ColdOllamaModel,

            Providers = [DefaultProvider() with
            {
                Name = "ollama",

                Endpoint = "http://127.0.0.1:11434/v1",

                LocalRuntimeId = "test-ollama",

                Models = [ColdOllamaModel],

                ContextWindowLimit = 262_144,
            }],

            LocalRuntimes = [new()
            {
                Id = "test-ollama",

                Adapter = "ollama",

                ManagementEndpoint = "http://127.0.0.1:11434/",
            }],
        };

        InferenceTokenizerResolver resolver = new(NullLogger<InferenceTokenizerResolver>.Instance);

        Assert.Equal(ColdOllamaDigest, resolver.FindQualifiedOllamaManifestDigest(ColdOllamaModel));

        using ColdOllamaTransport http = new(streaming);

        ColdOllamaRuntime runtime = new(http, residency);

        TestOptionsMonitor<ArcanumSettings> monitor = new(configuration);

        ChatClientFactory factory = new(http, monitor,
            null, null, null, null, null, new LocalRuntimeInspector([runtime]), resolver);

        FakeMcpConnectionManager mcp = new();

        mcp.Tools.Add(CreateProgressMcpTool("record_progress"));

        FakeInferenceAuditLogger audit = new();

        TestCapturingLogger<WizardIntelligenceProvider> logger = new();

        ModelTokenEstimator estimator = new(resolver);

        WizardIntelligenceProvider wizard = CreateWizard(new(), configuration, mcp: mcp, factory: factory,
            auditLogger: audit, logger: logger, modelTokenEstimator: estimator, executor: new ModelCallExecutor(estimator, monitor));

        string FailureDetails() => string.Join(global::System.Environment.NewLine, logger.Entries.Select(entry => entry.Message));

        PingRequest request = BaseRequest() with
        {
            Model = ColdOllamaModel,

            Prompt = "Use record_progress to record the evidence, then report the result.",

            SkipSpellRouting = true,
        };

        InferenceAuditContext evidence = new() { RequestType = "cold-ollama-qualification" };

        if (streaming)
        {
            List<IntelligenceEvent> frames = [];

            await foreach (IntelligenceEvent frame in wizard.StreamPromptAsync(request,
                InvocationContexts.AttendedGlobalOnlySession(), CancellationToken.None, evidence))
            {
                frames.Add(frame);
            }

            Assert.True(frames.All(frame => frame.Type != IntelligenceEventType.Error), FailureDetails());

            Assert.Contains(frames, frame => frame.Type == IntelligenceEventType.Result);
        }
        else
        {
            Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(request,
                InvocationContexts.AttendedGlobalOnlySession(), CancellationToken.None, evidence);

            Assert.True(result.IsSuccess, FailureDetails());

            Assert.Equal("evidence recorded", result.Value.Text);
        }

        Assert.Equal(2, http.Bodies.Count);

        using JsonDocument continuation = JsonDocument.Parse(http.Bodies[1]);

        JsonElement resultMessage = Assert.Single(continuation.RootElement.GetProperty("messages").EnumerateArray(),
            message => message.GetProperty("role").GetString() == "tool");

        Assert.Equal("call-progress", resultMessage.GetProperty("tool_call_id").GetString());

        Assert.Contains("evidence-7", resultMessage.GetProperty("content").GetString(), StringComparison.Ordinal);

        List<ContextTokenBreakdown> measurements = Assert.Single(audit.Records).ContextBreakdowns!;

        Assert.True(measurements.First().Profile.UsesUtf8ByteFloor);

        ContextTokenBreakdown next = measurements.Last();

        Assert.True(next.ToolExchangeTokens > 0);

        if (residency == "verified")
        {
            Assert.Equal("ornith1.5-mlx", next.Profile.TokenizerId);
        }
        else
        {
            Assert.True(next.Profile.UsesUtf8ByteFloor);
        }

        Assert.Equal(new[] { 0, 1 }, runtime.ObservedDispatchCounts);
    }

    private sealed class ColdOllamaRuntime(ColdOllamaTransport transport, string residency) : ILocalRuntimeAdapter
    {
        public string AdapterId => LocalRuntimeAdapterCatalog.Ollama;

        internal List<int> ObservedDispatchCounts { get; } = [];

        public Task<Result<LocalRuntimeInspection>> InspectAsync(LocalRuntimeSettings runtime, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int dispatchCount = transport.Bodies.Count;

            ObservedDispatchCounts.Add(dispatchCount);

            string version = residency == "wrong-version" && dispatchCount > 0 ? "0.40.22" : "0.40.21";

            string digest = residency == "wrong-digest" ? new string('0', 64) : ColdOllamaDigest;

            return Task.FromResult(Result<LocalRuntimeInspection>.Success(new(version, new(true, false, false),
                dispatchCount == 0 ? [] : [new(ColdOllamaModel, digest, null, null)])));
        }

        public Task<Result> RetainModelAsync(LocalRuntimeSettings runtime, string model, TimeSpan retention, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Context qualification must observe, not preload, the model.");
    }

    private sealed class ColdOllamaTransport(bool streaming) : HttpMessageHandler, IHttpClientFactory
    {
        private const string ToolCall = """{"id":"call-progress","type":"function","function":{"name":"record_progress","arguments":"{\"evidence\":7}"}}""";

        internal List<string> Bodies { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));

            bool first = Bodies.Count == 1;

            string content = streaming ? StreamingResponse(first) : BufferedResponse(first);

            return new(HttpStatusCode.OK)
            {
                Content = ProviderSdkTestTransport.Content(content, streaming ? "text/event-stream" : "application/json"),
            };
        }

        private static string BufferedResponse(bool first) =>
            first
                ? $$$"""{"id":"model-first","object":"chat.completion","created":0,"model":"{{{ColdOllamaModel}}}","choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[{{{ToolCall}}}]},"finish_reason":"tool_calls"}]}"""
                : $$$"""{"id":"model-final","object":"chat.completion","created":0,"model":"{{{ColdOllamaModel}}}","choices":[{"index":0,"message":{"role":"assistant","content":"evidence recorded"},"finish_reason":"stop"}]}""";

        private static string StreamingResponse(bool first)
        {
            string content = first
                ? Chunk($$$"""{"role":"assistant","tool_calls":[{"index":0,{{{ToolCall[1..]}}}]}""", "null") + Chunk("{}", "\"tool_calls\"")
                : Chunk("""{"role":"assistant","content":"evidence recorded"}""", "\"stop\"");

            return content + "data: [DONE]\n\n";
        }

        private static string Chunk(string delta, string finishReason) =>
            $$$"""data: {"id":"model-stream","object":"chat.completion.chunk","created":0,"model":"{{{ColdOllamaModel}}}","choices":[{"index":0,"delta":{{{delta}}},"finish_reason":{{{finishReason}}}}]}""" + "\n\n";
    }
}
