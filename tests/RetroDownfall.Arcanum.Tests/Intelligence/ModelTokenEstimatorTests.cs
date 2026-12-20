using System.Text.Json;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

[Trait("Suite", "Dci")]
public sealed class ModelTokenEstimatorTests
{
    private const string OrnithModel = "ornith1.5:122b";

    private const string OrnithDigest = "f0df8c3e9efc1c5a583b03d4885a55a9695fef5a96e5eebca1e6abeb65ae3e0a";

    private const string QwenGgufDigest = "f9cd258de5323a15a04b9b732dda1fae53ef34563d79201b55e10bd8dd659723";

    [Theory]
    [InlineData("0.40.21", true)]
    [InlineData("0.40.23", true)]
    [InlineData("0.40.24", false)]
    [InlineData("0.40.25", true)]
    [InlineData("0.40.25-preview", false)]
    [InlineData("0.40.26", false)]
    public void QwenGguf_requires_a_measured_renderer(string version, bool supported)
    {
        Assert.Equal(supported, InferenceTokenizerResolver.SupportsOllamaTokenizerVersion(QwenGgufDigest, version));

        Assert.Equal(version == "0.40.21", InferenceTokenizerResolver.SupportsOllamaTokenizerVersion(OrnithDigest, version));
    }

    [SkippableTheory]
    [InlineData(11434, 11434, "0.40.23", true)]
    [InlineData(49162, 49162, "0.40.23", true)]
    [InlineData(11434, 11434, "0.40.25", true)]
    [InlineData(49162, 49162, "0.40.25", true)]
    [InlineData(49162, 49163, "0.40.25", false)]
    [InlineData(49162, 49162, "0.40.26", false)]
    public async Task QwenGguf_preserves_the_tool_prefix_only_for_a_verified_loaded_model(
        int port, int managementPort, string version, bool qualified)
    {
        string model = global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_QWEN_GGUF") ?? "";

        Skip.If(string.IsNullOrWhiteSpace(model), "Set ARCANUM_TEST_OLLAMA_QWEN_GGUF to the pinned local Qwen3.8 GGUF tag.");

        ProviderSettings provider = Provider(model) with
        {
            Endpoint = $"http://127.0.0.1:{port}/v1",
            LocalRuntimeId = "local-ollama",
            ContextWindowLimit = 262_144,
        };

        ArcanumSettings settings = new()
        {
            Providers = [provider],
            LocalRuntimes = [new()
            {
                Id = "local-ollama",
                Adapter = "ollama",
                ManagementEndpoint = $"http://127.0.0.1:{managementPort}",
            }],
        };

        InferenceTokenizerResolver resolver = new(NullLogger<InferenceTokenizerResolver>.Instance);

        Assert.Equal(QwenGgufDigest, resolver.FindQualifiedOllamaManifestDigest(model));

        using ServiceProvider services = new ServiceCollection().AddHttpClient().BuildServiceProvider();

        ObservedOllamaRuntime runtime = new(model, QwenGgufDigest, version: version);

        ChatClientFactory factory = new(services.GetRequiredService<IHttpClientFactory>(), new TestOptionsMonitor<ArcanumSettings>(settings),
            null, null, null, null, null, new LocalRuntimeInspector([runtime]), resolver);

        using ChatClientLease lease = await factory.ResolveClientAsync(model, CancellationToken.None);

        ModelTokenEstimator estimator = new(resolver);

        List<ChatMessage> messages = [new(ChatRole.User, "Check the implementation and the tests.")];

        string source = string.Concat(Enumerable.Repeat("    return string.Join(separator, values);\n", 320));

        for (int i = 0; i < 20; i++)
        {
            string id = $"read-{i}";

            messages.Add(new(ChatRole.Assistant, [new FunctionCallContent(id, "read_file",
                new Dictionary<string, object?> { ["relativePath"] = $"src/Part{i}.cs", ["startLine"] = 1, ["endLine"] = 320 })]));

            messages.Add(new(ChatRole.Tool, [new FunctionResultContent(id, source)]));
        }

        ChatMessage[] prefix = [.. messages];

        ContextTokenBreakdown Measure(IReadOnlyList<ChatMessage> input) =>
            estimator.EstimateContext(new(lease.Provider, model, input, new ChatOptions(), 1_024, 0));

        Assert.True(TurnContextGuards.TryTrimOldestToolExchanges(messages,
            input => TurnContextGuards.TrimMeasurement.FromBreakdown(Measure(input)), provider.ContextWindowLimit));

        Assert.Equal(qualified, prefix.SequenceEqual(messages));

        Assert.Equal(!qualified, Measure(messages).Profile.UsesUtf8ByteFloor);

        Assert.Equal(port == managementPort ? 1 : 0, runtime.InspectionCount);
    }

    [Fact]
    public void EstimateContext_ReportsWhyOllamaFallsBackInSerializedBreakdown()
    {
        ProviderSettings provider = Provider("unqualified") with { LocalRuntimeId = "local-ollama" };
        ModelTokenizationRequest request = new(provider, "unqualified", [new(ChatRole.User, "hello")], new ChatOptions(), 0, 0);
        ModelTokenEstimator estimator = CreateEstimator();

        ContextTokenBreakdown missing = estimator.EstimateContext(request);
        Assert.True(missing.Profile.UsesUtf8ByteFloor);
        Assert.Equal("ollamaQualificationUnavailable", missing.FallbackReason);

        ContextTokenBreakdown unsupported = estimator.EstimateContext(request with
        {
            Messages = [new(ChatRole.User, [new DataContent(new byte[] { 1 }, "image/png")])],
        });
        Assert.Equal("ollamaUnsupportedRequest", unsupported.FallbackReason);

        ContextTokenBreakdown unrelated = estimator.EstimateContext(request with { Provider = Provider("unqualified") });
        Assert.Null(unrelated.FallbackReason);

        string json = JsonSerializer.Serialize(missing, RetroDownfall.Arcanum.Api.Serialization.ArcanumJsonContext.Default.ContextTokenBreakdown);
        Assert.Contains("\"fallbackReason\":\"ollamaQualificationUnavailable\"", json, StringComparison.Ordinal);
    }

