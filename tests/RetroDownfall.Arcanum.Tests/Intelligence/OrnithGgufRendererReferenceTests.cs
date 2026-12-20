using System.Text.Json;
using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class OrnithGgufRendererReferenceTests
{
    private const string Model = "fixture:renderer";

    private const string Digest = OllamaQwenTokenizer.OrnithGgufManifestDigest;

    private static ProviderSettings Provider() => new()
    {
        Name = "ollama",
        Type = AiProviderKind.OpenAICompatible,
        Endpoint = "http://127.0.0.1:11434/v1",
        LocalRuntimeId = "test-ollama",
        LoadedOllamaModel = new(Model, Digest),
        Models = [Model],
        ContextWindowLimit = 262_144,
    };

    private static InferenceTokenizerResolver Resolver() =>
        OfflineOllamaTokenizer.Create(Model, Digest, OllamaQwenTokenizer.OrnithGgufEncodingId);

    // Both sides use one offline counter. The independent reference is the rendered text,
    // including tool markup and escaping. These tests do not calibrate a model vocabulary.
    [Theory]
    [InlineData("plain", "inputs.json", "outputs.jsonl")]
    [InlineData("tool_definition", "inputs.json", "outputs.jsonl")]
    [InlineData("sequential", "inputs.json", "outputs.jsonl")]
    [InlineData("parallel", "inputs.json", "outputs.jsonl")]
    [InlineData("reasoning", "inputs.json", "reasoning-projected-output.jsonl")]
    [InlineData("schema_array", "adversarial-inputs.json", "adversarial-outputs.jsonl")]
    [InlineData("description_escaping", "adversarial-inputs.json", "adversarial-outputs.jsonl")]
    [InlineData("nested_array", "adversarial-inputs.json", "adversarial-outputs.jsonl")]
    [InlineData("coding_catalog", "coding-catalog-input.json", "coding-catalog-output.jsonl")]
    public void Offline_budget_covers_the_independently_rendered_request(string name, string inputs, string outputs)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "TestData", "Intelligence", "OrnithGgufReference");

        JsonElement fixture = JsonElement.Parse(File.ReadAllText(Path.Combine(directory, inputs))).EnumerateArray()
            .Single(entry => entry.GetProperty("name").GetString() == name);

        string outputName = name == "reasoning" ? "reasoning_projected_by_ollama" : name;

        string prompt = File.ReadLines(Path.Combine(directory, outputs)).Select(line => JsonElement.Parse(line))
            .Single(entry => entry.GetProperty("name").GetString() == outputName)
            .GetProperty("prompt").GetString()!;

        ChatMessage[] messages = fixture.GetProperty("messages").EnumerateArray().Select(Message).ToArray();

        ChatOptions options = new();

        if (fixture.TryGetProperty("tools", out var tools))
        {
            options.Tools = tools.EnumerateArray().Select(tool =>
            {
                JsonElement function = tool.GetProperty("function");

                return (AITool)new ReferenceTool(
                    function.GetProperty("parameters"),
                    function.GetProperty("description").GetString()!,
                    function.GetProperty("name").GetString()!);
            }).ToArray();
        }

        ProviderSettings provider = Provider();

        InferenceTokenizerResolver resolver = Resolver();

        InferenceTextCounter counter = Assert.IsType<InferenceTextCounter>(resolver.TryResolveInstalledOllama(provider, Model));

        ContextTokenBreakdown breakdown = new ModelTokenEstimator(resolver).EstimateContext(new(provider, Model, messages, options, 0, 0));

        Assert.Equal(OllamaQwenTokenizer.OrnithGgufEncodingId, breakdown.Profile.TokenizerId);

        Assert.False(breakdown.Profile.UsesUtf8ByteFloor);

        Assert.True(breakdown.InputTokens >= counter.CountTokens(prompt));

        if (options.Tools is { Count: > 0 })
        {
            string catalog = prompt.Split("<tools>\n", StringSplitOptions.None)[1].Split("\n</tools>", StringSplitOptions.None)[0];

            Assert.True(breakdown.ToolCatalogTokens >= counter.CountTokens(catalog));
        }
        else
        {
            Assert.Equal(0, breakdown.ToolCatalogTokens);
        }
    }

    private static ChatMessage Message(JsonElement message)
    {
        ChatRole role = new(message.GetProperty("role").GetString()!);

        string? content = message.GetProperty("content").GetString();

        if (role == ChatRole.Tool)
        {
            return new(role, [new FunctionResultContent(message.GetProperty("tool_call_id").GetString()!, content)]);
        }

        List<AIContent> parts = [];

        if (message.TryGetProperty("reasoning_content", out var reasoning))
        {
            parts.Add(new TextReasoningContent(reasoning.GetString()));
        }

        if (content is not null) parts.Add(new TextContent(content));

        if (message.TryGetProperty("tool_calls", out var calls))
        {
            foreach (var call in calls.EnumerateArray())
            {
                var function = call.GetProperty("function");

                var arguments = JsonElement.Parse(function.GetProperty("arguments").GetString()!).EnumerateObject()
                    .ToDictionary(property => property.Name, property => (object?)property.Value, StringComparer.Ordinal);

                parts.Add(new FunctionCallContent(call.GetProperty("id").GetString()!, function.GetProperty("name").GetString()!, arguments));
            }
        }

        return new(role, parts);
    }

    [Fact]
    public void Whole_floats_in_nested_arguments_are_billed_at_the_expanded_decimal_width()
    {
        var provider = Provider();

        var resolver = Resolver();

        var counter = Assert.IsType<InferenceTextCounter>(resolver.TryResolveInstalledOllama(provider, Model));

        var estimator = new ModelTokenEstimator(resolver);

        int Exchange(string values)
        {
            ChatMessage[] messages =
            [
                new(ChatRole.User, "Inspect the index."),
                new(ChatRole.Assistant, [new FunctionCallContent("call-0", "read_file",
                    new Dictionary<string, object?> { ["values"] = JsonElement.Parse(values) })]),
                new(ChatRole.Tool, [new FunctionResultContent("call-0", "complete")]),
            ];

            var budget = estimator.EstimateContext(new(provider, Model, messages, new(), 0, 0));

            Assert.False(budget.Profile.UsesUtf8ByteFloor);

            return budget.ToolExchangeTokens;
        }

        const string expanded = "[1000000000000000000.0, -1000000000000000000.0]";

        Assert.Equal(counter.CountTokens(expanded) - counter.CountTokens("[]"), Exchange("[1e18,-1e18]") - Exchange("[]"));
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, null, true)]
    public void Qualified_estimate_requires_tool_schemas_without_strict_rewriting(bool optionsStrict, bool? toolStrict, bool usesFallback)
    {
        using JsonDocument schema = JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}}}""");

        ProviderSettings provider = Provider();

        ChatOptions options = new()
        {
            Tools = [new ReferenceTool(schema.RootElement, strict: toolStrict)],
            AdditionalProperties = new() { ["strict"] = optionsStrict },
        };

        InferenceTokenizerResolver resolver = Resolver();

        ContextTokenBreakdown breakdown = new ModelTokenEstimator(resolver).EstimateContext(new(provider, Model,
            [new ChatMessage(ChatRole.User, "Inspect the index.")], options, 0, 0));

        Assert.Equal(usesFallback, breakdown.Profile.UsesUtf8ByteFloor);
        Assert.Equal(usesFallback ? "ollamaUnsupportedRequest" : null, breakdown.FallbackReason);
    }

    private sealed class ReferenceTool(JsonElement schema, string description = "Read a source file.", string name = "read_file", bool? strict = null) : AIFunctionDeclaration
    {
        public override string Name => name;

        public override string Description => description;

        public override JsonElement JsonSchema => schema;
        public override IReadOnlyDictionary<string, object?> AdditionalProperties =>
            strict.HasValue ? new Dictionary<string, object?> { ["strict"] = strict.Value } : base.AdditionalProperties;
    }
}
