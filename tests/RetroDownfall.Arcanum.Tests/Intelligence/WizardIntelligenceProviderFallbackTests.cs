using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Api.Intelligence.Tools;
using RetroDownfall.Arcanum.Api.Tower;
using RetroDownfall.Arcanum.Core.CommLink;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Mcp;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Resilience;
using RetroDownfall.Arcanum.Core.Sanctum;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Core.Storage.Entities;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Core.Weave;
using RetroDownfall.Arcanum.Core.Workspaces;
using RetroDownfall.Arcanum.Core.Lexicon;
using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Infrastructure.Data.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Generated;
using RetroDownfall.Arcanum.Infrastructure.Hosting;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Infrastructure.Platform;
using RetroDownfall.Arcanum.Infrastructure.Repositories;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Infrastructure.Weave;
using RetroDownfall.Arcanum.Tests.Fixtures;
using RetroDownfall.Arcanum.Tests.Support;
using MeAiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

/// <summary>
/// Direct-construction fallback-loop tests for <see cref="WizardIntelligenceProvider"/>, mirroring the
/// pattern in <c>WizardIntelligenceProviderTests.cs</c> (own scripted <see cref="IChatClientFactory"/>
/// and health-tracker doubles) rather than the HTTP <c>ArcanumWebApplicationFactory</c>
/// path, since that fixture unconditionally substitutes <see cref="IArcanumIntelligenceProvider"/> with a fake.
/// </summary>
public sealed class WizardIntelligenceProviderFallbackTests : IAsyncLifetime
{
    private readonly TempWorkspace _workspace = new();

    private const string ModelName = "wizard-fallback-test-model";

    public Task InitializeAsync() => _workspace.InitializeAsync();

    public Task DisposeAsync() => _workspace.DisposeAsync();