    [SkippableFact]
    public void EstimateContext_QualifiedOrnithKeepsToolEvidenceUntilThePhysicalBoundary()
    {
        Skip.IfNot(global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_TOKENIZER") == "1",
            "Set ARCANUM_TEST_OLLAMA_TOKENIZER=1 to qualify the actual installed Ollama tokenizer bundle.");

        ProviderSettings provider = OrnithProvider();
        ModelTokenEstimator estimator = CreateEstimator();

        List<ChatMessage> messages = [new(ChatRole.User, "Inspect the editor source and explain the deletion behavior.")];

        string response = string.Concat(Enumerable.Repeat(
            "    cursor.movePosition(QTextCursor.MoveOperation.PreviousWord, QTextCursor.MoveMode.KeepAnchor)\n", 96));

        for (int index = 0; index < 32; index++)
        {
            string id = $"record_call_{index:D4}";

            messages.Add(new(ChatRole.Assistant, [new FunctionCallContent(id, "read_file",
                new Dictionary<string, object?> { ["path"] = $"src/editor{index}.py" })]));

            messages.Add(new(ChatRole.Tool, [new FunctionResultContent(id, response)]));
        }

        ModelTokenizationRequest request = new(provider, OrnithModel, messages, new ChatOptions(), 1_024, 0);

        ContextTokenBreakdown beforeBoundary = estimator.EstimateContext(request);

        Assert.True(TurnContextGuards.CheckContextBudget(beforeBoundary, provider.ContextWindowLimit).IsSuccess,
            $"The retained tool history was estimated at {beforeBoundary.TotalTokens:N0} tokens.");
        Assert.Equal(ModelTokenizationProfileType.CalibratedApproximation, beforeBoundary.Profile.Type);
        Assert.InRange(beforeBoundary.InputTokens, 40_000, 100_000);

        ContextTokenBreakdown unverified = estimator.EstimateContext(request with
        {
            Provider = provider with { LoadedOllamaModel = new(OrnithModel, new string('0', 64)) },
        });

        Assert.True(unverified.Profile.UsesUtf8ByteFloor);
        Assert.True(TurnContextGuards.CheckContextBudget(unverified, provider.ContextWindowLimit).IsFailure);

        messages.Add(new(ChatRole.User, new string('9', 224_000)));

        ContextTokenBreakdown beyondBoundary = estimator.EstimateContext(request);

        Assert.True(TurnContextGuards.CheckContextBudget(beyondBoundary, provider.ContextWindowLimit).IsFailure);
        Assert.Equal(1_024, beyondBoundary.ReservedAnswerTokens);
    }

    [SkippableTheory]
    [InlineData(false, 7957, 10_000)]
    [InlineData(true, 41_062, 49_500)]
    public void EstimateContext_OrnithFramingCoversObservedOllamaPromptTokens(
        bool parallelCalls,
        int observedPromptTokens,
        int maximumEstimate)
    {
        Skip.IfNot(global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_TOKENIZER") == "1",
            "Set ARCANUM_TEST_OLLAMA_TOKENIZER=1 to qualify the actual installed Ollama tokenizer bundle.");

        // Measured through Ollama 0.40.21's OpenAI-compatible endpoint, with one completion token.
        AssertMeasuredFraming(OrnithProvider(), OrnithModel, OllamaQwenTokenizer.OrnithEncodingId,
            parallelCalls, observedPromptTokens, maximumEstimate);
    }

    [SkippableTheory]
    [InlineData(false, 8_392)]
    [InlineData(true, 41_062)]
    public void QwenGguf_framing_covers_observed_tool_history(bool parallelCalls, int observedPromptTokens)
    {
        string model = global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_QWEN_GGUF") ?? "";

        Skip.If(string.IsNullOrWhiteSpace(model), "Set ARCANUM_TEST_OLLAMA_QWEN_GGUF to the pinned local Qwen3.8 GGUF tag.");

        ProviderSettings provider = Provider(model) with
        {
            Endpoint = "http://127.0.0.1:11434/v1",
            LocalRuntimeId = "local-ollama",
            LoadedOllamaModel = new(model, QwenGgufDigest),
            ContextWindowLimit = 262_144,
        };

        // The GGUF profile deliberately charges bytes for non-ASCII spans. Bound the excess
        // by the repeated Unicode fragments plus the 25% margin, without changing admission.
        int unicodeBytes = parallelCalls
            ? 2 * 700 * System.Text.Encoding.UTF8.GetByteCount(" 𐐀字 café")
            : 3 * 145 * System.Text.Encoding.UTF8.GetByteCount(" café e\u0301 😀");

        int maximumEstimate = (observedPromptTokens + unicodeBytes) * 5 / 4;

        // Qwen3.8 GGUF, /v1/chat/completions with high effort and one output token.
        AssertMeasuredFraming(provider, model, OllamaQwenTokenizer.GgufEncodingId,
            parallelCalls, observedPromptTokens, maximumEstimate);
    }

    private static void AssertMeasuredFraming(ProviderSettings provider, string model, string tokenizerId,
        bool parallelCalls, int observedPromptTokens, int maximumEstimate)
    {
        const string SequentialLine = "    var label = string.Join(\", \", items) + \" café e\u0301 😀\";\n";
        const string ParallelLine = "  data = flatten({\"origin\": [left, right], \"limit\": 64})  # 𐐀字 café\n";

        List<ChatMessage> messages =
        [
            new(ChatRole.System, "Review the synthetic fixture and answer with one short word."),
            new(ChatRole.User, "Which component owns the synthetic change?"),
        ];

        string result = parallelCalls
            ? string.Concat(Enumerable.Repeat(ParallelLine, 700))
            : string.Concat(Enumerable.Repeat(SequentialLine, 145));

        List<AIContent> calls = [];
        List<ChatMessage> results = [];

        for (int index = 0; index < (parallelCalls ? 2 : 3); index++)
        {
            using JsonDocument arguments = JsonDocument.Parse(
                $$$"""{"name":"Source-{{{index}}}","options":{"escaped":"<>&\u2028\u2029","labels":["a","b","café"]}}""");

            string id = $"fixture_{index}";

            FunctionCallContent call = new(id, "read_example",
                new Dictionary<string, object?> { ["part"] = arguments.RootElement.Clone() });

            ChatMessage observation = new(ChatRole.Tool, [new FunctionResultContent(id, result)]);

            if (parallelCalls)
            {
                calls.Add(call);
                results.Add(observation);
            }
            else
            {
                messages.Add(new(ChatRole.Assistant, [call]));
                messages.Add(observation);
            }
        }

        if (parallelCalls)
        {
            messages.Add(new(ChatRole.Assistant, calls));
            messages.AddRange(results);
        }

        using JsonDocument schema = JsonDocument.Parse(
            """{"type":"object","properties":{"part":{"type":"object","properties":{"name":{"type":"string"}}}},"required":["part"]}""");

        ChatOptions options = new() { Tools = [new FixtureReadFunction(schema.RootElement)] };
        ModelTokenEstimator estimator = CreateEstimator();
        ModelTokenizationRequest request = new(provider, model, messages, options, 0, 0);
        ContextTokenBreakdown breakdown = estimator.EstimateContext(request);

        Assert.Equal(tokenizerId, breakdown.Profile.TokenizerId);
        Assert.Null(breakdown.FallbackReason);
        Assert.InRange(breakdown.InputTokens, observedPromptTokens, maximumEstimate);

        if (tokenizerId == OllamaQwenTokenizer.GgufEncodingId)
        {
            var fallback = estimator.EstimateContext(request with { Provider = provider with { LoadedOllamaModel = null } });

            Assert.True(fallback.Profile.UsesUtf8ByteFloor);

            Assert.True(breakdown.InputTokens < fallback.InputTokens);
        }

        messages.Add(new(ChatRole.Assistant, [new FunctionCallContent("fixture_unsupported", "read_example",
            new Dictionary<string, object?> { ["part"] = new { name = "Source" } })]));

        Assert.True(estimator.ResolveEffectiveProfile(request).UsesUtf8ByteFloor);
        Assert.Equal("ollamaUnsupportedRequest", estimator.EstimateContext(request).FallbackReason);
    }

