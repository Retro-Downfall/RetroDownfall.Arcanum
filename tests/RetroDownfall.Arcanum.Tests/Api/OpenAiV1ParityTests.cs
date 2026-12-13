using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using RetroDownfall.Arcanum.Api.Intelligence.OpenAi;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Tests.Fixtures;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Api;

[Collection("ApiHost")]
public sealed class OpenAiV1ParityTests
{
    private readonly ArcanumWebApplicationFactory _factory;

    public OpenAiV1ParityTests(ArcanumWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [SkippableFact]
    public async Task PostChatCompletions_Buffered_SurfacesServerToolCalls()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        _factory.FakeIntelligence.NextFailure = null;

        _factory.FakeIntelligence.NextStreamToolCalls = null;

        _factory.FakeIntelligence.NextText = "done";

        _factory.FakeIntelligence.NextToolCalls =
        [
            new PromptToolCall("call-1", "get_time", "{}"),
        ];

        _factory.FakeIntelligence.NextFinishReason = "stop";

        HttpClient client = _factory.CreateAuthenticatedClient();

        string payload = """
            {
              "model": "mistral:latest",
              "messages": [
                { "role": "user", "content": "hello" }
              ]
            }
            """;

        HttpResponseMessage response = await client.PostAsync(
            "/v1/chat/completions",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string json = await response.Content.ReadAsStringAsync();

        OpenAiChatResponse? body = JsonSerializer.Deserialize(json, ArcanumJsonContext.Default.OpenAiChatResponse);

        Assert.NotNull(body);

        OpenAiToolCall[]? toolCalls = body.Choices[0].Message.ToolCalls;

        Assert.NotNull(toolCalls);

        OpenAiToolCall toolCall = Assert.Single(toolCalls);

        Assert.StartsWith("call_", toolCall.Id, StringComparison.Ordinal);

        Assert.Equal("function", toolCall.Type);

        Assert.Equal("get_time", toolCall.Function.Name);

        Assert.Equal("{}", toolCall.Function.Arguments);

        Assert.Equal("stop", body.Choices[0].FinishReason);
    }

    [SkippableFact]
    public async Task PostChatCompletions_Buffered_MapsFinishReason()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        _factory.FakeIntelligence.NextText = "truncated";

        _factory.FakeIntelligence.NextFinishReason = "length";

        HttpClient client = _factory.CreateAuthenticatedClient();

        string payload = """
            {
              "model": "mistral:latest",
              "messages": [
                { "role": "user", "content": "hello" }
              ]
            }
            """;

        HttpResponseMessage response = await client.PostAsync(
            "/v1/chat/completions",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string json = await response.Content.ReadAsStringAsync();

        OpenAiChatResponse? body = JsonSerializer.Deserialize(json, ArcanumJsonContext.Default.OpenAiChatResponse);

        Assert.NotNull(body);

        Assert.Equal("length", body.Choices[0].FinishReason);
    }

    [SkippableFact]
    public async Task PostChatCompletions_PreInferenceFailure_ReturnsOpenAiEnvelope()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        _factory.FakeIntelligence.NextFailure = new Error("Hub.Model", "model resolution failed");

        HttpClient client = _factory.CreateAuthenticatedClient();

        string payload = """
            {
              "model": "mistral:latest",
              "messages": [
                { "role": "user", "content": "hello" }
              ]
            }
            """;

        HttpResponseMessage response = await client.PostAsync(
            "/v1/chat/completions",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        string json = await response.Content.ReadAsStringAsync();

        OpenAiErrorResponse? body = JsonSerializer.Deserialize(json, ArcanumJsonContext.Default.OpenAiErrorResponse);

        Assert.NotNull(body);

        Assert.Equal("model_not_found", body.Error.Code);

        Assert.Equal("api_error", body.Error.Type);

        _factory.FakeIntelligence.NextFailure = null;
    }

    [SkippableFact]
    public async Task PostChatCompletions_Buffered_PassesAuditContextWithRequestType()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        _factory.FakeIntelligence.NextFailure = null;

        _factory.FakeIntelligence.NextToolCalls = null;

        _factory.FakeIntelligence.NextText = "done";

        HttpClient client = _factory.CreateAuthenticatedClient();

        string payload = """
            {
              "model": "mistral:latest",
              "messages": [
                { "role": "user", "content": "hello" }
              ]
            }
            """;

        HttpResponseMessage response = await client.PostAsync(
            "/v1/chat/completions",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        InferenceAuditContext? auditContext = _factory.FakeIntelligence.LastAuditContext;

        Assert.NotNull(auditContext);

        Assert.Equal("v1-completion", auditContext.RequestType);
    }

    [SkippableFact]
    public async Task PostChatCompletions_Streaming_PassesAuditContextWithRequestType()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        _factory.FakeIntelligence.NextFailure = null;

        _factory.FakeIntelligence.NextToolCalls = null;

        _factory.FakeIntelligence.NextStreamToolCalls = null;

        _factory.FakeIntelligence.NextText = "streamed";

        HttpClient client = _factory.CreateAuthenticatedClient();

        string payload = """
            {
              "model": "mistral:latest",
              "stream": true,
              "messages": [
                { "role": "user", "content": "hello" }
              ]
            }
            """;

        HttpResponseMessage response = await client.PostAsync(
            "/v1/chat/completions",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        _ = await response.Content.ReadAsStringAsync();

        InferenceAuditContext? auditContext = _factory.FakeIntelligence.LastAuditContext;

        Assert.NotNull(auditContext);

        Assert.Equal("v1-completion", auditContext.RequestType);
    }

    [SkippableFact]
    public async Task PostChatCompletions_Streaming_IncludeUsageFalse_EndsWithChoiceOnlyTerminalChunk()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        ChatCompletionUsage usage = new(11, 7, 18, CachedTokens: 3, ReasoningTokens: 2);

        _factory.FakeIntelligence.NextStreamEvents =
        [
            new IntelligenceEvent(IntelligenceEventType.Token, string.Empty, "streamed answer"),
            new IntelligenceEvent(
                IntelligenceEventType.Result,
                "streamed answer",
                "18",
                usage,
                FinishReason: "length"),
        ];

        HttpClient client = _factory.CreateAuthenticatedClient();

        string payload = """
            {
              "model": "mistral:latest",
              "stream": true,
              "stream_options": { "include_usage": false },
              "messages": [
                { "role": "user", "content": "hello" }
              ]
            }
            """;

        HttpResponseMessage response = await client.PostAsync(
            "/v1/chat/completions",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string sseBody = await response.Content.ReadAsStringAsync();
        List<OpenAiChatChunk> chunks = ParseSseChunks(sseBody);
        OpenAiChatChunk terminal = chunks[^1];
        OpenAiChatStreamChoice terminalChoice = Assert.Single(terminal.Choices);

        Assert.Equal("length", terminalChoice.FinishReason);
        Assert.Null(terminalChoice.Delta.Role);
        Assert.Null(terminalChoice.Delta.Content);
        Assert.Null(terminalChoice.Delta.ToolCalls);
        Assert.Null(terminal.Usage);
        Assert.All(chunks, static chunk => Assert.Null(chunk.Usage));
        Assert.EndsWith("data: [DONE]\n\n", sseBody.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);

        _factory.FakeIntelligence.NextStreamEvents = null;
    }

    [SkippableFact]
    public async Task PostChatCompletions_Streaming_IncludeUsageTrue_EmitsSeparateChoicesEmptyUsageChunk()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        ChatCompletionUsage usage = new(11, 7, 18, CachedTokens: 3, ReasoningTokens: 2);

        _factory.FakeIntelligence.NextStreamEvents =
        [
            new IntelligenceEvent(IntelligenceEventType.ProviderCall, string.Empty)
            {
                ProviderCall = new ProviderCallProgress("native-only-provider-id", ProviderCallPhase.Started, 0),
            },
            new IntelligenceEvent(IntelligenceEventType.Token, string.Empty, "streamed answer"),
            new IntelligenceEvent(IntelligenceEventType.ProviderCall, string.Empty)
            {
                ProviderCall = new ProviderCallProgress("native-only-provider-id", ProviderCallPhase.Completed, 100,
                    FinishReason: "length", Usage: new ProviderCallUsage(8, 3, null, null, null)),
            },
            new IntelligenceEvent(
                IntelligenceEventType.Result,
                "streamed answer",
                "18",
                usage,
                FinishReason: "length"),
        ];

        HttpClient client = _factory.CreateAuthenticatedClient();

        string payload = """
            {
              "model": "mistral:latest",
              "stream": true,
              "stream_options": { "include_usage": true },
              "messages": [
                { "role": "user", "content": "hello" }
              ]
            }
            """;

        HttpResponseMessage response = await client.PostAsync(
            "/v1/chat/completions",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string sseBody = await response.Content.ReadAsStringAsync();
        List<OpenAiChatChunk> chunks = ParseSseChunks(sseBody);
        OpenAiChatChunk terminal = chunks[^2];
        OpenAiChatStreamChoice terminalChoice = Assert.Single(terminal.Choices);
        OpenAiChatChunk usageOnly = chunks[^1];

        Assert.Equal("length", terminalChoice.FinishReason);
        Assert.Null(terminalChoice.Delta.Role);
        Assert.Null(terminalChoice.Delta.Content);
        Assert.Null(terminalChoice.Delta.ToolCalls);
        Assert.Null(terminal.Usage);
        Assert.Empty(usageOnly.Choices);
        Assert.Equal(usage, usageOnly.Usage);
        Assert.DoesNotContain("providerCall", sseBody, StringComparison.Ordinal);
        Assert.DoesNotContain("native-only-provider-id", sseBody, StringComparison.Ordinal);
        Assert.Single(chunks, static chunk => chunk.Usage is not null);
        Assert.EndsWith("data: [DONE]\n\n", sseBody.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);

        _factory.FakeIntelligence.NextStreamEvents = null;
    }

    [SkippableFact]
    public async Task PostChatCompletions_Streaming_EmitsToolCallDeltasWithChunkedArguments()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        _factory.FakeIntelligence.NextFailure = null;

        _factory.FakeIntelligence.NextToolCalls = null;

        _factory.FakeIntelligence.NextText = "final answer";

        _factory.FakeIntelligence.NextFinishReason = "stop";

        string longArguments = JsonSerializer.Serialize(new
        {
            command = "ls -la",
            note = new string('x', 80),
        }, AdHocJson.Options);

        _factory.FakeIntelligence.NextStreamToolCalls =
        [
            new IntelligenceToolCallEvent("call-abc", "execute_command", longArguments, Index: 0),
        ];

        HttpClient client = _factory.CreateAuthenticatedClient();

        string payload = """
            {
              "model": "mistral:latest",
              "stream": true,
              "messages": [
                { "role": "user", "content": "run ls" }
              ]
            }
            """;

        HttpResponseMessage response = await client.PostAsync(
            "/v1/chat/completions",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string sseBody = await response.Content.ReadAsStringAsync();

        // Server-executed tool RESULTS are never surfaced on /v1 — only the call itself.
        Assert.DoesNotContain("toolResult", sseBody, StringComparison.OrdinalIgnoreCase);

        List<OpenAiChatChunk> chunks = ParseSseChunks(sseBody);

        List<OpenAiStreamToolCall> toolCallDeltas = chunks
            .SelectMany(static c => c.Choices)
            .Select(static c => c.Delta.ToolCalls)
            .Where(static tc => tc is { Length: > 0 })
            .SelectMany(static tc => tc!)
            .ToList();

        Assert.True(toolCallDeltas.Count > 1, "Expected the arguments string to be split across multiple deltas, not sent as one JSON blob.");

        // First delta carries id/type/name plus the first argument fragment.
        OpenAiStreamToolCall first = toolCallDeltas[0];

        Assert.StartsWith("call_", first.Id, StringComparison.Ordinal);

        Assert.Equal("function", first.Type);

        Assert.Equal("execute_command", first.Function?.Name);

        // Every delta (including the first) must carry `index`, and it must be stable across the
        // whole call.
        Assert.All(toolCallDeltas, d => Assert.Equal(0, d.Index));

        // Subsequent deltas carry only `function.arguments` — no id/type/name repeated.
        Assert.All(toolCallDeltas.Skip(1), d =>
        {
            Assert.Null(d.Id);

            Assert.Null(d.Type);

            Assert.Null(d.Function?.Name);
        });

        Assert.All(
            toolCallDeltas,
            static delta => Assert.InRange(delta.Function?.Arguments?.Length ?? 0, 1, 40));

        string reassembledArguments = string.Concat(toolCallDeltas.Select(static d => d.Function?.Arguments ?? string.Empty));

        Assert.Equal(longArguments, reassembledArguments);

        _factory.FakeIntelligence.NextStreamToolCalls = null;
    }

    /// <summary>
    /// The hub numbers tool calls per round, so two calls from a multi-round loop can both arrive with
    /// <c>Index: 0</c>. The /v1 stream numbers them for the whole response instead: an OpenAI SDK
    /// accumulates deltas by <c>index</c>, and two distinct calls under one index would be merged into one.
    /// </summary>
    [SkippableFact]
    public async Task PostChatCompletions_Streaming_ToolCallIndexesAreMonotonicAcrossCalls()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        _factory.FakeIntelligence.NextFailure = null;

        _factory.FakeIntelligence.NextToolCalls = null;

        _factory.FakeIntelligence.NextText = "final answer";

        _factory.FakeIntelligence.NextFinishReason = "stop";

        const string firstArguments = "{\"first\":true}";

        const string secondArguments = "{\"second\":true}";

        _factory.FakeIntelligence.NextStreamToolCalls =
        [
            new IntelligenceToolCallEvent("call-one", "note_tool", firstArguments, Index: 0),
            new IntelligenceToolCallEvent("call-two", "note_tool", secondArguments, Index: 0),
        ];

        HttpClient client = _factory.CreateAuthenticatedClient();

        string payload = """
            {
              "model": "mistral:latest",
              "stream": true,
              "messages": [
                { "role": "user", "content": "note twice" }
              ]
            }
            """;

        try
        {
            HttpResponseMessage response = await client.PostAsync(
                "/v1/chat/completions",
                new StringContent(payload, Encoding.UTF8, "application/json"));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            List<OpenAiStreamToolCall> toolCallDeltas = ParseSseChunks(await response.Content.ReadAsStringAsync())
                .SelectMany(static c => c.Choices)
                .Select(static c => c.Delta.ToolCalls)
                .Where(static tc => tc is { Length: > 0 })
                .SelectMany(static tc => tc!)
                .ToList();

            Assert.Equal([0, 1], toolCallDeltas.Select(static delta => delta.Index).Distinct().Order());

            string[] ids = [.. toolCallDeltas.Where(static delta => delta.Id is not null).Select(static delta => delta.Id!)];

            Assert.Equal(2, ids.Distinct().Count());

            Assert.Equal(
                firstArguments,
                string.Concat(toolCallDeltas.Where(static delta => delta.Index == 0).Select(static delta => delta.Function?.Arguments)));

            Assert.Equal(
                secondArguments,
                string.Concat(toolCallDeltas.Where(static delta => delta.Index == 1).Select(static delta => delta.Function?.Arguments)));
        }
        finally
        {
            _factory.FakeIntelligence.NextStreamToolCalls = null;
        }
    }

