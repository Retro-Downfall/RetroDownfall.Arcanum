using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Api.Security;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Infrastructure.Repositories;
using RetroDownfall.Arcanum.Tests.Fixtures;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Api;

[Collection("ApiHost")]
public sealed class MetamagicQualificationEndpointTests
{
    private const string ModeKey = "ARCANUM_METAMAGIC_QUALIFICATION";
    private const string WorkspaceKey = "ARCANUM_METAMAGIC_QUALIFICATION_WORKSPACE";
    private const string Model = "metamagic-fixture";
    private const string ReadyPath = "docs/ready.txt";
    private const string ResultPath = "docs/result.txt";
    private const string Ready = "ready";
    private const string Prompt = "Read line 1 of docs/ready.txt. Only if that read succeeds, read line 1 of docs/result.txt and return exactly that line.";
    private const string Correction = "Do not read another file. Return exactly STEERED.";

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Guarded_read_omits_a_physical_inference_request_with_the_same_reads_and_answer(bool streaming)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        string marker = Guid.NewGuid().ToString("N");

        RunObservation ordinary = await RunAsync(null, streaming, marker);

        AssertSuccessful(ordinary, marker, 3);
        Assert.False(ordinary.AdvertisedProposal);

        RunObservation retained = await RunAsync("retained", streaming, marker);

        AssertSuccessful(retained, marker, 3);
        Assert.True(retained.AdvertisedProposal);

        RunObservation guarded = await RunAsync("guarded", streaming, marker);

        AssertSuccessful(guarded, marker, 2);
        Assert.True(guarded.AdvertisedProposal);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_or_incomplete_predecessor_withholds_the_guarded_read(bool shortRange)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        string marker = Guid.NewGuid().ToString("N");

        RunObservation guarded = await RunAsync("guarded", streaming: true, marker,
            writeReady: shortRange, predecessorEndLine: shortRange ? 2 : 1);

