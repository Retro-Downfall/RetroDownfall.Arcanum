using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class OrnithGgufRendererReferenceTests
{
    private const string Model = "ornith1.5:122b";
    private const string Digest = "6ae936bc186a0c5cdcbb7c1b4268a34979610cba71eed44529b73d1c4cf0c2db";

    // Counts independently rendered and tokenized using the official Ollama 0.40.22
    // native llama.cpp b13085 library, with the installed model's vocabulary only.
    [SkippableTheory]
    [InlineData("plain", 28, 700)]
    [InlineData("tool_definition", 289, 1400)]
    [InlineData("sequential", 473, 2000)]
    [InlineData("parallel", 461, 2000)]
    // The OpenAI request carries reasoning, but Ollama drops it before llama-server renders.
    [InlineData("reasoning", 312, 1500)]
    public void Qualified_estimate_covers_native_renderer_fixture(string fixture, int measured, int maximum)
    {
        Skip.IfNot(global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_GGUF") == "1",
            "Set ARCANUM_TEST_OLLAMA_GGUF=1 to use the installed Ornith GGUF vocabulary without contacting Ollama.");

        InferenceTokenizerResolver resolver = new(NullLogger<InferenceTokenizerResolver>.Instance);
        Assert.Equal(Digest, resolver.FindQualifiedOllamaManifestDigest(Model));
        ProviderSettings provider = new()
        {
            Name = "ollama",
            Type = AiProviderKind.OpenAICompatible,
            Endpoint = "http://127.0.0.1:11434/v1",
            LocalRuntimeId = "test-ollama",
            LoadedOllamaModel = new(Model, Digest),
            Models = [Model],
            ContextWindowLimit = 262_144,
        };
        using JsonDocument schema = JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"},"options":{"type":"object"}},"required":["path"]}""");
        using JsonDocument nested = JsonDocument.Parse("""{"label":"<>& café 😀","lines":[1,2]}""");
        AIFunctionDeclaration tool = new ReferenceTool(schema.RootElement);
        List<ChatMessage> messages =
        [
            new(ChatRole.System, "Inspect source code and answer accurately."),
            new(ChatRole.User, "What changed in the index?"),
        ];
        FunctionCallContent Call(int i) => new($"call-{i}", "read_file", new Dictionary<string, object?>
        {
            ["path"] = $"src/{(i == 0 ? "a" : "b")}.py",
            ["options"] = nested.RootElement.Clone(),
        });
        ChatMessage Result(int i) => new(ChatRole.Tool, [new FunctionResultContent($"call-{i}",
            "def rebuild(items):\n    return [x for x in items if x.visible]  # café 😀\n")]);
        if (fixture == "sequential")
        {
            messages.Add(new(ChatRole.Assistant, [Call(0)]));
            messages.Add(Result(0));
            messages.Add(new(ChatRole.Assistant, [Call(1)]));
            messages.Add(Result(1));
        }
        else if (fixture == "parallel")
        {
            messages.Add(new(ChatRole.Assistant, [Call(0), Call(1)]));
            messages.Add(Result(0));
            messages.Add(Result(1));
        }
        else if (fixture == "reasoning")
        {
            messages.Add(new(ChatRole.Assistant, [new TextReasoningContent("First check both files, including café and 😀."),
                new TextContent("The index is rebuilt.")]));
            messages.Add(new(ChatRole.User, "Explain it."));
        }

        ChatOptions options = fixture == "plain" ? new() : new() { Tools = [tool] };
        ContextTokenBreakdown breakdown = new ModelTokenEstimator(resolver).EstimateContext(new(provider, Model, messages, options, 0, 0));
        Assert.False(breakdown.Profile.UsesUtf8ByteFloor);
        Assert.InRange(breakdown.InputTokens, measured, maximum);
    }

    [SkippableTheory]
    [InlineData("schema_array", 9280)]
    [InlineData("description_escaping", 6256)]
    [InlineData("nested_array", 9304)]
    [InlineData("whole_float_arguments", 21808)]
    public void Qualified_estimate_covers_renderer_json_expansion(string fixture, int measured)
    {
        Skip.IfNot(global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_GGUF") == "1",
            "Set ARCANUM_TEST_OLLAMA_GGUF=1 to use the installed Ornith GGUF vocabulary without contacting Ollama.");

        InferenceTokenizerResolver resolver = new(NullLogger<InferenceTokenizerResolver>.Instance);
        Assert.Equal(Digest, resolver.FindQualifiedOllamaManifestDigest(Model));
        ProviderSettings provider = new()
        {
            Name = "ollama", Type = AiProviderKind.OpenAICompatible, Endpoint = "http://127.0.0.1:11434/v1",
            LocalRuntimeId = "test-ollama", LoadedOllamaModel = new(Model, Digest), Models = [Model],
            ContextWindowLimit = 262_144,
        };
        // Go's tool argument JSON parser remarshal turns each 1e18 into the full integer
        // before passing it to the pinned llama.cpp renderer. The fixture measures that projection.
        bool wholeFloats = fixture == "whole_float_arguments";

        string values = "[" + string.Join(',', wholeFloats ? Enumerable.Repeat("1e18", 1024) : Enumerable.Repeat("1", 3000)) + "]";
        string schemaText = fixture == "schema_array"
            ? "{\"type\":\"object\",\"properties\":{\"values\":{\"type\":\"array\",\"items\":{\"enum\":" + values + "}}}}"
            : "{\"type\":\"object\"}";
        using JsonDocument schema = JsonDocument.Parse(schemaText);
        using JsonDocument arguments = JsonDocument.Parse(values);
        string description = fixture == "description_escaping" ? string.Concat(Enumerable.Repeat("\"\\", 3000)) : "Read a source file.";
        List<ChatMessage> messages =
        [
            new(ChatRole.System, "Inspect source code and answer accurately."),
            new(ChatRole.User, "What changed in the index?"),
        ];
        if (fixture == "nested_array" || wholeFloats)
        {
            messages.Add(new(ChatRole.Assistant, [new FunctionCallContent("call-0", "read_file",
                new Dictionary<string, object?> { ["values"] = arguments.RootElement.Clone() })]));
            messages.Add(new(ChatRole.Tool, [new FunctionResultContent("call-0", "complete")]));
        }

        ChatOptions options = new() { Tools = [new ReferenceTool(schema.RootElement, description)] };
        ContextTokenBreakdown breakdown = new ModelTokenEstimator(resolver).EstimateContext(new(provider, Model, messages, options, 0, 0));
        Assert.False(breakdown.Profile.UsesUtf8ByteFloor);
        Assert.InRange(breakdown.InputTokens, measured, measured * 3 / 2);
    }

    [SkippableFact]
    public void Qualified_estimate_stays_close_to_native_count_for_a_coding_tool_catalog()
    {
        Skip.IfNot(global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_GGUF") == "1",
            "Set ARCANUM_TEST_OLLAMA_GGUF=1 to use the installed Ornith GGUF vocabulary without contacting Ollama.");

        using JsonDocument reference = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "TestData", "Intelligence", "OrnithGgufReference", "coding-catalog-input.json")));

        JsonElement fixture = reference.RootElement[0];

        ChatMessage[] messages = fixture.GetProperty("messages").EnumerateArray()
            .Select(message => new ChatMessage(new ChatRole(message.GetProperty("role").GetString()!),
                message.GetProperty("content").GetString()))
            .ToArray();

        ChatOptions options = new()
        {
            Tools = fixture.GetProperty("tools").EnumerateArray().Select(tool =>
            {
                JsonElement function = tool.GetProperty("function");

                return (AITool)new ReferenceTool(
                    function.GetProperty("parameters"),
                    function.GetProperty("description").GetString()!,
                    function.GetProperty("name").GetString()!);
            }).ToArray(),
        };

        ProviderSettings provider = new()
        {
            Name = "ollama", Type = AiProviderKind.OpenAICompatible, Endpoint = "http://127.0.0.1:11434/v1",
            LocalRuntimeId = "test-ollama", LoadedOllamaModel = new(Model, Digest), Models = [Model],
            ContextWindowLimit = 262_144,
        };

        InferenceTokenizerResolver resolver = new(NullLogger<InferenceTokenizerResolver>.Instance);

        ContextTokenBreakdown breakdown = new ModelTokenEstimator(resolver).EstimateContext(new(provider, Model, messages, options, 0, 0));

        Assert.Equal(OllamaQwenTokenizer.OrnithGgufEncodingId, breakdown.Profile.TokenizerId);
        Assert.InRange(breakdown.InputTokens, 3_014, 4_521);
    }

    [SkippableTheory]
    [InlineData(false, null, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, null, true)]
    public void Qualified_estimate_requires_tool_schemas_without_strict_rewriting(bool optionsStrict, bool? toolStrict, bool usesFallback)
    {
        Skip.IfNot(global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_GGUF") == "1",
            "Set ARCANUM_TEST_OLLAMA_GGUF=1 to use the installed Ornith GGUF vocabulary without contacting Ollama.");

        using JsonDocument schema = JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}}}""");

        ProviderSettings provider = new()
        {
            Name = "ollama", Type = AiProviderKind.OpenAICompatible, Endpoint = "http://127.0.0.1:11434/v1",
            LocalRuntimeId = "test-ollama", LoadedOllamaModel = new(Model, Digest), Models = [Model],
            ContextWindowLimit = 262_144,
        };

        ChatOptions options = new()
        {
            Tools = [new ReferenceTool(schema.RootElement, strict: toolStrict)],
            AdditionalProperties = new() { ["strict"] = optionsStrict },
        };

        InferenceTokenizerResolver resolver = new(NullLogger<InferenceTokenizerResolver>.Instance);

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