    [SkippableFact]
    public async Task PostChatCompletions_Streaming_NeverSplitsAToolCallArgumentSurrogatePair()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        _factory.FakeIntelligence.NextFailure = null;

        _factory.FakeIntelligence.NextToolCalls = null;

        _factory.FakeIntelligence.NextText = "final answer";

        _factory.FakeIntelligence.NextFinishReason = "stop";

        // "{\"note\":\"" is 9 UTF-16 units, so 30 filler characters put the emoji's high surrogate at
        // index 39 and its low surrogate at index 40 — straddling the 40-unit chunk boundary. A raw
        // slice hands the first delta a lone high surrogate, which the Utf8JsonWriter replaces with
        // U+FFFD, and an accumulating OpenAI SDK reassembles arguments that no longer parse.
        string arguments = "{\"note\":\"" + new string('x', 30) + "\U0001F600" + new string('y', 30) + "\"}";

        Assert.True(char.IsHighSurrogate(arguments[39]), "Test data no longer straddles the chunk boundary.");

        _factory.FakeIntelligence.NextStreamToolCalls =
        [
            new IntelligenceToolCallEvent("call-surrogate", "note_tool", arguments, Index: 0),
        ];

        HttpClient client = _factory.CreateAuthenticatedClient();

        string payload = """
            {
              "model": "mistral:latest",
              "stream": true,
              "messages": [
                { "role": "user", "content": "note it" }
              ]
            }
            """;