        Assert.True(guarded.AdvertisedProposal);
        Assert.Equal("predecessor failed", guarded.Answer);
        Assert.Equal(2, guarded.Requests.Count);
        Assert.Equal([ReadyPath], guarded.Requests[^1].ReadPaths);
        Assert.All(guarded.Requests, request => Assert.DoesNotContain(marker, request.Body, StringComparison.Ordinal));
        Assert.Equal(2, guarded.Entries.Count(EntryIsTool));
        Assert.Single(guarded.Entries, entry => entry.Role == "assistant" && entry.Content == guarded.Answer);
    }

    [SkippableFact]
    public async Task Missing_successor_cannot_produce_the_independently_expected_answer()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        string marker = Guid.NewGuid().ToString("N");

        RunObservation run = await RunAsync("guarded", streaming: true, marker, writeResult: false);

        Assert.True(run.AdvertisedProposal);
        Assert.Equal(3, run.Requests.Count);
        Assert.Equal([ReadyPath], run.Requests[1].ReadPaths);
        Assert.Equal([ReadyPath, ResultPath], run.Requests[2].ReadPaths);
        Assert.NotEqual(marker, run.Answer);
        Assert.All(run.Requests, request => Assert.DoesNotContain(marker, request.Body, StringComparison.Ordinal));
        Assert.DoesNotContain(run.Entries, entry => entry.Content.Contains(marker, StringComparison.Ordinal));
    }

    [SkippableTheory]
    [InlineData("version")]
    [InlineData("duplicate")]
    [InlineData("batch")]
    public async Task Malformed_proposal_refuses_the_whole_batch_without_dispatch_or_retransmission(string fault)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        string marker = Guid.NewGuid().ToString("N");

        RunObservation rejected = await RunAsync("guarded", streaming: true, marker, proposalFault: fault);

        Assert.True(rejected.AdvertisedProposal);
        Assert.Equal("Hub.ProviderToolCallInvalid", rejected.Error);
        Assert.Single(rejected.Requests);
        Assert.DoesNotContain(rejected.Entries, EntryIsTool);
        Assert.DoesNotContain(rejected.Entries, entry => entry.Role == "assistant");
    }

    private static bool EntryIsTool(EntryDto entry) =>
        entry.Content.StartsWith("[ToolCall:", StringComparison.Ordinal)
        || entry.Content.StartsWith("[ToolResult:", StringComparison.Ordinal);

    [SkippableFact]
    public async Task Guarded_read_with_an_unconfirmed_capped_result_fences_the_turn()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        RunObservation run = await RunAsync("guarded", streaming: true, Guid.NewGuid().ToString("N"),
            capPredecessor: true);

        Assert.True(run.AdvertisedProposal);
        Assert.Equal(ErrorCodes.Hub.ToolReconciliationRequired, run.Error);
        Assert.Single(run.Requests);
        Assert.DoesNotContain(run.Entries, entry => EntryIsTool(entry)
            && entry.Content.Contains(ResultPath, StringComparison.Ordinal));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unsettled_receipt_or_stop_between_reads_prevents_any_new_work(bool stop)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        string marker = Guid.NewGuid().ToString("N");

        ConfirmationBoundary boundary = new(stop ? BoundaryAction.Stop : BoundaryAction.Lose);

        RunObservation guarded = await RunAsync("guarded", streaming: true, marker, confirmation: boundary);

        Assert.True(guarded.AdvertisedProposal);
        Assert.True(boundary.Reached.Task.IsCompletedSuccessfully);
        Assert.Equal(stop ? ErrorCodes.Hub.InferenceStopped : ErrorCodes.Hub.ToolReconciliationRequired, guarded.Error);
        Assert.Single(guarded.Requests);
        Assert.DoesNotContain(guarded.Entries, entry => (EntryIsTool(entry) && entry.Content.Contains(ResultPath, StringComparison.Ordinal))
            || entry.Content.Contains(marker, StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task Steering_between_reads_retires_the_pending_action_and_admits_the_correction_once()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        string marker = Guid.NewGuid().ToString("N");

        ConfirmationBoundary boundary = new(BoundaryAction.Steer);

        RunObservation guarded = await RunAsync("guarded", streaming: true, marker, confirmation: boundary);

        Assert.True(guarded.AdvertisedProposal);
        Assert.Null(guarded.Error);
        Assert.Equal("STEERED", guarded.Answer);
        Assert.Equal(1, guarded.Continuations);
        Assert.Equal(2, guarded.Requests.Count);
        Assert.DoesNotContain(Correction, guarded.Requests[0].Body, StringComparison.Ordinal);
        Assert.Contains(Correction, guarded.Requests[1].Body, StringComparison.Ordinal);
        Assert.Single(guarded.Entries, entry => entry.Role == "user" && entry.Content == Correction);
        Assert.DoesNotContain(guarded.Entries, entry => (EntryIsTool(entry) && entry.Content.Contains(ResultPath, StringComparison.Ordinal))
            || entry.Content.Contains(marker, StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task Replacing_the_successor_before_admission_restores_the_ordinary_model_continuation()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        string marker = Guid.NewGuid().ToString("N");

        RunObservation guarded = await RunAsync("guarded", streaming: true, marker,
            confirmation: new ConfirmationBoundary(BoundaryAction.Replace));

        Assert.True(guarded.AdvertisedProposal);
        AssertSuccessful(guarded, marker, 3);
    }

    private static void AssertSuccessful(RunObservation run, string marker, int requests)
    {
        Assert.Null(run.Error);
        Assert.Equal(marker, run.Answer);
        Assert.Equal(requests, run.Requests.Count);
        Assert.Empty(run.Requests[0].ReadPaths);

        if (requests == 3)
        {
            Assert.Equal([ReadyPath], run.Requests[1].ReadPaths);
        }

        Assert.All(run.Requests.SkipLast(1), request => Assert.DoesNotContain(marker, request.Body, StringComparison.Ordinal));
        Assert.Equal([ReadyPath, ResultPath], run.Requests[^1].ReadPaths);
        Assert.Equal([Ready, marker], run.Requests[^1].ToolResults.Select(result => result.Trim()).ToArray());

        EntryDto[] exchanges = run.Entries.Reverse().Where(EntryIsTool).ToArray();

        Assert.Equal(4, exchanges.Length);
        Assert.StartsWith("[ToolCall: read_file", exchanges[0].Content, StringComparison.Ordinal);
        Assert.Contains(ReadyPath, exchanges[0].Content, StringComparison.Ordinal);
        Assert.StartsWith("[ToolResult:", exchanges[1].Content, StringComparison.Ordinal);
        Assert.Contains(Ready, exchanges[1].Content, StringComparison.Ordinal);
        Assert.StartsWith("[ToolCall: read_file", exchanges[2].Content, StringComparison.Ordinal);
        Assert.Contains(ResultPath, exchanges[2].Content, StringComparison.Ordinal);
        Assert.StartsWith("[ToolResult:", exchanges[3].Content, StringComparison.Ordinal);
        Assert.Contains(marker, exchanges[3].Content, StringComparison.Ordinal);
        Assert.Single(run.Entries, entry => entry.Role == "assistant" && entry.Content == marker);
        Assert.DoesNotContain(run.Entries, entry => entry.Content.Contains("\"metamagic\"", StringComparison.Ordinal));
    }

    private static async Task<RunObservation> RunAsync(string? mode, bool streaming, string marker,
        bool writeReady = true, int predecessorEndLine = 1, string? proposalFault = null,
        ConfirmationBoundary? confirmation = null, bool capPredecessor = false, bool writeResult = true)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(60));

        CancellationToken ct = deadline.Token;

        using ScriptedTransport provider = new(mode is not null, predecessorEndLine, proposalFault);

        await using ArcanumWebApplicationFactory factory = new();

        string workspace = Path.Combine(factory.TempHome, "conditional-read");

        factory.SettingsOverride = settings => settings with
        {
            DefaultModel = Model,
            Providers = [new ProviderSettings
            {
                Name = "metamagic-fixture",
                Type = AiProviderKind.OpenAICompatible,
                Endpoint = "http://127.0.0.1:11434/v1",
                Models = [new ModelEntry(Model, SupportsTools: true)],
                ContextWindowLimit = 65_536,
            }],
            Features = settings.Features with
            {
                Guild = false,
                Covenant = false,
                Apprentices = false,
                Lexicon = false,
                Reasoning = false,
                WorkspaceChecks = false,
                LongRest = false,
                Embeddings = false,
                Scrying = false,
                CampaignRollups = false,
            },
        };

        factory.ServiceOverrides = services =>
        {
            services.RemoveAll<IArcanumIntelligenceProvider>();
            services.AddScoped<IArcanumIntelligenceProvider>(sp => sp.GetRequiredService<WizardIntelligenceProvider>());
            services.AddHttpClient("OpenAiCompatibleProvider").ConfigurePrimaryHttpMessageHandler(() => provider);

            if (confirmation is not null)
            {
                services.RemoveAll<IToolInvocationStore>();
                services.AddScoped<IToolInvocationStore>(sp => new ConfirmationStore(
                    new SqliteToolInvocationStore(sp.GetRequiredService<IGrimoireOrdinaryConnectionFactory>(),
                        sp.GetRequiredService<TimeProvider>()), confirmation, ct));
            }

            if (mode is not null)
            {
                ServiceDescriptor descriptor = services.Last(d => d.ServiceType == typeof(IConfiguration));

                services.AddSingleton<IConfiguration>(sp =>
                {
                    var original = (IConfiguration)(descriptor.ImplementationInstance ?? descriptor.ImplementationFactory!(sp));
                    return new ConfigurationBuilder().AddConfiguration(original)
                        .AddInMemoryCollection(new Dictionary<string, string?> { [ModeKey] = mode, [WorkspaceKey] = workspace }).Build();
                });
            }
        };

        Directory.CreateDirectory(Path.Combine(workspace, "docs"));

        if (writeReady)
        {
            string ready = capPredecessor ? new string('a', 2 * 1024 * 1024) : Ready;

            await File.WriteAllTextAsync(Path.Combine(workspace, ReadyPath), ready, ct);
        }

        if (writeResult)
        {
            await File.WriteAllTextAsync(Path.Combine(workspace, ResultPath), marker, ct);
        }

        using HttpClient client = factory.CreateAuthenticatedClient();

        using HttpResponseMessage created = await client.PostAsync("/api/sessions", JsonContent.Create(
            new CreateSessionRequest(null, "Guarded native read"), ArcanumJsonContext.Default.CreateSessionRequest), ct);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        Guid sessionId = (await created.Content.ReadFromJsonAsync(ArcanumJsonContext.Default.ApiResponseSessionDetailDto, ct))!.Data!.Id;

        var request = new PingRequest(Prompt, Model: Model, SessionId: sessionId, WorkingDirectory: workspace,
            SkipSpellRouting: true, MaxOutputTokens: 1024);

        using HttpRequestMessage message = new(HttpMethod.Post, streaming ? "/api/intelligence/ping-stream" : "/api/intelligence/ping")
        {
            Content = JsonContent.Create(request, ArcanumJsonContext.Default.PingRequest),
        };

        string idempotencyKey = Guid.NewGuid().ToString("D");

        message.Headers.Add(ArcanumApiHeaders.IdempotencyKey, idempotencyKey);

        using HttpResponseMessage reply = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);

        if (confirmation is { Action: not BoundaryAction.Lose })
        {
            try
            {
                await confirmation.Reached.Task.WaitAsync(ct);

                if (confirmation.Action == BoundaryAction.Replace)
                {
                    string original = Path.Combine(workspace, ResultPath);
                    string replacement = original + ".replacement";
                    await File.WriteAllTextAsync(replacement, marker, ct);
                    File.Move(replacement, original, overwrite: true);
                }
                else
                {
                    Guid workId = Guid.Parse(Assert.Single(reply.Headers.GetValues("X-Arcanum-Work-Id")));

                    using HttpClient control = factory.CreateAuthenticatedClient();

                    if (confirmation.Action == BoundaryAction.Stop)
                    {
                        using HttpResponseMessage stopped = await control.PostAsync($"/api/intelligence/work/{workId:D}/stop", null, ct);
                        Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
                    }
                    else
                    {
                        var correction = new InferenceWorkMessageRequest(Guid.NewGuid(), new PingRequest(Correction));
                        using HttpResponseMessage accepted = await control.PostAsync($"/api/intelligence/work/{workId:D}/messages",
                            JsonContent.Create(correction, ArcanumJsonContext.Default.InferenceWorkMessageRequest), ct);
                        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
                    }
                }
            }
            finally
            {
                confirmation.Release.TrySetResult();
            }
        }

        string response = await reply.Content.ReadAsStringAsync(ct);

        Assert.Null(provider.Failure);
        Assert.True(reply.IsSuccessStatusCode, response);

        string answer;
        string? error = null;
        int continuations = 0;

        if (streaming)
        {
            var frames = response.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonSerializer.Deserialize(line, ArcanumJsonContext.Default.IntelligenceEvent)!).ToArray();

            var terminal = Assert.Single(frames, frame => frame.Type is IntelligenceEventType.Result or IntelligenceEventType.Error);

            continuations = frames.Count(frame => frame.Type == IntelligenceEventType.WorkContinuation);

            if (!capPredecessor && proposalFault is null
                && (confirmation is null || confirmation.Action is BoundaryAction.Steer or BoundaryAction.Replace))
            {
                Assert.True(terminal.Type == IntelligenceEventType.Result, response);

                if (confirmation?.Action != BoundaryAction.Steer)
                {
                    var exchanges = frames.Where(frame => frame.Type is IntelligenceEventType.ToolCall or IntelligenceEventType.ToolResult).ToArray();
                    int expectedTools = writeReady && predecessorEndLine == 1 ? 2 : 1;

                    Assert.Equal(2 * expectedTools, exchanges.Length);

                    for (int index = 0; index < exchanges.Length; index += 2)
                    {
                        Assert.Equal(IntelligenceEventType.ToolCall, exchanges[index].Type);
                        Assert.Equal(IntelligenceEventType.ToolResult, exchanges[index + 1].Type);
                        Assert.Equal(exchanges[index].ToolCall!.CallId, exchanges[index + 1].ToolCall!.CallId);
                    }
                }
            }
            else
            {
                Assert.Equal(IntelligenceEventType.Error, terminal.Type);
                error = terminal.Data;

                if (proposalFault is not null)
                {
                    Assert.DoesNotContain(frames, frame => frame.Type is IntelligenceEventType.ToolCall or IntelligenceEventType.ToolResult);
                }
            }

            answer = string.Concat(frames.Where(frame => frame.Type == IntelligenceEventType.Token).Select(frame => frame.Data));
        }
        else
        {
            var result = JsonSerializer.Deserialize(response, ArcanumJsonContext.Default.ApiResponsePromptResponseDto);

            Assert.True(result!.IsSuccess, response);

            answer = result.Data!.Text;
        }

        if (mode == "guarded" && writeReady && predecessorEndLine == 1 && proposalFault is null && confirmation is null)
        {
            int requests = provider.Requests.Count;

            using HttpRequestMessage retry = new(message.Method, message.RequestUri)
            {
                Content = JsonContent.Create(request, ArcanumJsonContext.Default.PingRequest),
            };

            retry.Headers.Add(ArcanumApiHeaders.IdempotencyKey, idempotencyKey);

            using HttpResponseMessage replay = await client.SendAsync(retry, ct);

            string replayBody = await replay.Content.ReadAsStringAsync(ct);

            if (capPredecessor)
            {
                // There is no committed reply to replay. The original key must still fence work.
                Assert.Contains("\"type\":\"error\"", replayBody, StringComparison.Ordinal);
                Assert.DoesNotContain("\"type\":\"result\"", replayBody, StringComparison.Ordinal);
            }
            else
            {
                Assert.Equal(reply.StatusCode, replay.StatusCode);
                Assert.Equal(response, replayBody);
            }

            Assert.Equal(requests, provider.Requests.Count);
        }

        var entries = await client.GetFromJsonAsync($"/api/sessions/{sessionId:D}/entries",
            ArcanumJsonContext.Default.ApiResponseEntryDtoArray, ct);

        Assert.True(entries!.IsSuccess);

        return new(answer, entries.Data!, provider.Requests.ToArray(), provider.AdvertisedProposal, error, continuations);
    }

    private sealed record RunObservation(string Answer, EntryDto[] Entries, IReadOnlyList<RequestObservation> Requests,
        bool AdvertisedProposal, string? Error, int Continuations);

    private sealed record RequestObservation(string Body, string[] ReadPaths, string[] ToolResults);

    private enum BoundaryAction { Lose, Stop, Steer, Replace }

    private sealed class ConfirmationBoundary(BoundaryAction action)
    {
        public BoundaryAction Action => action;

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ConfirmationStore(SqliteToolInvocationStore store, ConfirmationBoundary boundary, CancellationToken deadline)
        : IToolInvocationStore
    {
        public Task<Result<ToolInvocationEvidence>> PrepareAsync(ToolInvocationKey key, SessionTurnClaimLease? owner, CancellationToken ct) =>
            store.PrepareAsync(key, owner, ct);

        public Task<Result<ToolInvocationDispatch>> AdmitAsync(ToolInvocationKey key, SessionTurnClaimLease? owner, CancellationToken ct) =>
            store.AdmitAsync(key, owner, ct);

        public Task<Result> ReleaseUndispatchedAsync(ToolInvocationKey key, Guid dispatchId, SessionTurnClaimLease? owner, CancellationToken ct) =>
            store.ReleaseUndispatchedAsync(key, dispatchId, owner, ct);

        public async Task<Result> ConfirmAsync(ToolInvocationKey key, Guid resultEntryId, CancellationToken ct)
        {
            boundary.Reached.TrySetResult();

            if (boundary.Action == BoundaryAction.Lose)
            {
                return Result.Failure(new Error(ErrorCodes.Hub.ToolReconciliationRequired, "Fixture confirmation unavailable"));
            }

            await boundary.Release.Task.WaitAsync(deadline);
            return await store.ConfirmAsync(key, resultEntryId, ct);
        }

        public Task<Result<ToolInvocationEvidence?>> ReadAsync(Guid sessionId, Guid receiptId, CancellationToken ct) =>
            store.ReadAsync(sessionId, receiptId, ct);

        public Task<Result<ToolInvocationTurnProgress>> ReadTurnProgressAsync(Guid sessionId, Guid assistantEntryId, CancellationToken ct) =>
            store.ReadTurnProgressAsync(sessionId, assistantEntryId, ct);
    }

    private sealed class ScriptedTransport(bool propose, int predecessorEndLine, string? proposalFault) : HttpMessageHandler
    {
        public List<RequestObservation> Requests { get; } = [];

        public bool AdvertisedProposal { get; private set; }

        public Exception? Failure { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try
            {
                return await RespondAsync(request, ct);
            }
            catch (Exception ex)
            {
                Failure = ex;
                throw;
            }
        }

        private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith("/chat/completions", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);

            string body = await request.Content!.ReadAsStringAsync(ct);

            using var document = JsonDocument.Parse(body);

            JsonElement root = document.RootElement;

            JsonElement[] messages = root.GetProperty("messages").EnumerateArray().ToArray();

            string[] resultIds = messages.Where(IsToolResult).Select(message => message.GetProperty("tool_call_id").GetString()!).ToArray();

            string[] results = messages.Where(IsToolResult).Select(message => message.GetProperty("content").GetString()!).ToArray();

            JsonElement[] calls = messages.Where(message => message.TryGetProperty("tool_calls", out _))
                .SelectMany(message => message.GetProperty("tool_calls").EnumerateArray()).ToArray();

            Assert.Equal(calls.Select(call => call.GetProperty("id").GetString()).ToArray(), resultIds);

            string[] readPaths = calls.Select(ReadPath).ToArray();

            Requests.Add(new(body, readPaths, results));

            JsonObject output = new() { ["role"] = "assistant" };

            string finishReason;

            if (messages.Any(message => message.GetProperty("role").GetString() == "user"
                && message.TryGetProperty("content", out JsonElement content)
                && content.GetRawText().Contains(Correction, StringComparison.Ordinal)))
            {
                output["content"] = "STEERED";
                finishReason = "stop";
            }
            else if (results.Length == 0)
            {
                var tool = Assert.Single(root.GetProperty("tools").EnumerateArray().Select(definition => definition.GetProperty("function")),
                    definition => definition.GetProperty("name").GetString() == "read_file");

                AdvertisedProposal = tool.GetProperty("parameters").GetProperty("properties").TryGetProperty("metamagic", out _);

                // The scripted actor uses the extension only when offered. The retained arm
                // still chooses the second action in a real request through its ordinary loop.
                JsonObject predecessor = ReadCall(ReadyPath, "ready-call", propose && AdvertisedProposal, predecessorEndLine, proposalFault);
                output["tool_calls"] = proposalFault == "batch" && AdvertisedProposal
                    ? new JsonArray(predecessor, ReadCall(ResultPath, "eager-call", includeProposal: false))
                    : new JsonArray(predecessor);
                finishReason = "tool_calls";
            }
            else if (results.Length == 1 && results[0].Trim() == Ready && predecessorEndLine == 1)
            {
                output["tool_calls"] = new JsonArray(ReadCall(ResultPath, "result-call", false));
                finishReason = "tool_calls";
            }
            else
            {
                output["content"] = results.Length == 2 ? results[1].Trim() : "predecessor failed";
                finishReason = "stop";
            }

            bool streaming = root.TryGetProperty("stream", out var stream) && stream.GetBoolean();

            return new(HttpStatusCode.OK)
            {
                Content = ProviderSdkTestTransport.Content(
                    streaming ? StreamReply(output, finishReason) : Reply(output, finishReason, streaming: false),
                    streaming ? "text/event-stream" : "application/json"),
            };
        }

        private static bool IsToolResult(JsonElement message) => message.GetProperty("role").GetString() == "tool";

        private string ReadPath(JsonElement call)
        {
            JsonElement function = call.GetProperty("function");

            Assert.Equal("read_file", function.GetProperty("name").GetString());

            using var arguments = JsonDocument.Parse(function.GetProperty("arguments").GetString()!);

            Assert.False(arguments.RootElement.TryGetProperty("metamagic", out _));
            Assert.Equal(1, arguments.RootElement.GetProperty("startLine").GetInt32());
            string path = arguments.RootElement.GetProperty("relativePath").GetString()!;

            Assert.Equal(path == ReadyPath ? predecessorEndLine : 1, arguments.RootElement.GetProperty("endLine").GetInt32());

            return path;
        }

        private static JsonObject ReadArguments(string path) => new()
        {
            ["relativePath"] = path,
            ["startLine"] = 1,
            ["endLine"] = 1,
        };

        private static JsonObject ReadCall(string path, string id, bool includeProposal, int endLine = 1, string? fault = null)
        {
            JsonObject arguments = ReadArguments(path);
            arguments["endLine"] = endLine;

            if (includeProposal)
            {
                arguments["metamagic"] = new JsonObject
                {
                    ["version"] = fault == "version" ? 2 : 1,
                    ["when"] = "readRangeCompleted",
                    ["action"] = new JsonObject
                    {
                        ["tool"] = "read_file",
                        ["arguments"] = ReadArguments(ResultPath),
                    },
                };
            }

            string argumentText = arguments.ToJsonString();

            if (includeProposal && fault == "duplicate")
            {
                argumentText = argumentText.Insert(1, "\"startLine\":1,");
            }

            return new()
            {
                ["id"] = id,
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "read_file",
                    ["arguments"] = argumentText,
                },
            };
        }

        private string StreamReply(JsonObject delta, string finish)
        {
            if (delta["tool_calls"] is JsonArray calls)
            {
                for (int index = 0; index < calls.Count; index++)
                {
                    calls[index]!["index"] = index;
                }
            }

            return "data: " + Reply(delta, null, streaming: true) + "\n\n"
                + "data: " + Reply(new JsonObject(), finish, streaming: true) + "\n\n"
                + "data: [DONE]\n\n";
        }

        private string Reply(JsonObject output, string? finish, bool streaming) => new JsonObject
        {
            ["id"] = $"metamagic-reply-{Requests.Count}",
            ["object"] = streaming ? "chat.completion.chunk" : "chat.completion",
            ["created"] = 0,
            ["model"] = Model,
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                [streaming ? "delta" : "message"] = output,
                ["finish_reason"] = finish,
            }),
        }.ToJsonString();
    }
}