    [Fact]
    public async Task ExecutePromptAsync_retries_on_connectivity_failure()
    {
        ProviderSettings providerA = MakeProvider("provider-a");

        ProviderSettings providerB = MakeProvider("provider-b");

        RecordingChatClientFactory factory = new();

        factory.CandidateExceptions[providerA.Name] = new HttpRequestException("connection refused");

        ScriptingChatClient chatB = new();

        chatB.EnqueueText("answer from B");

        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);

        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);

        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(
            BaseRequest(),
            InvocationContexts.AttendedSession(),
            CancellationToken.None);

        Assert.True(result.IsSuccess);

        Assert.Equal("answer from B", result.Value!.Text);

        Assert.Equal([providerA.Name, providerB.Name], factory.CandidateCallOrder);

        Assert.False(tracker.IsHealthy(providerA.Name));

        Assert.True(tracker.IsHealthy(providerB.Name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Accepted_stop_during_resolution_does_not_mark_provider_unhealthy_or_fall_back(bool streaming)
    {
        await using WorkStopWithDelayedCallbacks work = new();

        using IDisposable active = work.Attempt.Enter();

        ProviderSettings providerA = MakeProvider("provider-a");

        ProviderSettings providerB = MakeProvider("provider-b");

        RecordingChatClientFactory factory = new();

        factory.CandidateResolvers[providerA.Name] = () =>
        {
            work.StopAsync().GetAwaiter().GetResult();

            throw streaming
                ? new TaskCanceledException("provider timed out while resolving", new TimeoutException())
                : new HttpRequestException("provider transport failed while resolving");
        };

        ScriptingChatClient fallback = new();

        fallback.EnqueueText("unexpected fallback");

        fallback.EnqueueStreamTokens("unexpected fallback");

        factory.CandidateResolvers[providerB.Name] = () => MakeLease(fallback, providerB);

        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);

        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        Exception? failure = await Record.ExceptionAsync(async () =>
        {
            if (streaming)
            {
                await foreach (IntelligenceEvent _ in wizard.StreamPromptAsync(
                    BaseRequest(), InvocationContexts.AttendedSession(), work.Attempt.Token))
                {
                }
            }
            else
            {
                await wizard.ExecutePromptAsync(
                    BaseRequest(), InvocationContexts.AttendedSession(), work.Attempt.Token);
            }
        });

        Assert.Equal([providerA.Name], factory.CandidateCallOrder);

        Assert.True(tracker.IsHealthy(providerA.Name));

        Assert.IsAssignableFrom<OperationCanceledException>(failure);
    }

    [Fact]
    public async Task ExecutePromptAsync_reports_the_successful_lease_model_after_fallback()
    {
        ProviderSettings providerA = MakeProvider("provider-a");
        ProviderSettings providerB = MakeProvider("provider-b");
        RecordingChatClientFactory factory = new();
        factory.CandidateExceptions[providerA.Name] = new HttpRequestException("connection refused");
        ScriptingChatClient chatB = new();
        chatB.EnqueueText("answer from B");
        factory.CandidateResolvers[providerB.Name] = () => new ChatClientLease(chatB, providerB, "actual-lease-model", ownedHttpClient: null);
        WizardIntelligenceProvider wizard = CreateWizard(factory, CreateTracker(), providerA, providerB);

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(BaseRequest(), InvocationContexts.AttendedSession(), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("answer from B", result.Value.Text);
        Assert.Equal("actual-lease-model", result.Value.ModelUsed);
        Assert.Equal([providerA.Name, providerB.Name], factory.CandidateCallOrder);
    }

    [Fact]
    public async Task ExecutePromptAsync_tries_every_distinct_eligible_candidate()
    {
        ProviderSettings[] providers = Enumerable.Range(1, 5)
            .Select(static index => MakeProvider($"provider-{index}"))
            .ToArray();
        RecordingChatClientFactory factory = new();

        foreach (ProviderSettings provider in providers[..^1])
        {
            factory.CandidateExceptions[provider.Name] =
                new HttpRequestException($"connection refused by {provider.Name}");
        }

        ScriptingChatClient finalChat = new();
        finalChat.EnqueueText("answer from final candidate");
        factory.CandidateResolvers[providers[^1].Name] =
            () => MakeLease(finalChat, providers[^1]);
        IProviderHealthTracker tracker = CreateTracker();
        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providers);

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(
            BaseRequest(),
            InvocationContexts.AttendedSession(),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("answer from final candidate", result.Value.Text);
        Assert.Equal(
            providers.Select(static provider => provider.Name),
            factory.CandidateCallOrder);
    }

    [Fact]
    public async Task ExecutePromptAsync_does_not_retry_on_model_error()
    {
        ProviderSettings providerA = MakeProvider("provider-a");

        ProviderSettings providerB = MakeProvider("provider-b");

        RecordingChatClientFactory factory = new();

        ScriptingChatClient chatA = new();

        chatA.EnqueueException(new InvalidOperationException("content filter rejected the request"));

        factory.CandidateResolvers[providerA.Name] = () => MakeLease(chatA, providerA);

        ScriptingChatClient chatB = new();

        chatB.EnqueueText("should never be reached");

        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);

        ProviderHealthTracker tracker = CreateTracker();

        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(
            BaseRequest(),
            InvocationContexts.AttendedSession(),
            CancellationToken.None);

        Assert.True(result.IsFailure);

        Assert.Equal([providerA.Name], factory.CandidateCallOrder);

        Assert.True(tracker.IsHealthy(providerA.Name));
    }

    [Fact]
    public async Task ExecutePromptAsync_retries_buffered_connectivity_failure_before_commit()
    {
        ProviderSettings providerA = MakeProvider("provider-a");
        ProviderSettings providerB = MakeProvider("provider-b");
        ScriptingChatClient chatA = new();
        chatA.EnqueueException(new HttpRequestException("connection refused during buffered inference"));
        ScriptingChatClient chatB = new();
        chatB.EnqueueText("answer from B");
        RecordingChatClientFactory factory = new();
        factory.CandidateResolvers[providerA.Name] = () => MakeLease(chatA, providerA);
        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);
        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);
        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(
            BaseRequest(),
            InvocationContexts.AttendedSession(),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("answer from B", result.Value.Text);
        Assert.Equal([providerA.Name, providerB.Name], factory.CandidateCallOrder);
        Assert.False(tracker.IsHealthy(providerA.Name));
        Assert.True(tracker.IsHealthy(providerB.Name));
    }

    // DESIGN §10.7.2: the turn seed is built once per logical run, and each provider gets an
    // isolated attempt context. Re-seeding per candidate permanently duplicates the user Entry —
    // interrupted-turn cleanup only discards the empty assistant row — and, for a session-less
    // request, leaves an orphaned Session behind for every failed candidate.
    [Fact]
    public async Task ExecutePromptAsync_connectivity_fallback_begins_the_grimoire_turn_once()
    {
        ProviderSettings providerA = MakeProvider("provider-a");
        ProviderSettings providerB = MakeProvider("provider-b");
        ScriptingChatClient chatA = new();
        chatA.EnqueueException(new HttpRequestException("connection refused during buffered inference"));
        ScriptingChatClient chatB = new();
        chatB.EnqueueText("answer from B");
        RecordingChatClientFactory factory = new();
        factory.CandidateResolvers[providerA.Name] = () => MakeLease(chatA, providerA);
        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);
        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);
        FakeGrimoireRepository grimoire = new();
        WizardIntelligenceProvider wizard = CreateWizard(
            factory,
            tracker,
            withHealthTracker: true,
            grimoire,
            providerA,
            providerB);

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(
            BaseRequest(),
            InvocationContexts.AttendedSession(),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal([providerA.Name, providerB.Name], factory.CandidateCallOrder);

        // One user Entry and one Session for the run, however many candidates were tried. Begin now
        // always names an already-created Session rather than passing null and letting the repository
        // invent one, so the recorded identity is the Session the turn created up front (§10.12).
        (Guid? requestedSessionId, string prompt) = Assert.Single(grimoire.BeginCalls);
        Assert.NotNull(requestedSessionId);
        Assert.NotEqual(Guid.Empty, requestedSessionId!.Value);
        Assert.Equal("hello", prompt);

        // The surviving candidate finalized the seeded assistant row; nothing was discarded.
        Assert.Empty(grimoire.DiscardedAssistantEntryIds);
    }

    /// <summary>
    /// R-051: the first candidate loads the Session thread before it begins the turn, so the second
    /// candidate, reloading after that begin, would see the turn's own user <c>Entry</c> and append the
    /// prompt again. The run's thread snapshot lives in the seed and every candidate reuses it.
    /// </summary>
    [Fact]
    public async Task ExecutePromptAsync_fallback_sends_prompt_once_to_second_candidate_for_existing_session()
    {
        ProviderSettings providerA = MakeProvider("provider-a");
        ProviderSettings providerB = MakeProvider("provider-b");
        ScriptingChatClient chatA = new();
        chatA.EnqueueException(new HttpRequestException("connection refused during buffered inference"));
        ScriptingChatClient chatB = new();
        chatB.EnqueueText("answer from B");
        RecordingChatClientFactory factory = new();
        factory.CandidateResolvers[providerA.Name] = () => MakeLease(chatA, providerA);
        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);
        Guid sessionId = Guid.Parse("05100000-0000-0000-0000-000000000051");
        Session existing = new() { Id = sessionId };
        existing.Entries.Add(new Entry
        {
            Id = Guid.NewGuid(),
            SessionId = sessionId,
            Role = MessageRole.User,
            Content = "earlier question",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
        });
        existing.Entries.Add(new Entry
        {
            Id = Guid.NewGuid(),
            SessionId = sessionId,
            Role = MessageRole.Assistant,
            Content = "earlier answer",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        });
        FakeGrimoireRepository grimoire = new() { ExistingSession = existing };
        WizardIntelligenceProvider wizard = CreateWizard(
            factory,
            CreateTracker(healthFailureThreshold: 1),
            withHealthTracker: true,
            grimoire,
            providerA,
            providerB);

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(
            BaseRequest() with { SessionId = sessionId },
            InvocationContexts.AttendedSession(),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal([providerA.Name, providerB.Name], factory.CandidateCallOrder);
        _ = Assert.Single(grimoire.BeginCalls);

        IReadOnlyList<MeAiChatMessage> sentToB = Assert.Single(chatB.SentMessages);
        _ = Assert.Single(sentToB, static message => message.Role == ChatRole.User && message.Text == "hello");
        Assert.Equal(
            ["earlier question", "earlier answer", "hello"],
            sentToB
                .Where(static message => message.Role != ChatRole.System)
                .Select(static message => message.Text));
    }

    /// <summary>
    /// R-052: a provider timeout surfaces as an <see cref="OperationCanceledException"/> while the
    /// caller's token is still live. Treating it as caller cancellation finalized the seeded turn and
    /// handed the next candidate a dead handle; it is a connectivity failure, so the turn defers to
    /// the next candidate untouched and that candidate's answer is the one finalized.
    /// </summary>
    [Fact]
    public async Task StreamPromptAsync_timeout_on_primary_defers_turn_to_next_candidate()
    {
        ProviderSettings providerA = MakeProvider("provider-a");
        ProviderSettings providerB = MakeProvider("provider-b");
        ScriptingChatClient chatA = new();
        chatA.EnqueueStreamException(new TaskCanceledException("t", new TimeoutException()));
        ScriptingChatClient chatB = new();
        chatB.EnqueueStreamTokens("answer ", "from B");
        RecordingChatClientFactory factory = new();
        factory.CandidateResolvers[providerA.Name] = () => MakeLease(chatA, providerA);
        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);
        FakeGrimoireRepository grimoire = new();
        WizardIntelligenceProvider wizard = CreateWizard(
            factory,
            CreateTracker(healthFailureThreshold: 1),
            withHealthTracker: true,
            grimoire,
            providerA,
            providerB);

        List<IntelligenceEvent> events = await CollectStreamAsync(wizard, BaseRequest());

        Assert.Equal([providerA.Name, providerB.Name], factory.CandidateCallOrder);
        Assert.DoesNotContain(events, static evt => evt.Type == IntelligenceEventType.Error);
        Assert.Contains(events, static evt => evt.Type == IntelligenceEventType.Result);
        _ = Assert.Single(grimoire.BeginCalls);
        Assert.Empty(grimoire.DiscardedAssistantEntryIds);
        Assert.Equal("answer from B", Assert.Single(grimoire.FinalizedContents));
    }

    /// <summary>
    /// Local MCP discovery failed after the native attempt began its turn. The turn is resolved
    /// exactly once and a transport-shaped local exception cannot select a second provider.
    /// </summary>
    [Fact]
    public async Task StreamPromptAsync_local_MCP_discovery_failure_does_not_select_another_provider()
    {
        ProviderSettings providerA = MakeProvider("provider-a");
        ProviderSettings providerB = MakeProvider("provider-b");
        ScriptingChatClient chatA = new();
        ScriptingChatClient chatB = new();
        chatB.EnqueueStreamTokens("answer ", "from B");
        RecordingChatClientFactory factory = new();
        factory.CandidateResolvers[providerA.Name] = () => MakeLease(chatA, providerA);
        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);
        FakeGrimoireRepository grimoire = new();
        FakeMcpConnectionManager mcp = new()
        {
            NextDiscoveryFailure = new HttpRequestException("the MCP server is unreachable"),
        };
        WizardIntelligenceProvider wizard = CreateWizardWithMcp(
            factory,
            CreateTracker(healthFailureThreshold: 1),
            grimoire,
            mcp,
            executor: null,
            providerA,
            providerB);

        List<IntelligenceEvent> events = await CollectStreamAsync(
            wizard,
            BaseRequest() with { DisableMcpTools = false });

        Assert.Equal([providerA.Name], factory.CandidateCallOrder);

        Assert.Contains(events, static evt => evt.Type == IntelligenceEventType.Error);

        Assert.DoesNotContain(events, static evt => evt.Type == IntelligenceEventType.Result);

        Assert.Equal(0, chatA.StreamingCallCount + chatB.StreamingCallCount);

        Assert.Single(grimoire.BeginCalls);

        Assert.Single(grimoire.DiscardedAssistantEntryIds);

        Assert.Empty(grimoire.FinalizedContents);
    }

    /// <summary>
    /// R-052 belt-and-braces: a connectivity-class failure that escapes the attempt itself (here the
    /// opaque model-stream construction behind candidate A, after the turn began) is not classified inside it, so
    /// A's exit cleanup resolves the seeded turn — discards the empty assistant row and releases the
    /// Session — before the wrapper moves on. Candidate B must begin its own turn rather than adopt
    /// that dead handle, whose finalize would write B's answer against a discarded row.
    /// </summary>
    [Fact]
    public async Task StreamPromptAsync_never_adopts_a_turn_an_earlier_candidate_already_finalized()
    {
        ProviderSettings providerA = MakeProvider("provider-a");
        ProviderSettings providerB = MakeProvider("provider-b");
        ScriptingChatClient chatA = new();
        ScriptingChatClient chatB = new();
        chatB.EnqueueStreamTokens("answer ", "from B");
        RecordingChatClientFactory factory = new();
        factory.CandidateResolvers[providerA.Name] = () => MakeLease(chatA, providerA);
        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);
        FakeGrimoireRepository grimoire = new();
        FakeMcpConnectionManager mcp = new();

        IModelCallExecutor native = new ModelCallExecutor(new ModelTokenEstimator(
            new InferenceTokenizerResolver(NullLogger<InferenceTokenizerResolver>.Instance)));

        OpaqueStreamConstructionFailure executor = new(native);
        WizardIntelligenceProvider wizard = CreateWizardWithMcp(
            factory,
            CreateTracker(healthFailureThreshold: 1),
            grimoire,
            mcp,
            executor,
            providerA,
            providerB);

        List<IntelligenceEvent> events = await CollectStreamAsync(
            wizard,
            BaseRequest() with { DisableMcpTools = false });

        Assert.Equal([providerA.Name, providerB.Name], factory.CandidateCallOrder);
        Assert.DoesNotContain(events, static evt => evt.Type == IntelligenceEventType.Error);
        Assert.Contains(events, static evt => evt.Type == IntelligenceEventType.Result);

        Assert.Equal(2, executor.StreamCalls);

        Assert.Equal(0, chatA.StreamingCallCount);

        Assert.Equal(1, chatB.StreamingCallCount);

        // A's turn was resolved by its own exit; B began a second one and answered into it.
        Assert.Equal(2, grimoire.BeginCalls.Count);
        _ = Assert.Single(grimoire.DiscardedAssistantEntryIds);
        Assert.Equal("answer from B", Assert.Single(grimoire.FinalizedContents));
        Assert.DoesNotContain(grimoire.FinalizedAssistantEntryIds, grimoire.DiscardedAssistantEntryIds.Contains);
    }

    /// <summary>
    /// Deferring the turn to the next candidate assumes a next candidate actually reaches inference.
    /// The per-candidate reasoning gate runs at the top of the loop and returns outright, so a
    /// heterogeneous candidate list can defer on A and then never run B — leaving the seeded Session
    /// and its empty assistant <c>Entry</c> in flight with nothing left to resolve them.
    /// </summary>
    [Fact]
    public async Task ExecutePromptAsync_resolves_a_deferred_turn_when_no_later_candidate_runs()
    {
        ProviderSettings providerA = MakeProvider("provider-a");

        providerA.Models = [ReasoningModelEntry()];

        ProviderSettings providerB = MakeProvider("provider-b");

        ScriptingChatClient chatA = new();

        chatA.EnqueueException(new HttpRequestException("connection refused during buffered inference"));

        RecordingChatClientFactory factory = new();

        factory.CandidateResolvers[providerA.Name] = () => MakeLease(chatA, providerA);

        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);

        FakeGrimoireRepository grimoire = new();

        WizardIntelligenceProvider wizard = CreateWizard(
            factory,
            tracker,
            withHealthTracker: true,
            grimoire,
            providerA,
            providerB);

        PingRequest request = BaseRequest() with
        {
            Reasoning = new ReasoningRequestOptions(BudgetTokens: 1024),
        };

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(
            request,
            InvocationContexts.AttendedSession(),
            CancellationToken.None);

        // Candidate B never reached provider I/O — it failed its own capability gate first.
        Assert.True(result.IsFailure);

        Assert.Equal(ErrorCodes.Validation.UnsupportedReasoningControl, result.Error.Code);

        Assert.Equal([providerA.Name], factory.CandidateCallOrder);

        _ = Assert.Single(grimoire.BeginCalls);

        // Nobody else can resolve the handle candidate A deferred, so the run itself must.
        _ = Assert.Single(grimoire.DiscardedAssistantEntryIds);
    }

    /// <summary>
    /// Streaming mirrors the buffered leak: the fallback loop's reasoning gate <c>yield break</c>s
    /// before the next candidate reaches inference, so the deferred handle has to be resolved by the
    /// run rather than by a candidate that never arrives.
    /// </summary>
    [Fact]
    public async Task StreamPromptAsync_resolves_a_deferred_turn_when_no_later_candidate_runs()
    {
        ProviderSettings providerA = MakeProvider("provider-a");

        providerA.Models = [ReasoningModelEntry()];

        ProviderSettings providerB = MakeProvider("provider-b");

        ScriptingChatClient chatA = new();

        chatA.EnqueueStreamException(new HttpRequestException("connection refused"));

        RecordingChatClientFactory factory = new();

        factory.CandidateResolvers[providerA.Name] = () => MakeLease(chatA, providerA);

        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);

        FakeGrimoireRepository grimoire = new();

        WizardIntelligenceProvider wizard = CreateWizard(
            factory,
            tracker,
            withHealthTracker: true,
            grimoire,
            providerA,
            providerB);

        PingRequest request = BaseRequest() with
        {
            Reasoning = new ReasoningRequestOptions(Effort: ReasoningEffortLevel.High),
        };

        List<IntelligenceEvent> events = await CollectStreamAsync(wizard, request);

        IntelligenceEvent error = Assert.Single(events, static e => e.Type == IntelligenceEventType.Error);

        Assert.Equal(ErrorCodes.Validation.UnsupportedReasoningControl, error.Data);

        Assert.Equal([providerA.Name], factory.CandidateCallOrder);

        _ = Assert.Single(grimoire.BeginCalls);

        _ = Assert.Single(grimoire.DiscardedAssistantEntryIds);
    }

    [Fact]
    public async Task ExecutePromptAsync_LeaseBuildFailure_NonConnectivity_DoesNotMarkProviderUnhealthy_OrRetry()
    {
        // A lease-construction failure that is not a connectivity error (e.g. a local
        // misconfiguration or a transient concurrency-slot overload) must not mark the provider
        // unhealthy or trigger fallback to the next candidate — mirrors
        // ExecutePromptAsync_does_not_retry_on_model_error, but for the lease-build step
        // (ResolveClientAsync) rather than the inference call itself.
        ProviderSettings providerA = MakeProvider("provider-a");

        ProviderSettings providerB = MakeProvider("provider-b");

        RecordingChatClientFactory factory = new();

        factory.CandidateExceptions[providerA.Name] = new InvalidOperationException("Provider overloaded");

        ScriptingChatClient chatB = new();

        chatB.EnqueueText("should never be reached");

        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);

        ProviderHealthTracker tracker = CreateTracker();

        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(
            BaseRequest(),
            InvocationContexts.AttendedSession(),
            CancellationToken.None);

        Assert.True(result.IsFailure);

        Assert.Equal([providerA.Name], factory.CandidateCallOrder);

        Assert.True(tracker.IsHealthy(providerA.Name));
    }

    [Fact]
    public async Task StreamPromptAsync_tries_every_distinct_eligible_candidate()
    {
        ProviderSettings[] providers = Enumerable.Range(1, 5)
            .Select(static index => MakeProvider($"provider-{index}"))
            .ToArray();
        RecordingChatClientFactory factory = new();

        foreach (ProviderSettings provider in providers[..^1])
        {
            factory.CandidateExceptions[provider.Name] =
                new HttpRequestException($"connection refused by {provider.Name}");
        }

        ScriptingChatClient finalChat = new();
        finalChat.EnqueueStreamTokens("final ", "answer");
        factory.CandidateResolvers[providers[^1].Name] =
            () => MakeLease(finalChat, providers[^1]);
        IProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);
        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providers);

        List<IntelligenceEvent> events = await CollectStreamAsync(wizard, BaseRequest());

        Assert.Contains(events, static e => e.Type == IntelligenceEventType.Token && e.Data == "final ");

        Assert.Contains(events, static e => e.Type == IntelligenceEventType.Token && e.Data == "answer");

        Assert.DoesNotContain(events, static e => e.Type == IntelligenceEventType.Error);

        Assert.Equal(
            providers.Select(static provider => provider.Name),
            factory.CandidateCallOrder);
    }

    /// <summary>
    /// A refused socket surfaces from the streaming enumerator, not from lease resolution — and by
    /// then <c>ModelCallExecutor</c> has already emitted the <c>context</c> token-accounting frame,
    /// which is produced before the provider is dialled. If that frame closes the pre-commit window
    /// the fallback gate never inspects the terminal <c>error</c>, and streaming fallback is dead for
    /// every real connectivity failure.
    /// </summary>
    [Fact]
    public async Task StreamPromptAsync_falls_back_when_the_socket_fails_after_the_context_frame()
    {
        ProviderSettings providerA = MakeProvider("provider-a");

        ProviderSettings providerB = MakeProvider("provider-b");

        RecordingChatClientFactory factory = new();

        ScriptingChatClient chatA = new();

        chatA.EnqueueStreamException(new HttpRequestException("connection refused"));

        factory.CandidateResolvers[providerA.Name] = () => MakeLease(chatA, providerA);

        ScriptingChatClient chatB = new();

        chatB.EnqueueStreamTokens("from ", "B");

        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);

        IProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);

        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        List<IntelligenceEvent> events = await CollectStreamAsync(wizard, BaseRequest());

        Assert.Equal(
            [providerA.Name, providerB.Name],
            factory.CandidateCallOrder);

        Assert.Contains(events, static e => e.Type == IntelligenceEventType.Token && e.Data == "from ");

        Assert.Contains(events, static e => e.Type == IntelligenceEventType.Token && e.Data == "B");

        Assert.DoesNotContain(events, static e => e.Type == IntelligenceEventType.Error);

        Assert.Single(events, static e => e.Type == IntelligenceEventType.Status);

        IntelligenceEvent binding = Assert.Single(events, static e => e.Type == IntelligenceEventType.SessionBound);

        Assert.Equal(binding.Data, Assert.Single(events, static e => e.Type == IntelligenceEventType.ConversationBound).Data);

        // Candidate identity makes these distinct accounting updates, even when the text and
        // estimates agree. The failed candidate's pre-call context already reached the caller.
        Assert.Equal(
            [providerA.Name, providerB.Name],
            events.Where(static e => e.Type == IntelligenceEventType.Context)
                .Select(static e => e.ContextBreakdown!.Provider));

        Assert.Equal(1, chatA.DisposeCount);

        Assert.Equal(1, chatB.DisposeCount);
    }

    [Fact]
    public async Task StreamPromptAsync_reports_progress_and_bindings_while_the_provider_has_not_produced_a_token()
    {
        ProviderSettings provider = MakeProvider("provider");

        ScriptingChatClient chat = new();

        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        chat.EnqueueHeldStream(entered, release);

        RecordingChatClientFactory factory = new();

        factory.CandidateResolvers[provider.Name] = () => MakeLease(chat, provider);

        WizardIntelligenceProvider wizard = CreateWizard(factory, CreateTracker(healthFailureThreshold: 1), provider);

        ConcurrentQueue<IntelligenceEvent> events = new();

        TaskCompletionSource progressVisible = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(30));

        Task consumer = Task.Run(async () =>
        {
            await foreach (IntelligenceEvent frame in wizard.StreamPromptAsync(BaseRequest(), InvocationContexts.AttendedSession(), cancellation.Token))
            {
                events.Enqueue(frame);

                if (frame.Type == IntelligenceEventType.Context)
                {
                    progressVisible.TrySetResult();
                }
            }
        });

        try
        {
            await Task.WhenAll(entered.Task, progressVisible.Task).WaitAsync(cancellation.Token);

            IntelligenceEvent[] beforeToken = events.ToArray();

            Assert.Contains(beforeToken, frame => frame.Type == IntelligenceEventType.Status);

            Assert.Contains(beforeToken, frame => frame.Type == IntelligenceEventType.SessionBound);

            Assert.Contains(beforeToken, frame => frame.Type == IntelligenceEventType.ConversationBound);

            Assert.Contains(beforeToken, frame => frame.Type == IntelligenceEventType.Context);

            Assert.DoesNotContain(beforeToken, frame => frame.Type == IntelligenceEventType.Token);
        }
        finally
        {
            release.TrySetResult();

            await consumer.WaitAsync(cancellation.Token);
        }

        Assert.Contains(events, frame => frame.Type == IntelligenceEventType.Token && frame.Data == "released");
    }

    [Theory]
    [InlineData(IntelligenceEventType.Status, false)]
    [InlineData(IntelligenceEventType.Status, true)]
    [InlineData(IntelligenceEventType.SessionBound, false)]
    [InlineData(IntelligenceEventType.SessionBound, true)]
    [InlineData(IntelligenceEventType.ConversationBound, false)]
    [InlineData(IntelligenceEventType.ConversationBound, true)]
    [InlineData(IntelligenceEventType.Context, false)]
    [InlineData(IntelligenceEventType.Context, true)]
    public async Task StreamPromptAsync_stopping_at_each_informational_frame_cancels_the_read_and_disposes_the_lease(
        IntelligenceEventType stopAt,
        bool cancelCaller)
    {
        ProviderSettings provider = MakeProvider("provider");

        ScriptingChatClient chat = new();

        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource unwound = new(TaskCreationOptions.RunContinuationsAsynchronously);

        chat.EnqueueHeldStream(entered, release, unwound);

        RecordingChatClientFactory factory = new();

        factory.CandidateResolvers[provider.Name] = () => MakeLease(chat, provider);

        FakeGrimoireRepository grimoire = new();

        WizardIntelligenceProvider wizard = CreateWizard(
            factory, CreateTracker(healthFailureThreshold: 1), withHealthTracker: true, grimoire, provider);

        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(30));

        await using (IAsyncEnumerator<IntelligenceEvent> enumerator = wizard.StreamPromptAsync(
            BaseRequest(), InvocationContexts.AttendedSession(), cancellation.Token).GetAsyncEnumerator())
        {
            bool found = false;

            while (await enumerator.MoveNextAsync())
            {
                Assert.NotEqual(IntelligenceEventType.Token, enumerator.Current.Type);

                if (enumerator.Current.Type == stopAt)
                {
                    found = true;

                    break;
                }
            }

            Assert.True(found);

            // TurnEngine may run ahead through its bounded channel. Hold the provider read so
            // abandoning any informational frame must cancel and join that producer.
            await entered.Task.WaitAsync(cancellation.Token);

            Assert.False(unwound.Task.IsCompleted);

            if (cancelCaller)
            {
                await cancellation.CancelAsync();
            }
        }

        Assert.True(unwound.Task.IsCompletedSuccessfully);

        Assert.False(release.Task.IsCompleted);

        Assert.Equal(1, chat.StreamingCallCount);

        Assert.Equal(1, chat.DisposeCount);

        Assert.Single(grimoire.BeginCalls);

        Assert.Single(grimoire.DiscardedAssistantEntryIds);

        Assert.Empty(grimoire.FinalizedContents);
    }

    [Fact]
    public async Task Marks_provider_unhealthy_on_failure()
    {
        ProviderSettings providerA = MakeProvider("provider-a");

        ProviderSettings providerB = MakeProvider("provider-b");

        RecordingChatClientFactory factory = new();

        factory.CandidateExceptions[providerA.Name] = new HttpRequestException("connection refused");

        ScriptingChatClient chatB = new();

        chatB.EnqueueText("answer from B");

        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);

        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);

        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        await wizard.ExecutePromptAsync(BaseRequest(), InvocationContexts.AttendedSession(), CancellationToken.None);

        Assert.False(tracker.IsHealthy(providerA.Name));
    }

    [Fact]
    public async Task Marks_provider_healthy_on_success()
    {
        ProviderSettings providerA = MakeProvider("provider-a");

        ProviderSettings providerB = MakeProvider("provider-b");

        RecordingChatClientFactory factory = new();

        factory.CandidateExceptions[providerA.Name] = new HttpRequestException("connection refused");

        ScriptingChatClient chatB = new();

        chatB.EnqueueText("answer from B");

        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);

        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 3);

        // Pre-seed providerB with a prior (degraded, still-healthy) failure to prove success resets it.
        tracker.MarkFailed(providerB.Name);

        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(BaseRequest(), InvocationContexts.AttendedSession(), CancellationToken.None);

        Assert.True(result.IsSuccess);

        ProviderHealthStatus statusB = Assert.Single(tracker.GetAllStatuses(), s => s.ProviderName == providerB.Name);

        Assert.True(statusB.IsHealthy);

        Assert.Equal(0, statusB.ConsecutiveFailures);
    }

    [Fact]
    public async Task Health_tracker_absent_uses_single_resolution_without_fallback()
    {
        ProviderSettings providerA = MakeProvider("provider-a");

        RecordingChatClientFactory factory = new();

        // The direct-construction path without a health tracker uses single resolution and only
        // catches InvalidOperationException (the ProviderResolver "no model resolved" contract).
        factory.SingleCallException = new InvalidOperationException("No AI model could be resolved.");

        ProviderHealthTracker tracker = CreateTracker();

        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, withHealthTracker: false, providerA);

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(BaseRequest(), InvocationContexts.AttendedSession(), CancellationToken.None);

        Assert.True(result.IsFailure);

        Assert.Equal(1, factory.SingleCallCount);

        Assert.Empty(factory.CandidateCallOrder);

        Assert.Empty(tracker.GetAllStatuses());
    }

    [Fact]
    public async Task ExecutePromptAsync_without_health_tracker_rejects_unsupported_reasoning_before_chat_call_and_disposes_lease()
    {
        ProviderSettings provider = MakeProvider("provider-a");

        // Standard dialect: effort is supported, but a numeric budget is not — the request must be
        // rejected as unsupported before any provider I/O.
        provider.Models =
        [
            new ModelEntry(ModelName)
            {
                Reasoning = new ModelReasoningSettings { WireDialect = ReasoningWireDialect.Standard },
            },
        ];

        ScriptingChatClient chat = new();

        chat.EnqueueText("must not be called");

        RecordingChatClientFactory factory = new()
        {
            SingleResolver = () => MakeLease(chat, provider),
        };

        WizardIntelligenceProvider wizard = CreateWizard(
            factory,
            CreateTracker(),
            withHealthTracker: false,
            provider);

        PingRequest request = BaseRequest() with
        {
            Reasoning = new ReasoningRequestOptions(BudgetTokens: 1024),
        };

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(request, InvocationContexts.AttendedSession(), CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorCodes.Validation.UnsupportedReasoningControl, result.Error.Code);
        Assert.Contains(provider.Name, result.Error.Message, StringComparison.Ordinal);
        Assert.Contains(ModelName, result.Error.Message, StringComparison.Ordinal);
        Assert.Equal(1, factory.SingleCallCount);
        Assert.Equal(0, chat.BufferedCallCount);
        Assert.Equal(1, chat.DisposeCount);
    }

    [Fact]
    public async Task StreamPromptAsync_without_health_tracker_rejects_unsupported_reasoning_before_chat_call_and_disposes_lease()
    {
        ProviderSettings provider = MakeProvider("provider-a");

        // No declared reasoning block: an explicit effort request is unsupported and must be
        // rejected before any provider I/O.
        provider.Models = [new ModelEntry(ModelName)];

        ScriptingChatClient chat = new();

        chat.EnqueueStreamTokens("must not be called");

        RecordingChatClientFactory factory = new()
        {
            SingleResolver = () => MakeLease(chat, provider),
        };

        WizardIntelligenceProvider wizard = CreateWizard(
            factory,
            CreateTracker(),
            withHealthTracker: false,
            provider);

        PingRequest request = BaseRequest() with
        {
            Reasoning = new ReasoningRequestOptions(Effort: ReasoningEffortLevel.High),
        };

        List<IntelligenceEvent> events = await CollectStreamAsync(wizard, request);

        IntelligenceEvent error = Assert.Single(events, static e => e.Type == IntelligenceEventType.Error);

        Assert.Equal(ErrorCodes.Validation.UnsupportedReasoningControl, error.Data);
        Assert.Contains(provider.Name, error.Message, StringComparison.Ordinal);
        Assert.Contains(ModelName, error.Message, StringComparison.Ordinal);
        Assert.Equal(1, factory.SingleCallCount);
        Assert.Equal(0, chat.StreamingCallCount);
        Assert.Equal(1, chat.DisposeCount);
    }

    [Fact]
    public async Task ExecutePromptAsync_rejects_unsupported_reasoning_before_fallback_provider_io()
    {
        ProviderSettings providerA = MakeProvider("provider-a");

        providerA.Models =
        [
            new ModelEntry(ModelName)
            {
                Reasoning = new ModelReasoningSettings { WireDialect = ReasoningWireDialect.OpenRouter },
            },
        ];

        ProviderSettings providerB = MakeProvider("provider-b");

        RecordingChatClientFactory factory = new();

        factory.CandidateExceptions[providerA.Name] = new HttpRequestException("connection refused");

        ScriptingChatClient chatB = new();

        chatB.EnqueueText("must not be called");

        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);

        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);

        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        PingRequest request = BaseRequest() with
        {
            Reasoning = new ReasoningRequestOptions(BudgetTokens: 1024),
        };

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(request, InvocationContexts.AttendedSession(), CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorCodes.Validation.UnsupportedReasoningControl, result.Error.Code);
        Assert.Contains(providerB.Name, result.Error.Message, StringComparison.Ordinal);
        Assert.Contains(ModelName, result.Error.Message, StringComparison.Ordinal);
        Assert.Equal([providerA.Name], factory.CandidateCallOrder);
    }

    [Fact]
    public async Task StreamPromptAsync_rejects_unsupported_reasoning_before_fallback_provider_io()
    {
        ProviderSettings providerA = MakeProvider("provider-a");

        providerA.Models =
        [
            new ModelEntry(ModelName)
            {
                Reasoning = new ModelReasoningSettings { WireDialect = ReasoningWireDialect.OpenRouter },
            },
        ];

        ProviderSettings providerB = MakeProvider("provider-b");

        RecordingChatClientFactory factory = new();

        factory.CandidateExceptions[providerA.Name] = new HttpRequestException("connection refused");

        ScriptingChatClient chatB = new();

        chatB.EnqueueStreamTokens("must not be called");

        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);

        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);

        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        PingRequest request = BaseRequest() with
        {
            Reasoning = new ReasoningRequestOptions(Effort: ReasoningEffortLevel.High),
        };

        List<IntelligenceEvent> events = await CollectStreamAsync(wizard, request);

        IntelligenceEvent error = Assert.Single(events, static e => e.Type == IntelligenceEventType.Error);

        Assert.Equal(ErrorCodes.Validation.UnsupportedReasoningControl, error.Data);
        Assert.Contains("does not declare reasoning capability", error.Message, StringComparison.Ordinal);
        Assert.Contains(providerB.Name, error.Message, StringComparison.Ordinal);
        Assert.Contains(ModelName, error.Message, StringComparison.Ordinal);
        Assert.Equal([providerA.Name], factory.CandidateCallOrder);
    }

    [Fact]
    public async Task ExecutePromptAsync_uses_healthy_compatible_candidate_when_first_configured_provider_is_unhealthy_and_incompatible()
    {
        ProviderSettings providerA = MakeProvider("provider-a");

        ProviderSettings providerB = MakeProvider("provider-b");

        providerB.Models =
        [
            new ModelEntry(ModelName)
            {
                Reasoning = new ModelReasoningSettings { WireDialect = ReasoningWireDialect.OpenRouter },
            },
        ];

        RecordingChatClientFactory factory = new();

        ScriptingChatClient chatB = new();

        chatB.EnqueueText("answer from compatible B");

        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);

        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);

        tracker.MarkFailed(providerA.Name);

        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        PingRequest request = BaseRequest() with
        {
            Reasoning = new ReasoningRequestOptions(BudgetTokens: 1024),
        };

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(request, InvocationContexts.AttendedSession(), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("answer from compatible B", result.Value.Text);
        Assert.Equal([providerB.Name], factory.CandidateCallOrder);
    }

    [Fact]
    public async Task StreamPromptAsync_uses_healthy_compatible_candidate_when_first_configured_provider_is_unhealthy_and_incompatible()
    {
        ProviderSettings providerA = MakeProvider("provider-a");

        ProviderSettings providerB = MakeProvider("provider-b");

        providerB.Models =
        [
            new ModelEntry(ModelName)
            {
                Reasoning = new ModelReasoningSettings { WireDialect = ReasoningWireDialect.OpenRouter },
            },
        ];

        RecordingChatClientFactory factory = new();

        ScriptingChatClient chatB = new();

        chatB.EnqueueStreamTokens("answer ", "from compatible B");

        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);

        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);

        tracker.MarkFailed(providerA.Name);

        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        PingRequest request = BaseRequest() with
        {
            Reasoning = new ReasoningRequestOptions(Effort: ReasoningEffortLevel.High),
        };

        List<IntelligenceEvent> events = await CollectStreamAsync(wizard, request);

        Assert.DoesNotContain(events, static e => e.Type == IntelligenceEventType.Error);
        Assert.Contains(events, static e => e.Type == IntelligenceEventType.Result);
        Assert.Equal([providerB.Name], factory.CandidateCallOrder);
    }

    [Fact]
    public async Task ContextPreview_uses_healthy_tool_capable_candidate_when_first_configured_provider_is_unhealthy()
    {
        ProviderSettings providerA = MakeProvider("provider-a");
        providerA.Models = [new ModelEntry(ModelName, SupportsTools: false)];

        ProviderSettings providerB = MakeProvider("provider-b");
        providerB.Models = [new ModelEntry(ModelName, SupportsTools: true)];

        ScriptingChatClient chatA = new();
        ScriptingChatClient chatB = new();

        RecordingChatClientFactory factory = new()
        {
            SingleResolver = () => MakeLease(chatA, providerA),
        };
        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);

        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);
        tracker.MarkFailed(providerA.Name);

        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        Result<ContextPreviewResult> preview = await wizard.PreviewContextAsync(
            new ContextPreviewRequest(
                Prompt: "inspect healthy fallback tools",
                Model: ModelName,
                NoRetrieval: true),
            InvocationContexts.AttendedSession(),
            CancellationToken.None);

        Assert.True(preview.IsSuccess);
        Assert.Contains(
            preview.Value.Tools,
            static tool => tool.Name == ArcanumLocalTimeTool.ToolName && tool.Included);
        Assert.Equal(providerB.Name, preview.Value.Provider);
        Assert.Equal(0, factory.SingleCallCount);
        Assert.Equal([providerB.Name], factory.CandidateCallOrder);
        Assert.Equal(0, chatA.DisposeCount);
        Assert.Equal(1, chatB.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamPromptAsync_does_not_fallback_after_visible_or_protected_reasoning_commit(
        bool protectedOnly)
    {
        ProviderSettings providerA = MakeProvider("provider-a");
        providerA.Models = [ReasoningModelEntry()];
        ProviderSettings providerB = MakeProvider("provider-b");
        providerB.Models = [ReasoningModelEntry()];

        TextReasoningContent reasoning = new(protectedOnly ? string.Empty : "visible reasoning");
        if (protectedOnly)
        {
            reasoning.ProtectedData = "opaque-provider-state";
        }

        ScriptingChatClient chatA = new();
        chatA.EnqueueReasoningThenStreamFailure(
            reasoning,
            new HttpRequestException("connection dropped after reasoning"));
        ScriptingChatClient chatB = new();
        chatB.EnqueueStreamTokens("must not be reached");
        RecordingChatClientFactory factory = new();
        factory.CandidateResolvers[providerA.Name] = () => MakeLease(chatA, providerA);
        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);
        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);
        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        List<IntelligenceEvent> events = await CollectStreamAsync(
            wizard,
            BaseRequest() with
            {
                Reasoning = new ReasoningRequestOptions(
                    Output: protectedOnly ? ReasoningOutputMode.None : ReasoningOutputMode.Summary),
            });

        Assert.Contains(events, static evt => evt.Type == IntelligenceEventType.Error);
        Assert.DoesNotContain(events, static evt => evt.Type == IntelligenceEventType.Result);
        if (protectedOnly)
        {
            Assert.DoesNotContain(
                events,
                static evt => evt.Type == IntelligenceEventType.Reasoning);
        }
        else
        {
            IntelligenceEvent reasoningFrame = Assert.Single(
                events,
                static evt => evt.Type == IntelligenceEventType.Reasoning);
            Assert.Equal("visible reasoning", reasoningFrame.Reasoning?.Text);
            Assert.True(
                events.IndexOf(reasoningFrame)
                < events.FindIndex(static evt => evt.Type == IntelligenceEventType.Error));
        }
        Assert.Equal([providerA.Name], factory.CandidateCallOrder);
        Assert.Equal(0, chatB.StreamingCallCount);
        Assert.False(tracker.IsHealthy(providerA.Name));
        ProviderHealthStatus failed = Assert.Single(
            tracker.GetAllStatuses(),
            status => status.ProviderName == providerA.Name);
        Assert.Equal(1, failed.ConsecutiveFailures);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task StreamPromptAsync_uses_resolved_fallback_streaming_reasoning_capability(
        bool supportsStreaming,
        bool expectsReasoning)
    {
        ProviderSettings providerA = MakeProvider("provider-a");
        ProviderSettings providerB = MakeProvider("provider-b");
        providerB.Models =
        [
            new ModelEntry(
                ModelName,
                Reasoning: supportsStreaming
                    ? new ModelReasoningSettings { WireDialect = ReasoningWireDialect.OpenRouter }
                    : null),
        ];
        ScriptingChatClient chatB = new();
        chatB.EnqueueStreamUpdates(new ChatResponseUpdate(
            ChatRole.Assistant,
            [
                new TextReasoningContent("fallback summary"),
                new TextContent("fallback answer"),
            ]));
        RecordingChatClientFactory factory = new();
        factory.CandidateExceptions[providerA.Name] = new HttpRequestException("connection refused");
        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);
        WizardIntelligenceProvider wizard = CreateWizard(
            factory,
            CreateTracker(healthFailureThreshold: 1),
            providerA,
            providerB);

        List<IntelligenceEvent> events = await CollectStreamAsync(wizard, BaseRequest());

        Assert.Equal([providerA.Name, providerB.Name], factory.CandidateCallOrder);
        Assert.Equal(
            expectsReasoning,
            events.Any(static evt => evt.Type == IntelligenceEventType.Reasoning));
        if (expectsReasoning)
        {
            ReasoningContentSegment? reasoning = Assert.Single(
                events,
                static evt => evt.Type == IntelligenceEventType.Reasoning).Reasoning;
            Assert.Equal("fallback summary", reasoning?.Text);
            Assert.Equal(ReasoningOutputMode.Summary, reasoning?.Output);
        }
        Assert.Contains(
            events,
            static evt => evt.Type == IntelligenceEventType.Token
                && evt.Data == "fallback answer");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecutePromptAsync_does_not_fallback_after_buffered_reasoning_commit(
        bool protectedOnly)
    {
        ProviderSettings providerA = MakeProvider("provider-a");
        providerA.Models = [ReasoningModelEntry()];
        ProviderSettings providerB = MakeProvider("provider-b");
        providerB.Models = [ReasoningModelEntry()];
        TextReasoningContent reasoning = new(protectedOnly ? string.Empty : "visible reasoning");
        if (protectedOnly)
        {
            reasoning.ProtectedData = "opaque-provider-state";
        }

        ScriptingChatClient chatA = new();
        chatA.EnqueueResponse(new ChatResponse(new MeAiChatMessage(
            ChatRole.Assistant,
            [
                reasoning,
                new FunctionCallContent(
                    ArcanumLocalTimeTool.ToolName,
                    ArcanumLocalTimeTool.ToolName,
                    new Dictionary<string, object?>()),
            ])));
        chatA.EnqueueException(new HttpRequestException("connection dropped during tool continuation"));
        ScriptingChatClient chatB = new();
        chatB.EnqueueText("must not be reached");
        RecordingChatClientFactory factory = new();
        factory.CandidateResolvers[providerA.Name] = () => MakeLease(chatA, providerA);
        factory.CandidateResolvers[providerB.Name] = () => MakeLease(chatB, providerB);
        ProviderHealthTracker tracker = CreateTracker(healthFailureThreshold: 1);
        WizardIntelligenceProvider wizard = CreateWizard(factory, tracker, providerA, providerB);

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(
            BaseRequest() with
            {
                DisableMcpTools = false,
                Reasoning = new ReasoningRequestOptions(
                    Output: protectedOnly ? ReasoningOutputMode.None : ReasoningOutputMode.Summary),
            },
            InvocationContexts.AttendedSession(),
            CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal([providerA.Name], factory.CandidateCallOrder);
        Assert.Equal(0, chatB.BufferedCallCount);
        Assert.False(tracker.IsHealthy(providerA.Name));
        ProviderHealthStatus failed = Assert.Single(
            tracker.GetAllStatuses(),
            status => status.ProviderName == providerA.Name);
        Assert.Equal(1, failed.ConsecutiveFailures);
    }

    // ===== Helpers =====

    private static ProviderHealthTracker CreateTracker(int healthFailureThreshold = 3) =>
        new(healthFailureThreshold);

    private static ProviderSettings MakeProvider(string name) => new()
    {
        Name = name,
        Type = AiProviderKind.OpenAICompatible,
        Endpoint = "https://example.test/v1",
        Models = [ModelName],
        ContextWindowLimit = 8192,
    };

    private static ModelEntry ReasoningModelEntry() =>
        new(
            ModelName,
            Reasoning: new ModelReasoningSettings
            {
                WireDialect = ReasoningWireDialect.OpenRouter,
            });

    private static ChatClientLease MakeLease(ScriptingChatClient chatClient, ProviderSettings provider) =>
        new(chatClient, provider, ModelName, ownedHttpClient: null);

    private static PingRequest BaseRequest() =>
        new(Prompt: "hello", Model: ModelName, WorkingDirectory: string.Empty, SkipSpellRouting: true, DisableMcpTools: true);

    private static InferenceContextBuilder CreateInferenceContextBuilder(
        IGrimoireRepository grimoire,
        ArcanumSettings settings)
    {
        InferenceTokenizerResolver tokenizerResolver = new(NullLogger<InferenceTokenizerResolver>.Instance);

        IContextCompressionService compression = new ContextCompressionService(
            grimoire,
            new TestOptionsSnapshot<ArcanumSettings>(settings),
            tokenizerResolver,
            NullLogger<ContextCompressionService>.Instance);

        return new InferenceContextBuilder(
            grimoire,
            new TestOptionsSnapshot<ArcanumSettings>(settings),
            NullLogger<InferenceContextBuilder>.Instance,
            compression);
    }

    /// <summary>
    /// The same direct construction these tests use, with the Covenant arm actually composed.
    /// </summary>
    /// <remarks>
    /// Exposed rather than duplicated because the provider takes thirty dependencies, and a second
    /// copy of that wiring is a second thing to drift. The gate is the only parameter that matters
    /// to the caller: it is registered unconditionally in production and passed by nobody in tests,
    /// which is the whole reason the dispatch path was unreachable.
    /// </remarks>
    internal static WizardIntelligenceProvider CreateCovenantWizard(
        IChatClientFactory factory,
        CovenantDispatchGate? covenantDispatch,
        FakeInferenceAuditLogger? auditLogger,
        params ProviderSettings[] providers) =>
        CreateCovenantWizard(factory, covenantDispatch, auditLogger, [], providers);

    /// <summary>Composes a Covenant turn with its actual advertised MCP catalog.</summary>
    internal static WizardIntelligenceProvider CreateCovenantWizard(
        IChatClientFactory factory,
        CovenantDispatchGate? covenantDispatch,
        FakeInferenceAuditLogger? auditLogger,
        IReadOnlyList<AITool> mcpTools,
        params ProviderSettings[] providers) =>
        CreateWizard(
            factory,
            healthTracker: null,
            withHealthTracker: false,
            new FakeGrimoireRepository(),
            covenantDispatch,
            auditLogger,
            covenantToolCapabilities: null,
            turnCommitter: null,
            mcpTools: mcpTools,
            covenantEgressGuard: null,
            covenantAuthority: null,
            mcpConnectionManager: null,
            providers);

    /// <summary>The exact persistence and authority ports owned by a staging fixture.</summary>
    internal sealed record CovenantStagingTurnPorts(
        ICovenantConnectionSource Connections,
        ICovenantOperationGate OperationGate,
        ICovenantAuthoritySnapshotProvider Authority,
        ICanonicalCampaignContextResolver Resolver,
        ISessionTurnClaimCoordinator Claims);

    /// <summary>Real durable ownership over the same initialized database and authority the fixture's Covenant gate uses.</summary>
    internal static CovenantStagingTurnPorts CreateCovenantStagingTurnPorts(
        ICovenantConnectionSource connections,
        ICovenantOperationGate operationGate,
        ICovenantAuthoritySnapshotProvider authority) =>
        new(
            connections,
            operationGate,
            authority,
            CreateCovenantStagingResolver(connections),
            new SessionTurnClaimStore(connections, new CovenantQuotaGuard(), Guid.NewGuid()));

    internal static ICanonicalCampaignContextResolver CreateCovenantStagingResolver(ICovenantConnectionSource connections) =>
        new CanonicalCampaignContextResolver(
            new SessionCampaignBindingReader(connections),
            UnregisteredCampaignRoots.Instance,
            new CampaignAvailabilityReader(connections));

    /// <summary>The completed turn's durable claim names its actual persisted assistant Entry.</summary>
    internal static async Task AssertCommittedCovenantTurnClaimAsync(ICovenantConnectionSource connections, Guid sessionId)
    {
        await using Microsoft.Data.Sqlite.SqliteCommand command = (await connections.GetOpenCoreConnectionAsync(CancellationToken.None)).CreateCommand();

        command.CommandText = """
            SELECT claim.StateCode, entry.Role
            FROM session_turn_claims claim
            JOIN "Entries" entry ON entry.Id = claim.AssistantEntryId AND entry.SessionId = claim.SessionId
            WHERE claim.SessionId = $session AND claim.AssistantEntryId = (
                SELECT Id FROM "Entries"
                WHERE SessionId = $session AND Role = $assistant
                ORDER BY Sequence DESC LIMIT 1);
            """;

        command.Parameters.AddWithValue("$session", sessionId.ToString("D").ToUpperInvariant());

        command.Parameters.AddWithValue("$assistant", (int)MessageRole.Assistant);

        await using Microsoft.Data.Sqlite.SqliteDataReader reader = await command.ExecuteReaderAsync(CancellationToken.None);

        Assert.True(await reader.ReadAsync(CancellationToken.None));

        Assert.Equal((int)SessionTurnClaimState.Committed, reader.GetInt32(0));

        Assert.Equal((int)MessageRole.Assistant, reader.GetInt32(1));

        Assert.False(await reader.ReadAsync(CancellationToken.None));
    }

    /// <summary>A provider composed for Covenant staging and genuine durable Session ownership.</summary>
    /// <remarks>
    /// The fixture supplies the dispatch gate, tool capability registry, claim preparer, real claim
    /// store/coordinator, and repository that begins the claimed reply. A missing atomic committer
    /// refuses before the provider is called. A separate publication-refusal fixture keeps these
    /// ownership ports and refuses only after staging, proving that neither the answer nor its batch
    /// can fall through to plain finalization.
    /// </remarks>
    internal static WizardIntelligenceProvider CreateCovenantStagingWizard(
        IChatClientFactory factory,
        CovenantDispatchGate covenantDispatch,
        CovenantToolCapabilityRegistry covenantToolCapabilities,
        IGrimoireRepository grimoire,
        IGrimoireTurnCommitter? turnCommitter,
        CovenantStagingTurnPorts stagingTurn,
        params ProviderSettings[] providers) =>
        CreateWizard(
            factory,
            healthTracker: null,
            withHealthTracker: false,
            grimoire,
            covenantDispatch,
            auditLogger: null,
            covenantToolCapabilities,
            turnCommitter,
            mcpTools: null,
            covenantEgressGuard: null,
            covenantAuthority: null,
            mcpConnectionManager: null,
            providers,
            stagingTurn);

    /// <summary>
    /// The staging composition again, with tools the model can call through the turn's own tool loop.
    /// </summary>
    /// <remarks>
    /// A tool reached this way runs where a production tool call runs: after the turn's ToolCall frame,
    /// in the iterator segment that follows it. A tool a scripted client calls from inside its own
    /// provider call runs before that frame instead, and cannot show what a model's tool call sees.
    /// </remarks>
    internal static WizardIntelligenceProvider CreateCovenantStagingWizardWithTools(
        IChatClientFactory factory,
        CovenantDispatchGate covenantDispatch,
        CovenantToolCapabilityRegistry covenantToolCapabilities,
        IGrimoireRepository grimoire,
        IGrimoireTurnCommitter? turnCommitter,
        IReadOnlyList<AITool> mcpTools,
        CovenantToolEgressGuard? covenantEgressGuard,
        ICovenantAuthoritySnapshotProvider? covenantAuthority,
        CovenantStagingTurnPorts stagingTurn,
        params ProviderSettings[] providers) =>
        CreateWizard(
            factory,
            healthTracker: null,
            withHealthTracker: false,
            grimoire,
            covenantDispatch,
            auditLogger: null,
            covenantToolCapabilities,
            turnCommitter,
            mcpTools,
            covenantEgressGuard,
            covenantAuthority,
            mcpConnectionManager: null,
            providers,
            stagingTurn);

    private static WizardIntelligenceProvider CreateWizard(
        IChatClientFactory factory,
        IProviderHealthTracker? healthTracker,
        params ProviderSettings[] providers) =>
        CreateWizard(factory, healthTracker, withHealthTracker: true, providers);

    private static WizardIntelligenceProvider CreateWizardWithMcp(
        IChatClientFactory factory,
        IProviderHealthTracker? healthTracker,
        FakeGrimoireRepository grimoire,
        IMcpConnectionManager mcpConnectionManager,
        IModelCallExecutor? executor,
        params ProviderSettings[] providers) =>
        CreateWizard(
            factory,
            healthTracker,
            withHealthTracker: true,
            grimoire,
            covenantDispatch: null,
            auditLogger: null,
            covenantToolCapabilities: null,
            turnCommitter: null,
            mcpTools: null,
            covenantEgressGuard: null,
            covenantAuthority: null,
            mcpConnectionManager,
            providers,
            executor: executor);

    private static WizardIntelligenceProvider CreateWizard(
        IChatClientFactory factory,
        IProviderHealthTracker? healthTracker,
        bool withHealthTracker,
        params ProviderSettings[] providers) =>
        CreateWizard(factory, healthTracker, withHealthTracker, new FakeGrimoireRepository(), providers);

    private static WizardIntelligenceProvider CreateWizard(
        IChatClientFactory factory,
        IProviderHealthTracker? healthTracker,
        bool withHealthTracker,
        FakeGrimoireRepository grimoire,
        params ProviderSettings[] providers) =>
        CreateWizard(factory, healthTracker, withHealthTracker, grimoire, null, null, null, null, null, null, null, null, providers);

    private static WizardIntelligenceProvider CreateWizard(
        IChatClientFactory factory,
        IProviderHealthTracker? healthTracker,
        bool withHealthTracker,
        IGrimoireRepository grimoire,
        CovenantDispatchGate? covenantDispatch,
        FakeInferenceAuditLogger? auditLogger,
        CovenantToolCapabilityRegistry? covenantToolCapabilities,
        IGrimoireTurnCommitter? turnCommitter,
        IReadOnlyList<AITool>? mcpTools,
        CovenantToolEgressGuard? covenantEgressGuard,
        ICovenantAuthoritySnapshotProvider? covenantAuthority,
        IMcpConnectionManager? mcpConnectionManager,
        ProviderSettings[] providers,
        CovenantStagingTurnPorts? stagingTurn = null,
        IModelCallExecutor? executor = null)
    {
        ArcanumSettings settings = new()
        {
            DefaultModel = ModelName,

            Providers = providers,

            Features = new FeatureSettings { Lexicon = false, ReasoningSummaries = true },
        };

        FakeWard ward = new();

        IMcpConnectionManager mcp = mcpConnectionManager ?? new FakeMcpConnectionManager(mcpTools ?? []);

        FakeCampaignRepository campaignRepository = new();

        ConfigurableSanctumGuard sanctumGuard = new();

        ServiceCollection ordinaryServices = new();

        ordinaryServices.AddSingleton<IGrimoireOrdinaryConnectionFactory>(
            new FixtureOrdinaryConnectionFactory());

        ServiceProvider ordinaryProvider = ordinaryServices.BuildServiceProvider();

        ISessionTurnClaimBeginStore? claimedBegin = stagingTurn is null
            ? null
            : grimoire as ISessionTurnClaimBeginStore
                ?? throw new InvalidOperationException("The staging fixture requires the real claimed turn-begin store.");

        GrimoireTurnWriter writer = new(
            grimoire,
            grimoire as ISessionTurnBeginStore ?? new FakeSessionTurnBeginStore(),
            new SessionEventHub(NullLogger<SessionEventHub>.Instance),
            NullLogger<GrimoireTurnWriter>.Instance,
            turnCommitter,
            claimedBeginStore: claimedBegin,
            claims: stagingTurn?.Claims);

        CampaignRollupTurnPreparer? preparer = stagingTurn is null ? null : new(
            new CampaignRollupStore(stagingTurn.Connections, CovenantSqliteConnectionInitializer.Instance),
            new TestOptionsMonitor<ArcanumSettings>(settings),
            stagingTurn.Resolver,
            stagingTurn.OperationGate,
            UnreachedLongRestPorts.Coordinator,
            UnreachedLongRestPorts.Maintenance,
            UnreachedLongRestPorts.Discovery,
            UnreachedLongRestPorts.Configuration,
            UnreachedLongRestPorts.RootEnricher,
            claimBegin: claimedBegin,
            sessionBegin: grimoire as ISessionTurnBeginStore,
            claims: stagingTurn.Claims,
            authoritySnapshot: stagingTurn.Authority);

        return new WizardIntelligenceProvider(
            factory,
            new TestOptionsSnapshot<ArcanumSettings>(settings),
            NullLogger<WizardIntelligenceProvider>.Instance,
            new FakeHttpClientFactory(),
            grimoire,
            mcp,
            campaignRepository,
            new ToolExecutionPipeline(
                new TestOptionsSnapshot<ArcanumSettings>(settings),
                ward,
                sanctumGuard,
                new NoOpSessionAttachmentStore(),
                NullLogger<ToolExecutionPipeline>.Instance,
                toolInvocationStore: null,
                covenantEgressGuard: covenantEgressGuard,
                covenantAuthority: covenantAuthority,
                grimoireTurnWriter: stagingTurn is null ? null : writer),
            writer,
            CreateInferenceContextBuilder(grimoire, settings),
            sanctumGuard,
            new ProcessResourceLimiter(),
            new NoopWeaveService(),
            new NoopDivinationService(),
            new NoopWorkspaceIndexingService(),
            new NoopSagaMemoryStore(),
            new SagaExtractionService(
                new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                new TestOptionsMonitor<ArcanumSettings>(settings),
                new GrimoireConnectionAdmissionGate(TimeProvider.System),
                NullLogger<SagaExtractionService>.Instance),
            new SemanticSpellRouter(
                new SpellWeaveCache(new NoopWeaveService(), new TestOptionsMonitor<ArcanumSettings>(settings), NullLogger<SpellWeaveCache>.Instance),
                new NoopWeaveService(),
                new TestOptionsMonitor<ArcanumSettings>(settings),
                NullLogger<SemanticSpellRouter>.Instance),
            new FakeLexiconService(),
            CreateUnusedDbContext(),
            auditLogger ?? new FakeInferenceAuditLogger(),
            new StructuredOutputValidator(),
            new InferenceTokenizerResolver(NullLogger<InferenceTokenizerResolver>.Instance),
            new NoOpSessionAttachmentStore(),
            new HumanPromptRegistry(),
            ordinaryProvider,
            stagingTurn?.Resolver ?? RefusingCampaignResolver.Instance,
            new RetroDownfall.Arcanum.Infrastructure.Weave.TapestryRetriever(
                new RetroDownfall.Arcanum.Infrastructure.Weave.TapestryStore(CreateUnusedDbContext()),
                new RetroDownfall.Arcanum.Api.Intelligence.ModelTokenEstimator(new InferenceTokenizerResolver(NullLogger<InferenceTokenizerResolver>.Instance)),
                NullLogger<RetroDownfall.Arcanum.Infrastructure.Weave.TapestryRetriever>.Instance),
            new TapestryInvocationValidator(ordinaryProvider.GetRequiredService<IServiceScopeFactory>(), new TestOptionsMonitor<ArcanumSettings>(settings),
                covenantAuthority ?? new UnestablishedTapestryAuthority()),
            withHealthTracker ? healthTracker : null,
            modelCallExecutor: executor,
            covenantDispatch: covenantDispatch,
            covenantToolCapabilities: covenantToolCapabilities,
            campaignRollups: preparer);
    }

    /// <summary>
    /// RAG Phase 3 — this fallback-loop test file never enables
    /// <c>Arcanum:Embeddings</c>, so <c>WizardIntelligenceProvider.RetrieveSemanticContextAsync</c>
    /// short-circuits before ever touching these dependencies. A syntactically-valid but never-opened
    /// <see cref="ArcanumDbContext"/> is sufficient (see the identical pattern and rationale in
    /// <c>WizardIntelligenceProviderTests.CreateUnusedDbContext</c>).
    /// </summary>
    private static ArcanumDbContext CreateUnusedDbContext()
    {
        DbContextOptions<ArcanumDbContext> options = new DbContextOptionsBuilder<ArcanumDbContext>()
            .UseSqlite("Data Source=:memory:")
            .UseModel(ArcanumDbContextModel.Instance)
            .Options;

        return new ArcanumDbContext(options, new NoopSecretStore(), new NoopPassphraseSource());
    }

    private static async Task<List<IntelligenceEvent>> CollectStreamAsync(
        WizardIntelligenceProvider wizard,
        PingRequest request)
    {
        List<IntelligenceEvent> events = [];

        await foreach (IntelligenceEvent evt in wizard.StreamPromptAsync(request, InvocationContexts.AttendedSession(), CancellationToken.None))
        {
            events.Add(evt);
        }

        return events;
    }

    private sealed class OpaqueStreamConstructionFailure(IModelCallExecutor inner) : IModelCallExecutor
    {
        internal int StreamCalls { get; private set; }

        public Task<ModelCallOutcome> ExecuteBufferedAsync(IChatClient client, IList<ChatMessage> messages, ChatOptions options,
            ITurnBudget budget, ModelCallPurpose purpose, CancellationToken cancellationToken, ModelCallContext? context = null) =>
            inner.ExecuteBufferedAsync(client, messages, options, budget, purpose, cancellationToken, context);

        public IAsyncEnumerable<ModelCallUpdate> ExecuteStreamingAsync(IChatClient client, IList<ChatMessage> messages, ChatOptions options,
            ITurnBudget budget, ModelCallPurpose purpose, CancellationToken cancellationToken, ModelCallContext? context = null)
        {
            StreamCalls++;

            if (StreamCalls == 1) throw new HttpRequestException("opaque model stream construction failed");

            return inner.ExecuteStreamingAsync(client, messages, options, budget, purpose, cancellationToken, context);
        }
    }

    // ===== Test doubles =====

    private sealed class ProviderHealthTracker(int failureThreshold) : IProviderHealthTracker
    {
        private readonly int _failureThreshold = Math.Max(1, failureThreshold);
        private readonly Dictionary<string, ProviderHealthStatus> _statuses =
            new(StringComparer.Ordinal);

        public event Action<ProviderHealthStatus>? HealthChanged;

        public bool IsHealthy(string providerName) =>
            !_statuses.TryGetValue(providerName, out ProviderHealthStatus? status)
            || status.IsHealthy;

        public void MarkFailed(string providerName)
        {
            bool wasHealthy = IsHealthy(providerName);
            int failures = _statuses.TryGetValue(providerName, out ProviderHealthStatus? status)
                ? status.ConsecutiveFailures + 1
                : 1;
            ProviderHealthStatus updated = new(
                providerName,
                failures < _failureThreshold,
                DateTimeOffset.UtcNow,
                failures);
            _statuses[providerName] = updated;

            if (wasHealthy != updated.IsHealthy)
            {
                HealthChanged?.Invoke(updated);
            }
        }

        public void MarkHealthy(string providerName)
        {
            bool wasHealthy = IsHealthy(providerName);
            ProviderHealthStatus updated = new(
                providerName,
                true,
                DateTimeOffset.UtcNow,
                0);
            _statuses[providerName] = updated;

            if (!wasHealthy)
            {
                HealthChanged?.Invoke(updated);
            }
        }

        public IReadOnlyList<ProviderHealthStatus> GetAllStatuses() =>
            _statuses.Values.ToArray();

        public void Remove(string providerName) => _ = _statuses.Remove(providerName);
    }

    private sealed class NoopWeaveService : IWeaveService
    {
        public bool IsAvailable => false;

        public Task<Result<Embedding<float>>> EmbedAsync(string text, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Embeddings stays disabled in this test file.");

        public Task<Result<Embedding<float>[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Embeddings stays disabled in this test file.");

        public Task<Result<(string Chunk, int Offset)[]>> ChunkAsync(string text, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Embeddings stays disabled in this test file.");
    }

    private sealed class NoopDivinationService : IDivinationService
    {
        public Task<Result<DivinationResult[]>> SearchAsync(
            string tableName,
            string primaryKeyColumn,
            string embeddingColumn,
            Embedding<float> queryEmbedding,
            int maxResults,
            float similarityThreshold,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Embeddings stays disabled in this test file.");

        public Task<Result<DivinationResult[]>> SearchScopedAsync(
            string tableName,
            string primaryKeyColumn,
            string embeddingColumn,
            string scopeTableName,
            string scopeJoinColumn,
            string scopeFilterColumn,
            string scopeFilterValue,
            Embedding<float> queryEmbedding,
            int maxResults,
            float similarityThreshold,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Embeddings stays disabled in this test file.");

        public Task<Result<DivinationResult[]>> SearchCampaignScopedAsync(
            string tableName,
            string primaryKeyColumn,
            string embeddingColumn,
            DivinationCampaignScope scope,
            Embedding<float> queryEmbedding,
            int maxResults,
            float similarityThreshold,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Embeddings stays disabled in this test file.");
    }

    private sealed class NoopWorkspaceIndexingService : IWorkspaceIndexingService
    {
        public string ResolveIndexedWorkspacePath(string workspacePath) => Path.GetFullPath(workspacePath);

        public void RegisterWorkspace(string workspacePath)
        {
        }

        public void UnregisterWorkspace(string workspacePath)
        {
        }

        public Result<WorkspaceIndexQueueDisposition> QueueIndexNow(string workspacePath) =>
            Result<WorkspaceIndexQueueDisposition>.Success(WorkspaceIndexQueueDisposition.Accepted);
    }

    /// <summary>RAG Phase 4 — Saga stays disabled in this test file, so <see cref="ISagaMemoryStore"/> is never touched.</summary>
    private sealed class NoopSagaMemoryStore : ISagaMemoryStore
    {
        public Task<SagaMemoryWriteOutcome> InsertAsync(
            string id,
            string content,
            DateTimeOffset createdAt,
            Guid? sessionId,
            string? tags,
            string? source,
            float[] embedding,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task<int> CountAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task<int> CountBySessionAsync(Guid sessionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task<SagaMemoryDto[]> ListAsync(string? query, Guid? sessionId, MemoryScope scope, int limit, int offset, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task<SagaMemoryCurationRow[]> ListCurationRowsAsync(string? query, Guid? sessionId, MemoryScope scope, int limit, int offset, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task<bool> AnyRetrievableAsync(MemoryScope scope, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task<IReadOnlyDictionary<string, SagaMemoryDto>> GetByIdsAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task<SagaMemoryCurationRow?> ReadCurationRowAsync(string id, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task<SagaCurationOutcome> RetireAsync(
            string id, byte[] expectedContentDigest, DateTimeOffset retiredAt, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task<SagaCurationOutcome> ReinstateAsync(
            string id,
            byte[] expectedContentDigest,
            float[] embedding,
            DateTimeOffset reinstatedAt,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task<SagaCurationOutcome> CorrectAsync(
            string id,
            byte[] expectedContentDigest,
            string content,
            float[] embedding,
            DateTimeOffset correctedAt,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task<SagaCurationOutcome> SetPinAsync(
            string id, bool pinned, DateTimeOffset changedAt, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task<bool> DeleteAsync(string id, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task DeleteAllAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task<SagaStats> GetStatsAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task<DateTimeOffset?> GetWatermarkAsync(Guid sessionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");

        public Task SetWatermarkAsync(Guid sessionId, DateTimeOffset lastExtractedEntryCreatedAt, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Unused: Saga stays disabled in this test file.");
    }

    private sealed class NoopSecretStore : ISecretStore
    {
        public Task<string?> GetApiKeyAsync() => throw new NotSupportedException("Unused in RAG-disabled scenarios.");

        public Task<SecretStoreReadResult> GetApiKeyReadResultAsync() => throw new NotSupportedException("Unused in RAG-disabled scenarios.");

        public Task SaveApiKeyAsync(string apiKey) => throw new NotSupportedException("Unused in RAG-disabled scenarios.");

        public Task<string?> GetGrimoireEncryptionSecretAsync() => throw new NotSupportedException("Unused in RAG-disabled scenarios.");

        public Task SaveGrimoireEncryptionSecretAsync(string encryptionSecret) => throw new NotSupportedException("Unused in RAG-disabled scenarios.");
    }

    private sealed class NoopPassphraseSource : IGrimoireDbPassphraseSource
    {
        public string Passphrase => throw new NotSupportedException("Unused: DbContextOptions is pre-configured so OnConfiguring never reads this.");

        public void SetPassphrase(string passphrase) =>
            throw new NotSupportedException("Unused: DbContextOptions is pre-configured so OnConfiguring never reads this.");
    }

    private sealed class RecordingChatClientFactory : IChatClientFactory
    {
        public List<string> CandidateCallOrder { get; } = [];

        public Dictionary<string, Func<ChatClientLease>> CandidateResolvers { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, Exception> CandidateExceptions { get; } = new(StringComparer.Ordinal);

        public int SingleCallCount { get; private set; }

        public Exception? SingleCallException { get; set; }

        public Func<ChatClientLease>? SingleResolver { get; set; }

        public Task<ChatClientLease> ResolveClientAsync(string? targetModel, CancellationToken cancellationToken)
        {
            SingleCallCount++;

            if (SingleCallException is not null)
            {
                throw SingleCallException;
            }

            if (SingleResolver is not null)
            {
                return Task.FromResult(SingleResolver());
            }

            throw new InvalidOperationException("No AI model could be resolved.");
        }

        public Task<ChatClientLease> ResolveClientAsync(ProviderSettings provider, string resolvedModel, CancellationToken cancellationToken)
        {
            CandidateCallOrder.Add(provider.Name);

            if (CandidateExceptions.TryGetValue(provider.Name, out Exception? ex))
            {
                throw ex;
            }

            if (CandidateResolvers.TryGetValue(provider.Name, out Func<ChatClientLease>? resolver))
            {
                return Task.FromResult(resolver());
            }

            throw new InvalidOperationException($"No resolver configured for provider '{provider.Name}'.");
        }
    }

    private sealed class ScriptingChatClient : IChatClient
    {
        private readonly Queue<Func<CancellationToken, Task<ChatResponse>>> _buffered = new();

        private readonly Queue<Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>> _streaming = new();

        public int BufferedCallCount { get; private set; }

        public int StreamingCallCount { get; private set; }

        public int DisposeCount { get; private set; }

        /// <summary>The messages each provider call was sent, in call order.</summary>
        public List<IReadOnlyList<MeAiChatMessage>> SentMessages { get; } = [];

        public void EnqueueText(string text) =>
            _buffered.Enqueue(_ => Task.FromResult(new ChatResponse(new MeAiChatMessage(ChatRole.Assistant, text))));

        public void EnqueueResponse(ChatResponse response) =>
            _buffered.Enqueue(_ => Task.FromResult(response));

        public void EnqueueException(Exception ex) =>
            _buffered.Enqueue(_ => throw ex);

        public void EnqueueStreamTokens(params string[] tokens) =>
            _streaming.Enqueue(_ => StreamTokens(tokens));

        public void EnqueueHeldStream(
            TaskCompletionSource entered,
            TaskCompletionSource release,
            TaskCompletionSource? unwound = null) =>
            _streaming.Enqueue(token => HoldBeforeFirstUpdate(entered, release, unwound, token));

        public void EnqueueStreamUpdates(params ChatResponseUpdate[] updates) =>
            _streaming.Enqueue(_ => StreamUpdates(updates));

        public void EnqueueReasoningThenStreamFailure(
            TextReasoningContent reasoning,
            Exception exception) =>
            _streaming.Enqueue(_ => ReasoningThenFail(reasoning, exception));

        /// <summary>A refused socket: the enumerator faults before any update arrives.</summary>
        public void EnqueueStreamException(Exception exception) =>
            _streaming.Enqueue(_ => FailBeforeFirstUpdate(exception));

        public void Dispose()
        {
            DisposeCount++;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<MeAiChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            BufferedCallCount++;

            SentMessages.Add(messages.ToList());

            if (_buffered.Count == 0)
            {
                throw new InvalidOperationException("No scripted buffered response remaining.");
            }

            return _buffered.Dequeue()(cancellationToken);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<MeAiChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            StreamingCallCount++;

            SentMessages.Add(messages.ToList());

            if (_streaming.Count == 0)
            {
                throw new InvalidOperationException("No scripted streaming response remaining.");
            }

            return _streaming.Dequeue()(cancellationToken);
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> HoldBeforeFirstUpdate(
            TaskCompletionSource entered,
            TaskCompletionSource release,
            TaskCompletionSource? unwound,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            try
            {
                entered.TrySetResult();

                await release.Task.WaitAsync(cancellationToken);

                yield return new ChatResponseUpdate(ChatRole.Assistant, "released");
            }
            finally
            {
                unwound?.TrySetResult();
            }
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> StreamTokens(
            IEnumerable<string> tokens,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (string token in tokens)
            {
                cancellationToken.ThrowIfCancellationRequested();

                yield return new ChatResponseUpdate(ChatRole.Assistant, token);

                await Task.Yield();
            }
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> StreamUpdates(
            IEnumerable<ChatResponseUpdate> updates,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (ChatResponseUpdate update in updates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return update;
                await Task.Yield();
            }
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> ReasoningThenFail(
            TextReasoningContent reasoning,
            Exception exception,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            yield return new ChatResponseUpdate(ChatRole.Assistant, [reasoning]);

            await Task.Yield();

            throw exception;
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> FailBeforeFirstUpdate(
            Exception exception,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await Task.Yield();

            throw exception;

#pragma warning disable CS0162 // Required so the compiler treats this as an iterator.
            yield break;
#pragma warning restore CS0162
        }
    }

    private sealed class FakeGrimoireRepository : IGrimoireRepository, ISessionTurnBeginStore
    {
        /// <summary>
        /// An existing Session the request continues. A begin against it appends the user
        /// <c>Entry</c> and the empty assistant <c>Entry</c> the real repository writes, and every
        /// read returns a fresh snapshot, as a query would.
        /// </summary>
        public Session? ExistingSession { get; init; }

        public Task<Session?> GetSessionAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(
                ExistingSession is { } existing && existing.Id == id
                    ? new Session { Id = existing.Id, Entries = existing.Entries.ToList() }
                    : null);

        public Task<Session?> GetSessionHeaderAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<Session?>(null);

        /// <summary>
        /// Every begin writes a Session (when the request carries none), a user <c>Entry</c> and an
        /// empty assistant <c>Entry</c>, so the call count is the count of persisted user turns.
        /// </summary>
        public List<(Guid? RequestedSessionId, string Prompt)> BeginCalls { get; } = [];

        public List<Guid> DiscardedAssistantEntryIds { get; } = [];

        public Task<(Guid SessionId, Guid AssistantEntryId)> BeginAssistantReplyAsync(
            Guid? sessionId,
            string prompt,
            string model,
            CancellationToken cancellationToken = default)
        {
            BeginCalls.Add((sessionId, prompt));

            Guid assistantEntryId = Guid.NewGuid();

            if (ExistingSession is { } existing && existing.Id == sessionId)
            {
                existing.Entries.Add(new Entry
                {
                    Id = Guid.NewGuid(),
                    SessionId = existing.Id,
                    Role = MessageRole.User,
                    Content = prompt,
                    CreatedAt = DateTimeOffset.UtcNow,
                });

                existing.Entries.Add(new Entry
                {
                    Id = assistantEntryId,
                    SessionId = existing.Id,
                    Role = MessageRole.Assistant,
                    Content = string.Empty,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            }

            return Task.FromResult((sessionId ?? Guid.NewGuid(), assistantEntryId));
        }

        public ValueTask<Result<Guid>> CreateBoundSessionAsync(
            CanonicalCampaignContext campaign,
            string title,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result<Guid>.Success(Guid.NewGuid()));

        public async ValueTask<Result<AssistantReplyBeginReceipt>> BeginAssistantReplyAsync(
            Guid existingSessionId,
            CanonicalCampaignContext campaign,
            string prompt,
            string model,
            CancellationToken cancellationToken)
        {
            (Guid sessionId, Guid assistantEntryId) = await BeginAssistantReplyAsync(
                existingSessionId,
                prompt,
                model,
                cancellationToken);

            return Result<AssistantReplyBeginReceipt>.Success(
                new AssistantReplyBeginReceipt(
                    sessionId,
                    Guid.NewGuid(),
                    assistantEntryId,
                    new SessionTurnInputPreflight(sessionId, campaign.Binding, 0, 0)));
        }

        public List<string> FinalizedContents { get; } = [];

        public List<Guid> FinalizedAssistantEntryIds { get; } = [];

        public Task FinalizeAssistantEntryAsync(Guid assistantEntryId, string fullContent, CancellationToken cancellationToken = default)
        {
            FinalizedContents.Add(fullContent);

            FinalizedAssistantEntryIds.Add(assistantEntryId);

            return Task.CompletedTask;
        }

        public Task DiscardAssistantEntryAsync(Guid assistantEntryId, CancellationToken cancellationToken = default)
        {
            DiscardedAssistantEntryIds.Add(assistantEntryId);

            return Task.CompletedTask;
        }

        public Task AppendToolInteractionAsync(
            Guid sessionId,
            string toolName,
            string arguments,
            string result,
            string modelUsed,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SaveCompletedExchangeAsync(string userPrompt, string assistantText, string modelUsed, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<List<GrimoireEntryDto>?> GetSessionEntriesAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<List<GrimoireEntryDto>?>(null);

        public Task<List<GrimoireEntryDto>?> GetRecentSessionEntriesAsync(Guid sessionId, int takeLast, CancellationToken cancellationToken = default) =>
            Task.FromResult<List<GrimoireEntryDto>?>(null);

        public Task<GrimoireEntryDto?> GetEntryByIdAsync(Guid sessionId, Guid entryId, CancellationToken cancellationToken = default) =>
            Task.FromResult<GrimoireEntryDto?>(null);

        public Task<bool> DeleteEntryAsync(Guid sessionId, Guid entryId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<bool> SetEntryPinnedAsync(Guid sessionId, Guid entryId, bool pinned, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<int> GetPinnedEntryCountAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<List<Guid>> GetSessionsNeedingSummarizationAsync(int threshold, DateTime idleCutoff, CancellationToken cancellationToken = default) =>
            Task.FromResult(new List<Guid>());

        public Task<List<Entry>> GetUnsummarizedEntriesAsync(Guid sessionId, DateTime watermark, int batchSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(new List<Entry>());

        public Task<bool> SessionExistsAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task IncrementSessionTokensAsync(Guid sessionId, long totalTokens, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task IncrementSessionTokensAndCostAsync(Guid sessionId, long totalTokens, decimal costUsd, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<decimal> GetTodaySpendAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0m);

        public Task AdvanceCampaignLogWatermarkAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task UpdateSessionCampaignRollupAsync(Guid sessionId, string summary, DateTime lastSummarizedMessageAt, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<string?> ReadLoreAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<LoreDto> ScribeLoreAsync(string key, string value, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LoreDto(key, value, DateTime.UtcNow));

        public Task<bool> DeleteLoreAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<ListPageResult<LoreDto>> ListLoreAsync(int? limit = null, int offset = 0, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ListPageResult<LoreDto>([], false));

        public Task<LoreDto?> GetLoreAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<LoreDto?>(null);

        public Task<Result<string>> SearchArchivesAsync(string query, int maxResults, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success(string.Empty));

        public Task RecordWorkspaceContextAsync(WorkspaceContext context, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<WorkspaceContext?> GetLatestWorkspaceContextAsync(string workspacePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkspaceContext?>(null);
    }

    private sealed class FakeWard : IWard
    {
        public Task<WardResolution> WardAsync(
            string wardId,
            string toolName,
            JsonDocument? arguments,
            string? sessionId,
            TimeSpan timeout,
            CancellationToken cancellationToken) =>
            Task.FromResult(new WardResolution(true, null, DateTimeOffset.UtcNow));

        public ResolveStatus Resolve(string wardId, bool allow, string? reason) =>
            ResolveStatus.Success;

        public WardResolution RecordAutomaticResolution(
            string wardId,
            bool allowed,
            string? reason,
            WardResolutionOrigin origin) =>
            new(allowed, reason, DateTimeOffset.UtcNow, origin);

        public IReadOnlyList<ActiveWard> GetActiveWards() => [];
    }

    private sealed class FakeMcpConnectionManager(IReadOnlyList<AITool>? tools = null) : IMcpConnectionManager
    {
        /// <summary>Thrown by the next tool discovery only, as an MCP server that is briefly unreachable.</summary>
        public Exception? NextDiscoveryFailure { get; set; }

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<Result> StartAsync(string name, string? workingDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result> StopAsync(string name, string? workingDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result> RestartAsync(string name, string? workingDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<McpServerInfo?> GetStatusAsync(string name, string? workingDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult<McpServerInfo?>(null);

        public Task<McpServerInfo[]> GetAllStatusesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Array.Empty<McpServerInfo>());

        public Task<IReadOnlyList<AITool>> GetAvailableToolsAsync(string? workingDirectory, CancellationToken cancellationToken = default)
        {
            if (NextDiscoveryFailure is { } failure)
            {
                NextDiscoveryFailure = null;

                return Task.FromException<IReadOnlyList<AITool>>(failure);
            }

            return Task.FromResult<IReadOnlyList<AITool>>(tools ?? []);
        }

        public Task<AIFunction?> GetToolAsync(
            string serverName,
            string toolName,
            string? workingDirectory,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<AIFunction?>(null);

        public Task<List<McpServerStatusDto>> GetServerStatusesAsync(string workingDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult(new List<McpServerStatusDto>());

        public Task ReloadAsync(string workingDirectory, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<Result> TrustWorkspaceAsync(string workingDirectory, string? expectedConfigDigest = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
    }

    private sealed class FakeCampaignRepository : ICampaignRepository
    {
        /// <summary>
        /// The canonical context these tests invoke with names a placeholder Campaign that no scenario registers. A turn bound to a Campaign
        /// reads that Campaign's row, so every identifier stands for an ordinary Campaign with its Sanctum off.
        /// </summary>
        public Task<Campaign?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<Campaign?>(
                new Campaign
                {
                    Id = id,
                    Name = "plain-campaign",
                    NameLower = "plain-campaign",
                    Path = string.Empty,
                    Type = Core.Workspaces.WorkspaceType.Custom,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });

        public Task<Campaign?> GetByPathAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<Campaign?>(null);

        // No root is registered in these scenarios, so the exact match, which finds none, is the whole answer.
        public Task<Campaign?> GetByContainedPathAsync(string path, CancellationToken cancellationToken = default) =>
            GetByPathAsync(path, cancellationToken);

        public Task<Campaign?> GetBySpelledPathAsync(string path, CancellationToken cancellationToken = default) =>
            GetByContainedPathAsync(path, cancellationToken);

        public Task<Campaign?> GetByNameAsync(string name, CancellationToken cancellationToken = default) =>
            Task.FromResult<Campaign?>(null);

        public Task<ListPageResult<Campaign>> ListAsync(
            Core.Workspaces.WorkspaceType? typeFilter,
            int? limit = null,
            int offset = 0,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ListPageResult<Campaign>([], false));

        public Task<Result<Campaign>> AddAsync(Campaign campaign, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<Campaign>.Success(campaign));

        public Task<Result<Campaign>> UpdateHeaderAsync(Campaign campaign, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<Campaign>.Success(campaign));

        public Task<Result<Campaign>> UpdateSettingsAsync(Campaign campaign, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<Campaign>.Success(campaign));

        public Task<Result<Campaign>> UpdateSanctumAsync(Campaign campaign, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<Campaign>.Success(campaign));

        public Task<Result<Campaign>> UpdateWorkspaceAsync(Campaign campaign, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<Campaign>.Success(campaign));

        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<int> CountAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }

    private sealed class ConfigurableSanctumGuard : ISanctumGuard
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
                    Core.Platform.ResourceLimitKind resource,
                    string limitValue,
                    string? actualValue,
                    CancellationToken ct = default) =>
                    Task.CompletedTask;
    }

    private sealed class UnestablishedTapestryAuthority : ICovenantAuthoritySnapshotProvider
    {
        public CovenantAuthoritySnapshot? Current => null;
    }
}