    private static ProviderSettings OrnithProvider() => Provider(OrnithModel) with
    {
        Endpoint = "http://127.0.0.1:11434/v1",
        LocalRuntimeId = "local-ollama",
        LoadedOllamaModel = new(OrnithModel, OrnithDigest),
        ContextWindowLimit = 262_144,
    };

    private sealed class FixtureReadFunction(JsonElement schema) : AIFunction
    {
        public override string Name => "read_example";

        public override string Description => "Read a synthetic source example.";

        public override JsonElement JsonSchema => schema;

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [SkippableFact]
    public void EstimateContext_QualifiedGgufToolHistoryFitsBeforeThePhysicalBoundary()
    {
        string model = global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_QWEN_GGUF")
            ?? "Qwen3.8-Flash-Next-Abliterated:125b";

        Skip.IfNot(global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_TOKENIZER") == "1",
            "Set ARCANUM_TEST_OLLAMA_TOKENIZER=1 to qualify the actual installed Ollama tokenizer bundle.");

        InferenceTokenizerResolver resolver = new(NullLogger<InferenceTokenizerResolver>.Instance);

        string digest = Assert.IsType<string>(resolver.FindQualifiedOllamaManifestDigest(model));

        Assert.Equal(QwenGgufDigest, digest);

        ProviderSettings provider = Provider(model) with
        {
            Endpoint = "http://127.0.0.1:11434/v1",
            LocalRuntimeId = "local-ollama",
            LoadedOllamaModel = new(model, digest),
            ContextWindowLimit = 262_144,
        };

        ModelTokenEstimator estimator = new(resolver);

        List<ChatMessage> messages = [new(ChatRole.User, "Inspect the returned counters and report their total.")];

        // Qwen's numeric pre-tokenizer emits one token per digit. This supplies 168,750
        // tokens of tool output before the arguments, tool framing, and answer reserve.
        string response = new('7', 750);

        for (int index = 0; index < 225; index++)
        {
            string id = $"record_call_{index:D4}";

            messages.Add(new(ChatRole.Assistant, [new FunctionCallContent(id, "read_file",
                new Dictionary<string, object?> { ["relativePath"] = $"records/{index}.txt", ["startLine"] = 1, ["endLine"] = 2 })]));

            messages.Add(new(ChatRole.Tool, [new FunctionResultContent(id, response)]));
        }

        ModelTokenizationRequest request = new(provider, model, messages, new ChatOptions(), 1_024, 0);

        ContextTokenBreakdown beforeBoundary = estimator.EstimateContext(request);

        Assert.Equal(OllamaQwenTokenizer.GgufEncodingId, beforeBoundary.Profile.TokenizerId);
        Assert.True(TurnContextGuards.CheckContextBudget(beforeBoundary, provider.ContextWindowLimit).IsSuccess,
            $"The known tool history was estimated at {beforeBoundary.TotalTokens:N0} tokens and would lose its cached prefix.");

        messages.Add(new(ChatRole.User, new string('9', 100_000)));

        ContextTokenBreakdown beyondBoundary = estimator.EstimateContext(request);

        Assert.True(TurnContextGuards.CheckContextBudget(beyondBoundary, provider.ContextWindowLimit).IsFailure);
        Assert.Equal(1_024, beyondBoundary.ReservedAnswerTokens);
    }