        HttpResponseMessage response = await client.PostAsync(
            "/v1/chat/completions",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string sseBody = await response.Content.ReadAsStringAsync();

        List<OpenAiStreamToolCall> toolCallDeltas = ParseSseChunks(sseBody)
            .SelectMany(static c => c.Choices)
            .Select(static c => c.Delta.ToolCalls)
            .Where(static tc => tc is { Length: > 0 })
            .SelectMany(static tc => tc!)
            .ToList();

        Assert.All(
            toolCallDeltas,
            static delta => Assert.InRange(delta.Function?.Arguments?.Length ?? 0, 1, 40));

        string reassembled = string.Concat(toolCallDeltas.Select(static d => d.Function?.Arguments ?? string.Empty));

        Assert.Equal(arguments, reassembled);

        Assert.DoesNotContain('�', reassembled);

        _factory.FakeIntelligence.NextStreamToolCalls = null;
    }

    [SkippableFact]
    public async Task PostChatCompletions_ReplaysClientSuppliedToolCallTranscript()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        _factory.FakeIntelligence.NextFailure = null;

        _factory.FakeIntelligence.NextStreamToolCalls = null;

        _factory.FakeIntelligence.NextToolCalls = null;

        _factory.FakeIntelligence.NextFinishReason = null;

        _factory.FakeIntelligence.NextText = "The command completed successfully.";

