using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class OrnithGgufReasoningAccountingTests
{
    private const string Model = "ornith1.5:122b";

    [SkippableFact]
    public void Native_gguf_budget_excludes_reasoning_omitted_by_Ollamas_runner_projection()
    {
        Skip.IfNot(global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_GGUF") == "1",
            "Set ARCANUM_TEST_OLLAMA_GGUF=1 to use the installed vocabulary without contacting Ollama.");

        ProviderSettings provider = new()
        {
            Name = "ollama",
            Type = AiProviderKind.OpenAICompatible,
            Endpoint = "http://127.0.0.1:11434/v1",
            LocalRuntimeId = "test-ollama",
            LoadedOllamaModel = new(Model, OllamaQwenTokenizer.OrnithGgufManifestDigest),
            ContextWindowLimit = 262_144,
        };

        ModelTokenEstimator estimator = new(new InferenceTokenizerResolver(NullLogger<InferenceTokenizerResolver>.Instance));

        string largeReasoning = new('7', 28_000);

        ContextTokenBreakdown Measure(ProviderSettings effectiveProvider, params AIContent[] assistantContent)
        {
            ChatMessage[] messages =
            [
                new(ChatRole.User, "Inspect the file."),
                new(ChatRole.Assistant, [.. assistantContent, new FunctionCallContent("read-1", "read_file")]),
                new(ChatRole.Tool, [new FunctionResultContent("read-1", "source evidence")]),
            ];

            return estimator.EstimateContext(new(effectiveProvider, Model, messages, new(), 0, 0));
        }

        ContextTokenBreakdown baseline = Measure(provider, new TextContent("I will inspect it."));

        ContextTokenBreakdown withReasoning = Measure(provider, new TextContent("I will inspect it."), new TextReasoningContent(largeReasoning));

        Assert.Equal(OllamaQwenTokenizer.OrnithGgufEncodingId, withReasoning.Profile.TokenizerId);
        Assert.Equal(baseline.InputTokens, withReasoning.InputTokens);

        ContextTokenBreakdown withVisibleText = Measure(provider, new TextContent(largeReasoning));

        Assert.True(withVisibleText.InputTokens > 28_000);

        ProviderSettings unverified = provider with { LoadedOllamaModel = null };

        Assert.True(Measure(unverified, new TextReasoningContent(largeReasoning)).InputTokens > 28_000);
    }
}