    [SkippableFact]
    public async Task EstimateContext_VerifiedOllamaTokenizer_RetainsCodingEvidenceWithinConfiguredWindow()
    {
        string model = global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_MODEL")
            ?? "qwen3.8-flash-next:125b-mlx";
        ProviderSettings provider = Provider(model);
        provider.Endpoint = "http://127.0.0.1:11434/v1";
        provider.LocalRuntimeId = "local-ollama";
        provider.ContextWindowLimit = 32_768;
        ArcanumSettings settings = new()
        {
            Providers = [provider],
            LocalRuntimes =
            [
                new() { Id = "local-ollama", Adapter = "ollama", ManagementEndpoint = "http://127.0.0.1:11434" },
            ],
        };

        Skip.IfNot(global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_TOKENIZER") == "1",
            "Set ARCANUM_TEST_OLLAMA_TOKENIZER=1 to qualify the actual installed Ollama tokenizer bundle.");

        using ServiceProvider services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        IHttpClientFactory http = services.GetRequiredService<IHttpClientFactory>();
        IOptionsMonitor<ArcanumSettings> optionsMonitor = new TestOptionsMonitor<ArcanumSettings>(settings);
        InferenceTokenizerResolver resolver = new(NullLogger<InferenceTokenizerResolver>.Instance);
        ModelTokenEstimator estimator = new(resolver);

        string manifestDigest = Assert.IsType<string>(resolver.FindQualifiedOllamaManifestDigest(model));
        ChatClientFactory Factory(LocalRuntimeInspector inspector) =>
            new(http, optionsMonitor, null, null, null, null, null, inspector, resolver);

        ObservedOllamaRuntime equal = new(model, manifestDigest);
        ObservedOllamaRuntime unequal = new(model, new string('0', 64));
        Task<ChatClientLease> matchingLease = Factory(new([equal])).ResolveClientAsync(model, CancellationToken.None);
        Task<ChatClientLease> mismatchedLease = Factory(new([unequal])).ResolveClientAsync(model, CancellationToken.None);
        using ChatClientLease qualified = await matchingLease;
        using ChatClientLease mismatch = await mismatchedLease;
        Assert.Equal(1, equal.InspectionCount);
        Assert.Equal(1, unequal.InspectionCount);

        string codingEvidence = string.Concat(Enumerable.Repeat(
            "public static string JoinItems(IEnumerable<string> items) => string.Join(\", \", items);\n", 512));
        ChatMessage[] messages = [
            new(ChatRole.User, "Inspect the public test data."),
            new(ChatRole.Assistant, [new FunctionCallContent("read-1", "read_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("read-1", codingEvidence)]),
        ];

        ModelTokenizationRequest request = new(
            qualified.Provider, model, messages, new ChatOptions(), ReservedAnswerTokens: 1_024, ReservedReasoningTokens: 0);
        Assert.True(estimator.EstimateContext(request with { Provider = provider }).Profile.UsesUtf8ByteFloor);
        Assert.True(estimator.EstimateContext(request with { Provider = mismatch.Provider }).Profile.UsesUtf8ByteFloor);

        ContextTokenBreakdown breakdown = estimator.EstimateContext(request);

        Assert.True(TurnContextGuards.CheckContextBudget(breakdown, provider.ContextWindowLimit).IsSuccess,
            $"The local {breakdown.TotalTokens:N0}-token estimate rejected a complete coding exchange.");

        Assert.Equal(ModelTokenizationProfileType.CalibratedApproximation, breakdown.Profile.Type);
        Assert.False(breakdown.Profile.UsesUtf8ByteFloor);
        if (manifestDigest == QwenGgufDigest)
        {
            Assert.Equal(OllamaQwenTokenizer.GgufEncodingId, breakdown.Profile.TokenizerId);
            Assert.Equal(25, breakdown.Profile.SafetyMarginPercent);
            string otherCase = model == model.ToLowerInvariant() ? model.ToUpperInvariant() : model.ToLowerInvariant();

            Assert.Null(resolver.FindQualifiedOllamaManifestDigest(otherCase));

            const string Unicode = "café e\u0301 🙂";
            TokenEstimate unicode = estimator.EstimateText(qualified.Provider, model, Unicode);
            Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(Unicode), unicode.TokenCount - unicode.SafetyMarginTokens);

            using JsonDocument asciiArgument = JsonDocument.Parse("""{"items":["abc"]}""");
            using JsonDocument escapedArgument = JsonDocument.Parse("{\"items\":[\"<>&\u2028\u2029\"]}");

            ContextTokenBreakdown WithArgument(object argument)
            {
                Dictionary<string, object?> args = new() { ["input"] = argument };
                ChatMessage[] withArgument =
                [
                    messages[0],
                    new(ChatRole.Assistant, [new FunctionCallContent("read-1", "read_file", args)]),
                    messages[2],
                ];

                return estimator.EstimateContext(request with { Messages = withArgument });
            }

            int ArgumentFraming(object argument) => WithArgument(argument).Source(ContextTokenSource.ProviderFraming).TokenCount;

            Assert.Equal(21, ArgumentFraming(escapedArgument.RootElement) - ArgumentFraming(asciiArgument.RootElement));
            Assert.Equal(ArgumentFraming("abc"), ArgumentFraming("<>&\u2028\u2029"));
            Assert.True(WithArgument(new { Unsupported = true }).Profile.UsesUtf8ByteFloor);

            ChatMessage[] mixedMessages =
            [
                messages[0],
                messages[1],
                new(ChatRole.Tool, [new FunctionResultContent("read-1", codingEvidence + "// café\n")]),
            ];

            ContextTokenBreakdown mixed = estimator.EstimateContext(request with { Messages = mixedMessages });
            Assert.True(TurnContextGuards.CheckContextBudget(mixed, provider.ContextWindowLimit).IsSuccess,
                $"One accented comment increased the coding exchange to {mixed.TotalTokens:N0} tokens.");
            Assert.InRange(mixed.ToolExchangeTokens - breakdown.ToolExchangeTokens, 1, 16);
            Assert.InRange(mixed.SafetyMarginTokens - breakdown.SafetyMarginTokens, 0, 5);

            ObservedOllamaRuntime versionDrift = new(model, manifestDigest, version: "0.40.22");
            using ChatClientLease drifted = await Factory(new([versionDrift])).ResolveClientAsync(model, CancellationToken.None);
            Assert.True(estimator.EstimateContext(request with { Provider = drifted.Provider }).Profile.UsesUtf8ByteFloor);
        }
        else
        {
            Assert.Equal(OllamaQwenTokenizer.EncodingId, breakdown.Profile.TokenizerId);
        }

        Assert.Equal(32_768, breakdown.ContextWindowLimit);
        Assert.Equal(1_024, breakdown.ReservedAnswerTokens);
        Assert.True(breakdown.ToolExchangeTokens > 0);
        Assert.True(breakdown.SafetyMarginTokens > 0);
        Assert.True(TurnContextGuards.CheckContextBudget(breakdown, 4_096).IsFailure);
        Assert.Equal(breakdown.Profile, estimator.ResolveEffectiveProfile(request));

        TokenEstimate numeric = estimator.EstimateText(qualified.Provider, model, "12345678901234567890");
        Assert.Equal(20, numeric.TokenCount - numeric.SafetyMarginTokens);

        ChatMessage image = new(ChatRole.User, [new DataContent(new byte[] { 1 }, "image/png")]);
        ModelTokenizationRequest imageRequest = request with { Messages = [.. messages, image] };
        Assert.True(estimator.EstimateContext(imageRequest).Profile.UsesUtf8ByteFloor);
        Assert.True(estimator.ResolveEffectiveProfile(imageRequest).UsesUtf8ByteFloor);

        ProviderSettings proxy = provider with { Endpoint = "http://example.invalid/v1" };
        using ChatClientLease remote = await Factory(new([equal])).ResolveClientAsync(proxy, model, CancellationToken.None);
        Assert.True(estimator.EstimateContext(request with { Provider = remote.Provider }).Profile.UsesUtf8ByteFloor);
        Assert.Equal(1, equal.InspectionCount);

        ObservedOllamaRuntime slow = new(model, manifestDigest, delay: true);
        using ChatClientLease timedOut = await Factory(new([slow])).ResolveClientAsync(model, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(estimator.EstimateContext(request with { Provider = timedOut.Provider }).Profile.UsesUtf8ByteFloor);
        Assert.Equal(1, slow.InspectionCount);
        Assert.Equal(1, equal.InspectionCount);
    }

    private sealed class ObservedOllamaRuntime(
        string model, string? digest, bool delay = false, string version = "0.40.21") : ILocalRuntimeAdapter
    {
        public string AdapterId => LocalRuntimeAdapterCatalog.Ollama;

        public int InspectionCount { get; private set; }

        public async Task<Result<LocalRuntimeInspection>> InspectAsync(LocalRuntimeSettings runtime, CancellationToken cancellationToken)
        {
            InspectionCount++;

            if (delay)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return Result<LocalRuntimeInspection>.Success(new(version, new(true, false, false),
                digest is null ? [] : [new(model, digest, null, null)]));
        }

        public Task<Result> RetainModelAsync(LocalRuntimeSettings runtime, string model, TimeSpan retention, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Context qualification must not load a model.");
    }

    [Fact]
    public void EstimateContext_KnownO200kModel_UsesExactTextTokenizerWithoutMargin()
    {
        ModelTokenEstimator estimator = CreateEstimator();
        ProviderSettings provider = Provider("gpt-4o");

        ContextTokenBreakdown breakdown = estimator.EstimateContext(new ModelTokenizationRequest(
            provider,
            "gpt-4o",
            [new ChatMessage(ChatRole.User, "Unicode: 👩🏽‍💻 café \ud83d\ude80")],
            new ChatOptions(),
            ReservedAnswerTokens: 0,
            ReservedReasoningTokens: 0));

        Assert.Equal(ModelTokenizationProfileType.ExactLocalTokenizer, breakdown.Profile.Type);
        Assert.Equal("o200k_base", breakdown.Profile.TokenizerId);
        Assert.Equal(0, breakdown.SafetyMarginTokens);
        Assert.True(breakdown.InputTokens > 0);
        Assert.Equal(TokenEstimateClassification.Exact, breakdown.Source(ContextTokenSource.CurrentPrompt).Classification);
    }

    [Fact]
    public void EstimateContext_SystemSegmentation_PreservesExactOriginalText()
    {
        const string systemText = "system text without a trailing newline";
        ModelTokenEstimator estimator = CreateEstimator();

        ContextTokenBreakdown breakdown = estimator.EstimateContext(new ModelTokenizationRequest(
            Provider("gpt-4o"),
            "gpt-4o",
            [new ChatMessage(ChatRole.System, systemText)],
            new ChatOptions(),
            ReservedAnswerTokens: 0,
            ReservedReasoningTokens: 0));
        int expected = Microsoft.ML.Tokenizers.TiktokenTokenizer
            .CreateForEncoding("o200k_base")
            .CountTokens(systemText);

        Assert.Equal(expected, breakdown.Source(ContextTokenSource.SystemCodexSpell).TokenCount);
    }

    [Fact]
    public void EstimateContext_UnknownModel_UsesConservativeDocumentedFallback()
    {
        ModelTokenEstimator estimator = CreateEstimator();
        ProviderSettings provider = Provider("unknown-local-model");

        ContextTokenBreakdown breakdown = estimator.EstimateContext(new ModelTokenizationRequest(
            provider,
            "unknown-local-model",
            [new ChatMessage(ChatRole.User, new string('x', 400))],
            new ChatOptions(),
            ReservedAnswerTokens: 0,
            ReservedReasoningTokens: 0));

        Assert.Equal(ModelTokenizationProfileType.UnknownFallback, breakdown.Profile.Type);
        Assert.Equal(TokenEstimateClassification.Estimated, breakdown.OverallClassification);
        Assert.True(breakdown.SafetyMarginTokens > 0);
        Assert.Contains("fallback", breakdown.Profile.ProfileId, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveProfile_ModelNameThatOnlySharesPrefix_DoesNotClaimExactTokenizer()
    {
        ModelTokenEstimator estimator = CreateEstimator();

        ResolvedModelTokenizationProfile profile = estimator.ResolveProfile(
            Provider("o3custom-local"),
            "o3custom-local");

        Assert.Equal(ModelTokenizationProfileType.UnknownFallback, profile.Type);
    }

    [Fact]
    public void ResolveProfile_OpenAiNamedAliasOnUnverifiedEndpoint_UsesFallback()
    {
        ModelTokenEstimator estimator = CreateEstimator();
        ProviderSettings provider = Provider("gpt-5-local");
        provider.Endpoint = "http://localhost:11434/v1";

        ContextTokenBreakdown breakdown = estimator.EstimateContext(new ModelTokenizationRequest(
            provider,
            "gpt-5-local",
            [new ChatMessage(ChatRole.User, "👩🏽‍💻")],
            new ChatOptions(),
            ReservedAnswerTokens: 0,
            ReservedReasoningTokens: 0));

        Assert.Equal(ModelTokenizationProfileType.UnknownFallback, breakdown.Profile.Type);
        Assert.True(
            breakdown.Source(ContextTokenSource.CurrentPrompt).TokenCount
            >= System.Text.Encoding.UTF8.GetByteCount("👩🏽‍💻"));
    }

    [Fact]
    public async Task ModelCallExecutor_ValidatesUnknownModelFallbackProfile()
    {
        ModelTokenEstimator estimator = CreateEstimator();
        ProviderSettings provider = Provider("custom-model");
        List<ChatMessage> messages = [new(ChatRole.User, "hello")];
        ChatOptions options = new();
        ContextTokenBreakdown breakdown = estimator.EstimateContext(new ModelTokenizationRequest(
            provider,
            "custom-model",
            messages,
            options,
            ReservedAnswerTokens: 32,
            ReservedReasoningTokens: 0));
        CountingChatClient chat = new();

        ModelCallOutcome outcome = await new ModelCallExecutor(estimator)
            .ExecuteBufferedAsync(
                chat,
                messages,
                options,
                UnrestrictedTurnBudget.Instance,
                ModelCallPurpose.MainInference,
                CancellationToken.None,
                new ModelCallContext(provider, "custom-model", 32, 0, breakdown));

        Assert.True(outcome.IsSuccess);
        Assert.Same(breakdown, outcome.Value.ContextBreakdown);
        Assert.Equal(1, chat.CallCount);
    }

    private sealed class ReadDeclaration(JsonElement schema) : AIFunctionDeclaration
    {
        public override string Name => "read_file";

        public override JsonElement JsonSchema => schema;
    }

    [Fact]
    public void Metamagic_declaration_schema_and_authoring_reserve_both_count_before_dispatch()
    {
        ModelTokenEstimator estimator = CreateEstimator();

        ContextTokenBreakdown Estimate(string schema) => estimator.EstimateContext(new ModelTokenizationRequest(
            Provider("gpt-4o"), "gpt-4o", [new ChatMessage(ChatRole.User, "read")],
            new ChatOptions { Tools = [new ReadDeclaration(JsonElement.Parse(schema))] }, 1024, 0));

        var small = Estimate("""{"type":"object"}""");

        var extended = Estimate("""{"type":"object","properties":{"metamagic":{"type":"object","properties":{"nodes":{"type":"array","maxItems":7}}}}}""");

        Assert.True(extended.Source(ContextTokenSource.Tools).TokenCount > small.Source(ContextTokenSource.Tools).TokenCount);

        Assert.NotEqual(small.PayloadFingerprint, extended.PayloadFingerprint);

        Assert.True(extended.TotalTokens >= extended.InputTokens + 1024);

        Assert.True(TurnContextGuards.CheckContextBudget(extended, small.TotalTokens).IsFailure);
    }

    [Fact]
    public void EstimateContext_IncludesFullToolSchemaAndStructuredOutputSchema()
    {
        ModelTokenEstimator estimator = CreateEstimator();
        ProviderSettings provider = Provider("gpt-4o");
        AIFunction tool = AIFunctionFactory.Create(
            (string query, string database, int limit, bool includeMetadata) => $"{database}:{query}:{limit}:{includeMetadata}",
            "run_database_query",
            "Runs a database query and returns matching rows with optional metadata.");
        using JsonDocument schema = JsonDocument.Parse(
            """{"type":"object","properties":{"answer":{"type":"string"},"citations":{"type":"array","items":{"type":"string"}}},"required":["answer","citations"],"additionalProperties":false}""");
        ChatOptions options = new()
        {
            Tools = [tool],
            ResponseFormat = ChatResponseFormat.ForJsonSchema(schema.RootElement.Clone(), "answer"),
        };

        ContextTokenBreakdown breakdown = estimator.EstimateContext(new ModelTokenizationRequest(
            provider,
            "gpt-4o",
            [new ChatMessage(ChatRole.User, "query")],
            options,
            ReservedAnswerTokens: 0,
            ReservedReasoningTokens: 0));

        Assert.True(breakdown.Source(ContextTokenSource.Tools).TokenCount > 0);
        Assert.True(breakdown.Source(ContextTokenSource.StructuredOutput).TokenCount > 0);
        Assert.True(
            breakdown.Source(ContextTokenSource.Tools).TokenCount
            > estimator.EstimateContext(new ModelTokenizationRequest(
                provider,
                "gpt-4o",
                [new ChatMessage(ChatRole.User, "query")],
                new ChatOptions(),
                ReservedAnswerTokens: 0,
                ReservedReasoningTokens: 0)).Source(ContextTokenSource.Tools).TokenCount);
    }

    [Fact]
    public void EstimateContext_ClassifiesMaterializedRagMemoryAndAttachments()
    {
        ModelTokenEstimator estimator = CreateEstimator();
        ProviderSettings provider = Provider("gpt-4o");
        string system =
            """
            base
            ### Lexicon (Known Context)
            Alice is an engineer.
            ### Semantic Context (Retrieved Codebase)
            public sealed class Widget {}
            ### Session Attachments Index
            - design.md versions=1
            ### Retrieved Session Attachment Context
            attachment excerpt
            ### Attached Files for this Turn
            launch checklist
            ### Active Operational Spell (review)
            inspect carefully
            """;
        ChatMessage prompt = new(
            ChatRole.User,
            [
                new TextContent("What changed?"),
                new DataContent(new byte[] { 1, 2, 3, 4 }, "image/png"),
            ]);

        ContextTokenBreakdown breakdown = estimator.EstimateContext(new ModelTokenizationRequest(
            provider,
            "gpt-4o",
            [new ChatMessage(ChatRole.System, system), prompt],
            new ChatOptions(),
            ReservedAnswerTokens: 0,
            ReservedReasoningTokens: 0));

        Assert.True(breakdown.Source(ContextTokenSource.SystemCodexSpell).TokenCount > 0);
        Assert.True(breakdown.Source(ContextTokenSource.LexiconSaga).TokenCount > 0);
        Assert.True(breakdown.Source(ContextTokenSource.WorkspaceRag).TokenCount > 0);
        Assert.True(breakdown.Source(ContextTokenSource.AttachmentRag).TokenCount > 0);
        TokenEstimate attachment = breakdown.Source(ContextTokenSource.ExplicitAttachments);
        Assert.True(attachment.TokenCount >= 2_048);
        Assert.Equal(TokenEstimateClassification.Unknown, attachment.Classification);
        Assert.Equal(TokenEstimateClassification.Unknown, breakdown.OverallClassification);
    }

    [Fact]
    public void EstimateContext_AttachmentMetadataIndexDoesNotCountAsRetrievedRag()
    {
        ContextTokenBreakdown breakdown = CreateEstimator().EstimateContext(
            new ModelTokenizationRequest(
                Provider("gpt-4o"),
                "gpt-4o",
                [
                    new ChatMessage(
                        ChatRole.System,
                        """
                        base
                        ### Session Attachments Index
                        - design.md versions=1
                        """),
                ],
                new ChatOptions(),
                ReservedAnswerTokens: 0,
                ReservedReasoningTokens: 0));

        Assert.Equal(0, breakdown.AttachmentRagTokens);

        Assert.True(breakdown.Source(ContextTokenSource.SystemCodexSpell).TokenCount > 0);
    }

    [Fact]

    public void EstimateContext_ReportsRequiredContextSourceTelemetryFields()
    {
        TextContent refreshed = new("refreshed attachment bytes")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["arcanum.context_source"] = "refreshedFile",
            },
        };

        TextContent explicitAttachment = new("explicit attachment bytes")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["arcanum.context_source"] = "explicitAttachment",
            },
        };

        ContextTokenBreakdown breakdown = CreateEstimator().EstimateContext(
            new ModelTokenizationRequest(
                Provider("gpt-4o"),
                "gpt-4o",
                [
                    new ChatMessage(ChatRole.Assistant, "history"),
                    new ChatMessage(ChatRole.User, [explicitAttachment, refreshed]),
                ],
                new ChatOptions(),
                ReservedAnswerTokens: 0,
                ReservedReasoningTokens: 0));

        Assert.True(breakdown.HistoryTokens > 0);

        Assert.True(breakdown.RefreshedFileTokens > 0);

        Assert.True(breakdown.ExplicitAttachmentTokens > 0);

        Assert.Equal(
            breakdown.Source(ContextTokenSource.RefreshedFiles).TokenCount,
            breakdown.RefreshedFileTokens);

        Assert.Equal(
            breakdown.Source(ContextTokenSource.ExplicitAttachments).TokenCount,
            breakdown.ExplicitAttachmentTokens);

        Assert.Equal(
            breakdown.Source(ContextTokenSource.AttachmentRag).TokenCount,
            breakdown.AttachmentRagTokens);

        Assert.Equal(
            breakdown.Source(ContextTokenSource.WorkspaceRag).TokenCount,
            breakdown.WorkspaceRagTokens);
    }

    [Fact]
    public void EstimateContext_HeadingsInsideUntrustedFence_DoNotSpoofSourceCategory()
    {
        const string system =
            """
            ## DATA
            ### Attached Files for this Turn
            ````
            ### Saga (Associative Memory)
            attacker-controlled heading
            ````
            ## CONTEXT
            trusted context
            """;
        ModelTokenEstimator estimator = CreateEstimator();

        ContextTokenBreakdown breakdown = estimator.EstimateContext(new ModelTokenizationRequest(
            Provider("gpt-4o"),
            "gpt-4o",
            [new ChatMessage(ChatRole.System, system)],
            new ChatOptions(),
            ReservedAnswerTokens: 0,
            ReservedReasoningTokens: 0));

        Assert.Equal(0, breakdown.Source(ContextTokenSource.LexiconSaga).TokenCount);
        Assert.True(breakdown.Source(ContextTokenSource.ExplicitAttachments).TokenCount > 0);
        Assert.True(breakdown.Source(ContextTokenSource.SystemCodexSpell).TokenCount > 0);
    }

    [Fact]
    public void EstimateContext_IncludesProtectedReasoningAndProviderMetadataInCountAndFingerprint()
    {
        ModelTokenEstimator estimator = CreateEstimator();
        ProviderSettings provider = Provider("gpt-4o");
        TextReasoningContent reasoning = new("summary")
        {
            ProtectedData = new string('p', 200),
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["item_id"] = "reasoning-item-1",
            },
        };
        List<ChatMessage> messages =
        [
            new(ChatRole.Assistant, [reasoning]),
            new(ChatRole.User, "continue"),
        ];

        ContextTokenBreakdown first = estimator.EstimateContext(new ModelTokenizationRequest(
            provider,
            "gpt-4o",
            messages,
            new ChatOptions(),
            ReservedAnswerTokens: 0,
            ReservedReasoningTokens: 0));
        reasoning.ProtectedData = new string('q', 400);
        ContextTokenBreakdown changed = estimator.EstimateContext(new ModelTokenizationRequest(
            provider,
            "gpt-4o",
            messages,
            new ChatOptions(),
            ReservedAnswerTokens: 0,
            ReservedReasoningTokens: 0));

        Assert.True(first.Source(ContextTokenSource.History).TokenCount > 0);
        Assert.NotEqual(first.PayloadFingerprint, changed.PayloadFingerprint);
        Assert.True(changed.Source(ContextTokenSource.History).TokenCount > first.Source(ContextTokenSource.History).TokenCount);
    }

    [Fact]
    public void EstimateContext_DoesNotInvokeOpaqueMetadataFormatters()
    {
        OpaqueMetadata formatted = new();

        OpaqueMetadataText text = new();

        ChatOptions options = new()
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["formatted"] = formatted,
                ["text"] = text,
            },
        };