        HttpClient client = _factory.CreateAuthenticatedClient();

        // Simulates a client replaying a full transcript: the assistant's prior tool_calls message
        // (exactly the shape PostChatCompletions_Buffered_SurfacesServerToolCalls proved Arcanum
        // returns) plus the matching tool result, then a new user follow-up.
        string payload = """
            {
              "model": "mistral:latest",
              "messages": [
                { "role": "system", "content": "You are a helpful assistant." },
                { "role": "user", "content": "What time is it?" },
                {
                  "role": "assistant",
                  "content": null,
                  "tool_calls": [
                    {
                      "id": "call_abc123def456abc123def456",
                      "type": "function",
                      "function": { "name": "get_time", "arguments": "{}" }
                    }
                  ]
                },
                { "role": "tool", "tool_call_id": "call_abc123def456abc123def456", "content": "2026-07-06T00:00:00Z" },
                { "role": "user", "content": "Thanks!" }
              ]
            }
            """;

        HttpResponseMessage response = await client.PostAsync(
            "/v1/chat/completions",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        PingRequest? lastRequest = _factory.FakeIntelligence.LastRequest;

        Assert.NotNull(lastRequest);

        List<CoreChatMessage>? mapped = lastRequest.StatelessMessages;

        Assert.NotNull(mapped);

        CoreChatMessage assistantMessage = Assert.Single(
            mapped,
            static m => string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase));