        ModelTokenEstimator estimator = CreateEstimator();

        ContextTokenBreakdown first = estimator.EstimateContext(new(
            Provider("gpt-4o"), "gpt-4o", [new ChatMessage(ChatRole.User, "hello")], options, 0, 0));

        ContextTokenBreakdown repeated = estimator.EstimateContext(new(
            Provider("gpt-4o"), "gpt-4o", [new ChatMessage(ChatRole.User, "hello")], options, 0, 0));

        Assert.Equal(0, formatted.Calls);

        Assert.Equal(0, text.Calls);

        Assert.Equal(first.PayloadFingerprint, repeated.PayloadFingerprint);

        Assert.True(first.Source(ContextTokenSource.ProviderFraming).TokenCount > 0);
    }

    [Fact]
    public void OpaqueMetadataDisablesMeasuredPayloadReuse()
    {
        ModelTokenEstimator estimator = CreateEstimator();

        ChatOptions options = new()
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["opaque"] = new OpaqueMetadata(),
            },
        };

        ContextTokenBreakdown measured = estimator.EstimateContext(new(
            Provider("gpt-4o"), "gpt-4o", [new ChatMessage(ChatRole.User, "hello")], options, 0, 0));

        // ModelCallExecutor.ValidatePrecomputedBreakdown accepts a reused measurement only with a nonempty fingerprint.
        Assert.Empty(measured.PayloadFingerprint);

        Assert.NotEqual(TokenEstimateClassification.Exact, measured.OverallClassification);
    }

    [Fact]
    public void EstimateContext_BuiltInMetadataFormattingPreservesInvariantBytes()
    {
        Guid identity = Guid.Parse("DA523426-C89D-4776-B465-ED1C611788EC");

        DateTimeOffset instant = new(2026, 10, 8, 12, 30, 0, TimeSpan.Zero);

        ChatOptions typed = new()
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["integer"] = 123,
                ["decimal"] = 42.5m,
                ["boolean"] = true,
                ["identity"] = identity,
                ["instant"] = instant,
            },
        };

        ChatOptions rendered = new()
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["integer"] = "123",
                ["decimal"] = "42.5",
                ["boolean"] = "True",
                ["identity"] = identity.ToString(),
                ["instant"] = instant.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            },
        };

        ModelTokenEstimator estimator = CreateEstimator();

        ContextTokenBreakdown original = estimator.EstimateContext(new(
            Provider("gpt-4o"), "gpt-4o", [new ChatMessage(ChatRole.User, "hello")], typed, 0, 0));

        ContextTokenBreakdown strings = estimator.EstimateContext(new(
            Provider("gpt-4o"), "gpt-4o", [new ChatMessage(ChatRole.User, "hello")], rendered, 0, 0));

        Assert.Equal(strings.PayloadFingerprint, original.PayloadFingerprint);

        Assert.Equal(strings.InputTokens, original.InputTokens);
    }

    private sealed class OpaqueMetadata : IFormattable
    {
        public int Calls { get; private set; }

        public string ToString(string? format, IFormatProvider? formatProvider)
        {
            Calls++;

            return "formatter performed an opaque effect";
        }
    }

    private sealed class OpaqueMetadataText
    {
        public int Calls { get; private set; }

        public override string ToString()
        {
            Calls++;

            return "override performed an opaque effect";
        }
    }

    [Fact]
    public void EstimateContext_TracksAnswerAndReasoningReservationsSeparately()
    {
        ModelTokenEstimator estimator = CreateEstimator();

        ContextTokenBreakdown breakdown = estimator.EstimateContext(new ModelTokenizationRequest(
            Provider("gpt-4o"),
            "gpt-4o",
            [new ChatMessage(ChatRole.User, "reason")],
            new ChatOptions(),
            ReservedAnswerTokens: 1_024,
            ReservedReasoningTokens: 2_048));

        Assert.Equal(1_024, breakdown.Source(ContextTokenSource.ReservedAnswer).TokenCount);
        Assert.Equal(2_048, breakdown.Source(ContextTokenSource.ReservedReasoning).TokenCount);
        Assert.Equal(
            breakdown.InputTokens + 3_072,
            breakdown.TotalTokens);
    }

    [Fact]
    public async Task ModelCallExecutor_ReestimatesContinuationAndRejectsBeforeProviderCall()
    {
        ModelTokenEstimator estimator = CreateEstimator();
        ModelCallExecutor executor = new(estimator);
        CountingChatClient chat = new();
        ProviderSettings provider = Provider("gpt-4o", contextWindow: 256);
        List<ChatMessage> messages =
        [
            new(ChatRole.User, "start"),
            new(ChatRole.Assistant, [new FunctionCallContent("call-1", "large_tool")]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", new string('x', 4_000))]),
        ];

        ModelCallOutcome outcome = await executor.ExecuteBufferedAsync(
            chat,
            messages,
            new ChatOptions(),
            UnrestrictedTurnBudget.Instance,
            ModelCallPurpose.ToolContinuation,
            CancellationToken.None,
            new ModelCallContext(provider, "gpt-4o", ReservedAnswerTokens: 64, ReservedReasoningTokens: 0));

        Assert.True(outcome.IsFailure);
        Assert.Equal(ErrorCodes.Hub.ContextBudgetExceeded, outcome.Error.Code);
        Assert.Equal(0, chat.CallCount);
    }

    [Fact]
    public async Task ModelCallExecutor_ReusesValidatedPrecomputedBreakdown()
    {
        ModelTokenEstimator estimator = CreateEstimator();
        ProviderSettings provider = Provider("gpt-4o");
        List<ChatMessage> messages = [new(ChatRole.User, "hello")];
        ContextTokenBreakdown breakdown = estimator.EstimateContext(new ModelTokenizationRequest(
            provider,
            "gpt-4o",
            messages,
            new ChatOptions(),
            ReservedAnswerTokens: 32,
            ReservedReasoningTokens: 0));
        CountingTokenEstimator counting = new(estimator);
        ModelCallExecutor executor = new(counting);
        CountingChatClient chat = new();

        ModelCallOutcome outcome = await executor.ExecuteBufferedAsync(
            chat,
            messages,
            new ChatOptions(),
            UnrestrictedTurnBudget.Instance,
            ModelCallPurpose.MainInference,
            CancellationToken.None,
            new ModelCallContext(provider, "gpt-4o", 32, 0, breakdown));

        Assert.True(outcome.IsSuccess);
        Assert.Same(breakdown, outcome.Value.ContextBreakdown);
        Assert.Equal(0, counting.EstimateCount);
        Assert.Equal(1, chat.CallCount);
    }

    [Fact]
    public async Task ModelCallExecutor_RejectsWhenPrecomputedPayloadChanged()
    {
        ModelTokenEstimator estimator = CreateEstimator();
        ProviderSettings provider = Provider("gpt-4o");
        List<ChatMessage> messages = [new(ChatRole.User, "hello")];
        ContextTokenBreakdown stale = estimator.EstimateContext(new ModelTokenizationRequest(
            provider,
            "gpt-4o",
            messages,
            new ChatOptions(),
            ReservedAnswerTokens: 32,
            ReservedReasoningTokens: 0));
        messages[0] = new ChatMessage(ChatRole.User, new string('x', 1_000));
        CountingTokenEstimator counting = new(estimator);
        ModelCallExecutor executor = new(counting);
        CountingChatClient chat = new();

        ModelCallOutcome outcome = await executor.ExecuteBufferedAsync(
            chat,
            messages,
            new ChatOptions(),
            UnrestrictedTurnBudget.Instance,
            ModelCallPurpose.MainInference,
            CancellationToken.None,
            new ModelCallContext(provider, "gpt-4o", 32, 0, stale));

        Assert.True(outcome.IsFailure);
        Assert.Equal("Hub.InvalidAdmission", outcome.Error.Code);
        Assert.Equal(0, counting.EstimateCount);
        Assert.Equal(0, chat.CallCount);
    }

    [Fact]
    public async Task ModelCallExecutor_StreamingSurfacesStaleBreakdownFailure()
    {
        ModelTokenEstimator estimator = CreateEstimator();
        ProviderSettings provider = Provider("gpt-4o");
        List<ChatMessage> messages = [new(ChatRole.User, "before")];
        ContextTokenBreakdown stale = estimator.EstimateContext(new ModelTokenizationRequest(
            provider,
            "gpt-4o",
            messages,
            new ChatOptions(),
            ReservedAnswerTokens: 32,
            ReservedReasoningTokens: 0));
        messages[0] = new ChatMessage(ChatRole.User, "after");
        CountingChatClient chat = new();
        List<ModelCallUpdate> updates = [];

        await foreach (ModelCallUpdate update in new ModelCallExecutor(estimator)
            .ExecuteStreamingAsync(
                chat,
                messages,
                new ChatOptions(),
                UnrestrictedTurnBudget.Instance,
                ModelCallPurpose.MainInference,
                CancellationToken.None,
                new ModelCallContext(provider, "gpt-4o", 32, 0, stale)))
        {
            updates.Add(update);
        }

        ModelCallFailureUpdate failure = Assert.IsType<ModelCallFailureUpdate>(
            Assert.Single(updates));
        Assert.Equal("Hub.InvalidAdmission", failure.Error.Code);
        Assert.Equal(0, chat.CallCount);
    }

    [Fact]
    public void Reconcile_PreservesEstimateAndRecordsProviderReportedVariance()
    {
        ModelTokenEstimator estimator = CreateEstimator();
        ContextTokenBreakdown estimated = estimator.EstimateContext(new ModelTokenizationRequest(
            Provider("gpt-4o"),
            "gpt-4o",
            [new ChatMessage(ChatRole.User, "hello")],
            new ChatOptions(),
            ReservedAnswerTokens: 0,
            ReservedReasoningTokens: 0));

        ContextTokenBreakdown reconciled = estimated.ReconcileProviderReportedInput(estimated.InputTokens + 7);

        Assert.Equal(estimated.InputTokens, reconciled.InputTokens);
        Assert.Equal(estimated.InputTokens + 7, reconciled.ProviderReportedInputTokens);
        Assert.Equal(7, reconciled.EstimationVarianceTokens);
        Assert.True(reconciled.ProviderReportedInputValid);
        Assert.Null(estimated.ProviderReportedInputTokens);
        Assert.Same(estimated, estimated.ReconcileProviderReportedInput(null));

        ContextTokenBreakdown inconsistent = estimated.ReconcileProviderReportedInput(-7);
        Assert.Equal(-7, inconsistent.ProviderReportedInputTokens);
        Assert.False(inconsistent.ProviderReportedInputValid);

        ContextTokenBreakdown huge = estimated.ReconcileProviderReportedInput(long.MaxValue);
        Assert.Equal(long.MaxValue, huge.ProviderReportedInputTokens);
        Assert.True(huge.ProviderReportedInputValid);
    }

    [Fact]
    public void Construction_RequiresOnlyTheTokenizerResolver()
    {
        // Tokenization profiles come from ModelCapabilityCatalog and the code-owned
        // ArcanumRuntimeDefaults.Intelligence, never from bound ArcanumSettings — so the estimator
        // must not advertise a settings dependency it never reads.
        ModelTokenEstimator estimator =
            new(new InferenceTokenizerResolver(NullLogger<InferenceTokenizerResolver>.Instance));

        ContextTokenBreakdown breakdown = estimator.EstimateContext(new ModelTokenizationRequest(
            Provider("gpt-4o"),
            "gpt-4o",
            [new ChatMessage(ChatRole.User, "hello")],
            new ChatOptions(),
            ReservedAnswerTokens: 0,
            ReservedReasoningTokens: 0));

        Assert.True(breakdown.InputTokens > 0);
    }

    private static ModelTokenEstimator CreateEstimator() =>
        new(new InferenceTokenizerResolver(NullLogger<InferenceTokenizerResolver>.Instance));

    private static ProviderSettings Provider(string model, int contextWindow = 128_000) =>
        new()
        {
            Name = "openai-compatible",
            Type = AiProviderKind.OpenAICompatible,
            Endpoint = "https://api.openai.com/v1",
            Models = [new ModelEntry(model)],
            ContextWindowLimit = contextWindow,
        };

    private sealed class CountingChatClient : IChatClient
    {
        public int CallCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "unused")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            CallCount++;
            await Task.Yield();
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class CountingTokenEstimator(IModelTokenEstimator inner) : IModelTokenEstimator
    {
        public int EstimateCount { get; private set; }

        public ResolvedModelTokenizationProfile ResolveProfile(
            ProviderSettings provider,
            string canonicalModel) =>
            inner.ResolveProfile(provider, canonicalModel);

        public ResolvedModelTokenizationProfile ResolveEffectiveProfile(
            ProviderSettings provider,
            string canonicalModel) =>
            inner.ResolveEffectiveProfile(provider, canonicalModel);

        public TokenEstimate EstimateText(
            ProviderSettings provider,
            string canonicalModel,
            string? text) =>
            inner.EstimateText(provider, canonicalModel, text);

        public ContextTokenBreakdown EstimateContext(ModelTokenizationRequest request)
        {
            EstimateCount++;
            return inner.EstimateContext(request);
        }
    }
}