        Assert.NotNull(assistantMessage.ToolCalls);

        CoreToolCall toolCall = Assert.Single(assistantMessage.ToolCalls);

        Assert.Equal("call_abc123def456abc123def456", toolCall.Id);

        Assert.Equal("get_time", toolCall.Name);

        Assert.Equal("{}", toolCall.ArgumentsJson);

        CoreChatMessage toolMessage = Assert.Single(
            mapped,
            static m => string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase));

        Assert.Equal("call_abc123def456abc123def456", toolMessage.ToolCallId);

        Assert.Equal("2026-07-06T00:00:00Z", toolMessage.Content);
    }

    /// <summary>
    /// Phase 2 performance verification (plan §"Performance verification (Phase 2)") — a bounded
    /// concurrency smoke check standing in for a full sustained load test (not practical against an
    /// in-memory <c>TestServer</c>/<see cref="FakeIntelligenceProvider"/> host): confirms the new
    /// tool-call SSE bridge does not serialize, deadlock, or leak shared state across concurrent
    /// streaming requests.
    /// </summary>
    [SkippableFact]
    public async Task PostChatCompletions_Streaming_HandlesConcurrentRequestsWithToolCalls()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        _factory.FakeIntelligence.NextFailure = null;

        _factory.FakeIntelligence.NextToolCalls = null;

        _factory.FakeIntelligence.NextText = "concurrent answer";

        _factory.FakeIntelligence.NextFinishReason = "stop";

        _factory.FakeIntelligence.NextStreamToolCalls =
        [
            new IntelligenceToolCallEvent("call-x", "get_local_system_time", "{}", Index: 0),
        ];

        const int concurrency = 50;

        HttpClient client = _factory.CreateAuthenticatedClient();

        string payload = """
            {
              "model": "mistral:latest",
              "stream": true,
              "messages": [ { "role": "user", "content": "what time is it" } ]
            }
            """;

        async Task<bool> RunOneAsync()
        {
            using HttpResponseMessage response = await client.PostAsync(
                "/v1/chat/completions",
                new StringContent(payload, Encoding.UTF8, "application/json"));

            if (response.StatusCode != HttpStatusCode.OK)
            {
                return false;
            }

            string body = await response.Content.ReadAsStringAsync();

            List<OpenAiChatChunk> chunks = ParseSseChunks(body);

            bool sawToolCall = chunks.Any(static c => c.Choices.Any(static ch => ch.Delta.ToolCalls is { Length: > 0 }));

            bool sawDone = body.Contains("[DONE]", StringComparison.Ordinal);

            return sawToolCall && sawDone;
        }

        Stopwatch stopwatch = Stopwatch.StartNew();

        Task<bool>[] tasks = [.. Enumerable.Range(0, concurrency).Select(_ => RunOneAsync())];

        bool[] results = await Task.WhenAll(tasks);

        stopwatch.Stop();

        Assert.All(results, Assert.True);

        // Sanity budget, not a hard perf SLA — just confirms concurrent SSE tool-call streaming
        // doesn't pathologically serialize or hang.
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(30),
            $"Concurrent streaming took {stopwatch.Elapsed}, expected well under 30s for {concurrency} in-memory TestServer requests.");

        _factory.FakeIntelligence.NextStreamToolCalls = null;
    }

    [SkippableFact]
    public async Task PostChatCompletions_WithIdempotencyKey_SecondRequestReplaysWithoutReExecuting()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        _factory.FakeIntelligence.NextFailure = null;

        _factory.FakeIntelligence.NextToolCalls = null;

        _factory.FakeIntelligence.NextStreamToolCalls = null;

        _factory.FakeIntelligence.NextFinishReason = "stop";

        _factory.FakeIntelligence.NextText = "first-answer";

        int before = _factory.FakeIntelligence.ExecutePromptCallCount;

        string key = $"test-key-{Guid.NewGuid():N}";

        HttpClient client = _factory.CreateAuthenticatedClient();

        string payload = """
            {
              "model": "mistral:latest",
              "messages": [
                { "role": "user", "content": "idempotent chat completion" }
              ]
            }
            """;

        async Task<HttpResponseMessage> SendAsync()
        {
            HttpRequestMessage req = new(HttpMethod.Post, "/v1/chat/completions")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };

            req.Headers.Add("Idempotency-Key", key);

            return await client.SendAsync(req);
        }

        HttpResponseMessage firstResponse = await SendAsync();

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);

        string firstBody = await firstResponse.Content.ReadAsStringAsync();

        Assert.Equal(before + 1, _factory.FakeIntelligence.ExecutePromptCallCount);

        _factory.FakeIntelligence.NextText = "second-answer-should-never-be-seen";

        HttpResponseMessage secondResponse = await SendAsync();

        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);

        string secondBody = await secondResponse.Content.ReadAsStringAsync();

        Assert.Equal(firstBody, secondBody);

        Assert.Equal(before + 1, _factory.FakeIntelligence.ExecutePromptCallCount);
    }

    private static List<OpenAiChatChunk> ParseSseChunks(string sseBody)
    {
        List<OpenAiChatChunk> chunks = [];

        foreach (string rawLine in sseBody.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');

            if (!line.StartsWith("data: ", StringComparison.Ordinal))
            {
                continue;
            }

            string payload = line["data: ".Length..];

            if (payload == "[DONE]")
            {
                continue;
            }

            OpenAiChatChunk? chunk = JsonSerializer.Deserialize(payload, ArcanumJsonContext.Default.OpenAiChatChunk);

            if (chunk is not null)
            {
                chunks.Add(chunk);
            }
        }

        return chunks;
    }
}
