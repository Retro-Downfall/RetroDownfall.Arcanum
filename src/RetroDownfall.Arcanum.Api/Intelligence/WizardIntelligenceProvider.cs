using RetroDownfall.Arcanum.Infrastructure.Guild;
using RetroDownfall.Arcanum.Core.Guild;
using NativeModelCallExecutor = RetroDownfall.Arcanum.Api.Intelligence.ModelCallExecutor;
using System.Buffers;
using System.Collections.Concurrent;
using RetroDownfall.Arcanum.Core.Serialization;
using RetroDownfall.Arcanum.Infrastructure.Familiars;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Environment;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Intelligence.OpenAi;
using RetroDownfall.Arcanum.Core.Intelligence.WebResearch;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Platform;
using RetroDownfall.Arcanum.Core.Resilience;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Sanctum;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Core.Storage.Entities;
using RetroDownfall.Arcanum.Core.Telemetry;
using RetroDownfall.Arcanum.Core.Mcp;
using RetroDownfall.Arcanum.Core.Weave;
using RetroDownfall.Arcanum.Core.Weave.Tapestry;
using RetroDownfall.Arcanum.Core.Lexicon;
using RetroDownfall.Arcanum.Core.Memory;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Api.Intelligence.MemoryRecall;
using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Api.Intelligence.Tools;
using RetroDownfall.Arcanum.Api.Intelligence.Guardrails;
using RetroDownfall.Arcanum.Api.Intelligence.Subagents;
using RetroDownfall.Arcanum.Api.Intelligence.MemoryDelegation;
using RetroDownfall.Arcanum.Api.Intelligence.TurnEngine;
using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Infrastructure.Data.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Hosting;
using RetroDownfall.Arcanum.Infrastructure.Intelligence;
using RetroDownfall.Arcanum.Infrastructure.Intelligence.Spells;
using RetroDownfall.Arcanum.Infrastructure.Repositories;
using RetroDownfall.Arcanum.Infrastructure.Workspaces;
using RetroDownfall.Arcanum.Infrastructure.Workspaces.CodingTools;
using MeAiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace RetroDownfall.Arcanum.Api.Intelligence;

[ExcludeFromCodeCoverage] // Reason: intelligence hub coordinating external LLM providers, MCP tools, and Grimoire persistence; covered via WizardIntelligenceProvider scenario matrix and ApiHost integration tests.
public sealed partial class WizardIntelligenceProvider(
    IChatClientFactory chatClientFactory,
    IOptionsSnapshot<ArcanumSettings> settings,
    ILogger<WizardIntelligenceProvider> logger,
    IHttpClientFactory httpClientFactory,
    IGrimoireRepository grimoire,
    IMcpConnectionManager mcpConnectionManager,
    ICampaignRepository campaignRepository,
    ToolExecutionPipeline toolExecutionPipeline,
    GrimoireTurnWriter grimoireTurnWriter,
    InferenceContextBuilder inferenceContextBuilder,
    ISanctumGuard sanctumGuard,
    IProcessResourceLimiter processResourceLimiter,
    IWeaveService weaveService,
    IDivinationService divinationService,
    IWorkspaceIndexingService workspaceIndexingService,
    ISagaMemoryStore sagaMemoryStore,
    SagaExtractionService sagaExtractionService,
    SemanticSpellRouter semanticSpellRouter,
    ILexiconService lexiconService,
    ArcanumDbContext db,
    IInferenceAuditLogger inferenceAuditLogger,
    StructuredOutputValidator structuredOutputValidator,
    InferenceTokenizerResolver tokenizerResolver,
    ISessionAttachmentStore sessionAttachmentStore,
    IHumanPromptRegistry humanPromptRegistry,
    IServiceProvider serviceProvider,
    ICanonicalCampaignContextResolver campaignResolver,
    ITapestryRetriever tapestryRetriever,
    TapestryInvocationValidator tapestryInvocationValidator,
    IProviderHealthTracker? healthTracker = null,
    GuardrailsPipeline? guardrailsPipeline = null,
    IModelCallExecutor? modelCallExecutor = null,
    ITurnRunWriter? turnRunWriter = null,
    Lazy<ITurnExecutionFacade>? turnCoordinator = null,
    IModelTokenEstimator? modelTokenEstimator = null,
    IWebResearchProviderCatalog? webResearchProviderCatalog = null,
    SessionContextPinMaterializer? sessionContextPinMaterializer = null,
    ISubagentRunner? subagentRunner = null,
    ISessionAttachmentRetrievalService? sessionAttachmentRetrieval = null,
    IAttachmentMemoryProvenanceStore? attachmentMemoryProvenanceStore = null,
    CovenantDispatchGate? covenantDispatch = null,
    CovenantToolCapabilityRegistry? covenantToolCapabilities = null,
    CampaignRollupTurnPreparer? campaignRollups = null) : IArcanumIntelligenceProvider, IContextPreviewService, ITurnPipelineRunner
{
    /// <summary>
    /// The token allowance charged for one emitted Covenant section's headings, notice, and fences.
    /// </summary>
    /// <remarks>
    /// Deliberately generous. The exact framing lives inside the prompt builder, and a budget that
    /// guessed low would admit a section the context gate then had to evict, turning an admission
    /// receipt into a description of a prompt that never went out.
    /// </remarks>
    private const ulong CovenantSectionFramingTokenAllowance = 64;

    private sealed class CovenantScopeOwnership(CovenantTurnScope scope, ArcanumInvocationContext invocation,
        MemoryRecallResponseLifetime? recallResponses) : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _disposed, 1) != 0 || recallResponses?.TryRetain(invocation, scope) == true
                ? ValueTask.CompletedTask : scope.DisposeAsync();
    }

    private readonly TokenAccountingDependencies _tokenAccounting =
        TokenAccountingDependencies.Create(
            modelTokenEstimator,
            modelCallExecutor,
            tokenizerResolver,
            logger,
            tapestryInvocationValidator);

    private IModelTokenEstimator ModelTokenEstimator => _tokenAccounting.Estimator;

    private IModelCallExecutor ModelCallExecutor => _tokenAccounting.Executor;

    private readonly CompatibilityDiagnostics? _compatibilityDiagnostics = serviceProvider.GetService<CompatibilityDiagnostics>();

    private readonly Lazy<ITurnExecutionFacade>? _turnCoordinator = turnCoordinator;

    private readonly ICanonicalCampaignContextResolver _campaignResolver = campaignResolver;

    /// <summary>
    /// Ordinary connection admission, resolved as a required service of the container that composed
    /// this provider.
    /// </summary>
    /// <remarks>
    /// Required, and resolved here rather than on use. Both halves used to be optional — a nullable
    /// <see cref="IServiceProvider" /> parameter defaulting to <c>null</c> and a <c>GetService</c>
    /// lookup — so a provider composed without connection admission was built happily and failed six
    /// thousand lines later, on a live turn, at the first workspace-chunk join. Omitting the
    /// container is now a compile error and omitting the registration is a composition-time throw.
    /// </remarks>
    private readonly IGrimoireOrdinaryConnectionFactory _ordinaryConnections =
        serviceProvider.GetRequiredService<IGrimoireOrdinaryConnectionFactory>();

    private const string PublicInferenceFailureMessage =
        PublicInferenceErrorMessages.NativeGenericFailure;

    private const string PublicModelResolutionFailureMessage =
        PublicInferenceErrorMessages.ModelNotConfigured;

    private const string AskHumanUnavailableMessage =
        "ask_human is only available during attended streaming turns with a live human-response channel.";

    /// <summary>
    /// How long the per-call `finally` waits for an abandoned tool invocation to finish before
    /// giving up on it. Bounded so a client disconnect during a hung/uncancelled tool call cannot
    /// block the unwind indefinitely; the tool's own cancellation behavior is a separate concern.
    /// </summary>
    private static readonly TimeSpan ToolTaskAbandonmentGrace = TimeSpan.FromSeconds(3);

    private static readonly ArcanumLocalTimeTool _localTimeTool = new();

    private static readonly ArcanumSystemInfoTool _systemInfoTool = new();

    public async Task<Result<PromptTurnResult>> ExecutePromptAsync(
        PingRequest request,
        ArcanumInvocationContext invocationContext,
        CancellationToken cancellationToken,
        InferenceAuditContext? auditContext = null)
    {
        ArgumentNullException.ThrowIfNull(invocationContext);

        return await ResolveCoordinator()
            .ExecuteBufferedAsync(
                request,
                invocationContext,
                cancellationToken,
                auditContext)
            .ConfigureAwait(false);
    }

    public async IAsyncEnumerable<IntelligenceEvent> StreamPromptAsync(
        PingRequest request,
        ArcanumInvocationContext invocationContext,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        InferenceAuditContext? auditContext = null)
    {
        ArgumentNullException.ThrowIfNull(invocationContext);

        await foreach (IntelligenceEvent frame in ResolveCoordinator()
            .ExecuteIntelligenceStreamAsync(
                request,
                invocationContext,
                cancellationToken,
                auditContext)
            .WithCancellation(cancellationToken)
            .ConfigureAwait(false))
        {
            yield return frame;
        }
    }

    private ITurnExecutionFacade ResolveCoordinator()
    {
        if (_turnCoordinator is not null)
        {
            return _turnCoordinator.Value;
        }

        return new TurnExecutionCoordinator(new TurnEngine.TurnEngine(this,
            providerWork: (ModelCallExecutor as NativeModelCallExecutor)?.WorkCoordinator, settings: settings));
    }

    /// <summary>
    /// Acquires this logical run's one Covenant scope, or the inert one.
    /// </summary>
    /// <remarks>
    /// Called once per logical turn and shared by every provider candidate, every retry, and every
    /// tool round. A second acquisition inside the run would open a second bounded read, and the two
    /// could straddle a mutation another turn published in between — which is exactly the drift the
    /// single-plan rule exists to prevent.
    ///
    /// <para>A host that composed no Covenant arm gets the inert scope rather than a null, so the
    /// dispatch path below reads one shape whether or not the gate exists.</para>
    /// </remarks>
    private ValueTask<Result<CovenantTurnScope>> BeginCovenantTurnAsync(
        PingRequest request,
        ArcanumInvocationContext invocationContext,
        CancellationToken cancellationToken) =>
        SubagentExecutionAmbient.Protection is { } protection
            ? ValueTask.FromResult(Result<CovenantTurnScope>.Success(CovenantTurnScope.ForMemoryDelegation(
                SubagentExecutionAmbient.MemoryDelegation?.ChildId ?? Guid.NewGuid(), protection, SubagentExecutionAmbient.Sources, logger)))
            : covenantDispatch is null
            ? ValueTask.FromResult(Result<CovenantTurnScope>.Success(CovenantTurnScope.NotEligible(logger)))
            : covenantDispatch.BeginTurnAsync(
                invocationContext,
                Guid.NewGuid(),
                request.SessionId,
                cancellationToken);

    async Task ITurnPipelineRunner.RunBufferedIntoEmitterAsync(
        TurnExecutionRequest request,
        TurnEventEmitter emitter,
        InferenceAuditContext? auditContext,
        CancellationToken cancellationToken)
    {
        await emitter
            .EmitAsync(new RunStarted(emitter.NextCorrelation()), cancellationToken)
            .ConfigureAwait(false);

        StreamingIntelligenceMapper mapper = new();

        async ValueTask EmitBufferedFrameAsync(
            IntelligenceEvent frame,
            CancellationToken frameCancellationToken)
        {
            if (frame.Type is IntelligenceEventType.Error
                or IntelligenceEventType.Result)
            {
                return;
            }

            foreach (TurnEvent mapped in mapper.Map(frame, emitter))
            {
                await emitter
                    .EmitAsync(mapped, frameCancellationToken)
                    .ConfigureAwait(false);
            }
        }

        Result<PromptTurnResult> result = await ExecutePromptCoreAsync(
                request.Request,
                request.InvocationContext,
                cancellationToken,
                auditContext,
                EmitBufferedFrameAsync)
            .ConfigureAwait(false);

        if (result.IsSuccess)
        {
            PromptTurnResult turn = result.Value;

            await emitter
                .EmitAsync(
                    new RunCompleted(
                        emitter.NextCorrelation(),
                        turn.Text,
                        turn.Usage,
                        turn.ToolCalls,
                        turn.FinishReason,
                        turn.Warnings,
                        request.Request.SessionId,
                        StructuredOutputWarning: turn.Warnings.Count > 0)
                    {
                        ModelUsed = turn.ModelUsed,
                        Notices = turn.Notices,
                        Reasoning = turn.Reasoning,
                        Sensitivity = turn.Sensitivity,
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            return;
        }

        await emitter
            .EmitAsync(
                new RunFailed(
                    emitter.NextCorrelation(),
                    result.Error,
                    TurnTerminationReason.PipelineFailure,
                    Usage: null,
                    Warnings: [],
                    Interrupted: false,
                    PartialText: null),
                cancellationToken)
            .ConfigureAwait(false);
    }

    async Task ITurnPipelineRunner.RunStreamingIntoEmitterAsync(
        TurnExecutionRequest request,
        TurnEventEmitter emitter,
        InferenceAuditContext? auditContext,
        CancellationToken cancellationToken)
    {
        await emitter
            .EmitAsync(new RunStarted(emitter.NextCorrelation()), cancellationToken)
            .ConfigureAwait(false);

        bool terminalEmitted = false;

        StreamingIntelligenceMapper mapper = new();

        await foreach (IntelligenceEvent frame in StreamPromptCoreAsync(
                request.Request,
                request.InvocationContext,
                cancellationToken,
                auditContext)
            .WithCancellation(cancellationToken)
            .ConfigureAwait(false))
        {
            foreach (TurnEvent mapped in mapper.Map(frame, emitter))
            {
                await emitter.EmitAsync(mapped, cancellationToken).ConfigureAwait(false);

                if (mapped.IsTerminal)
                {
                    terminalEmitted = true;
                }
            }
        }

        if (!terminalEmitted && !emitter.TerminalEmitted)
        {
            await emitter
                .EmitAsync(
                    new RunAbandoned(
                        emitter.NextCorrelation(),
                        new Error(ErrorCodes.Hub.Error, "Streaming turn ended without a terminal frame."),
                        TurnTerminationReason.Cancelled,
                        Usage: null,
                        Warnings: [],
                        Interrupted: true,
                        PartialText: null),
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private sealed class StreamingIntelligenceMapper
    {
        private IntelligenceEvent? _pendingToolError;

        private readonly StringBuilder _answer = new();

        private readonly List<ReasoningContentRun> _reasoning = [];

        public IEnumerable<TurnEvent> Map(IntelligenceEvent frame, TurnEventEmitter emitter)
        {
            TurnEventCorrelation correlation = emitter.NextCorrelation();

            switch (frame.Type)
            {
                case IntelligenceEventType.Status:
                    yield return new TurnStatusChanged(correlation, frame.Message)
                    {
                        DeliveryAcknowledgement = frame.DeliveryAcknowledgement,
                        Notices = frame.Notices,
                    };

                    yield break;

                case IntelligenceEventType.SessionBound:
                    {
                        string? idText = frame.Data ?? frame.Message;

                        if (Guid.TryParse(idText, out Guid sessionId))
                        {
                            yield return new SessionBound(correlation, sessionId);
                        }

                        yield break;
                    }

                case IntelligenceEventType.ConversationBound:
                    yield break;

                case IntelligenceEventType.Context when frame.ContextBreakdown is { } breakdown:
                    yield return new ContextAccounted(correlation, breakdown);
                    yield break;

                case IntelligenceEventType.Context:
                    yield break;

                case IntelligenceEventType.ProviderCall when frame.ProviderCall is { } progress:
                    yield return new ProviderCallObserved(correlation, progress);

                    yield break;

                case IntelligenceEventType.Token:
                    string text = frame.Data ?? frame.Message;
                    _ = _answer.Append(text);
                    yield return new TextDelta(correlation, text);

                    yield break;

                case IntelligenceEventType.Reasoning when frame.Reasoning is { Text.Length: > 0 } reasoning:
                    AppendReasoning(reasoning);

                    yield return new ReasoningDelta(correlation, reasoning);

                    yield break;

                case IntelligenceEventType.Reasoning:
                    yield break;

                case IntelligenceEventType.ToolCall:
                    yield return new ToolCallProposed(
                        correlation,
                        frame.ToolCall?.CallId ?? Guid.NewGuid().ToString("N"),
                        frame.ToolCall?.Name ?? frame.Message,
                        frame.ToolCall?.ArgumentsJson ?? frame.Data ?? string.Empty,
                        ToolCallDisposition.ServerExecution,
                        frame.ToolCall?.PreserveProviderCallId ?? false);

                    yield break;

                case IntelligenceEventType.Warded:
                    yield return new ApprovalRequested(
                        correlation,
                        frame.WardId ?? string.Empty,
                        frame.ToolName ?? frame.Message,
                        frame.Arguments?.GetRawText() ?? string.Empty,
                        frame.Origin);

                    yield break;

                case IntelligenceEventType.WardResolved:
                    yield return new ApprovalResolved(
                        correlation,
                        frame.WardId ?? string.Empty,
                        frame.ToolName ?? frame.Message,
                        frame.Allowed == true,
                        frame.Reason,
                        frame.Origin);

                    yield break;

                case IntelligenceEventType.ToolError:
                    _pendingToolError = frame;

                    yield break;

                case IntelligenceEventType.ToolResult:
                    bool toleratedFailure = _pendingToolError is not null;

                    bool failed = toleratedFailure || frame.ToolOutcome is not null;

                    // The failure reason rides on Data; Message carries the tool name, so reading it
                    // first would report "read_file" as the error text. Message stays as the
                    // fallback for producers that only populate it.
                    string? publicError = _pendingToolError?.Data ?? _pendingToolError?.Message;

                    _pendingToolError = null;

                    yield return new ToolInvocationCompleted(
                        correlation,
                        frame.ToolCall?.CallId ?? string.Empty,
                        frame.ToolCall?.Name ?? frame.Message,
                        frame.ToolCall?.ArgumentsJson ?? string.Empty,
                        frame.Data ?? frame.Message,
                        Failed: failed,
                        Denied: frame.ToolDenied,
                        ToleratedFailure: toleratedFailure,
                        PublicErrorText: publicError,
                        Duration: TimeSpan.Zero,
                        AttachmentPostProcessed: false) { ToolOutcome = frame.ToolOutcome, FailureEvidence = frame.FailureEvidence };

                    yield break;

                case IntelligenceEventType.AttachmentRefreshed when frame.AttachmentRefresh is { } refresh:
                    yield return new AttachmentRefreshed(correlation, refresh);
                    yield break;

                case IntelligenceEventType.AttachmentRefreshed:
                    yield break;

                case IntelligenceEventType.Result:
                    yield return new RunCompleted(
                        correlation,
                        _answer.ToString(),
                        frame.Usage,
                        ToolCalls: null,
                        frame.FinishReason,
                        frame.Warnings,
                        SessionId: null,
                        StructuredOutputWarning: frame.Warnings.Count > 0)
                    {
                        Notices = frame.Notices,
                        Reasoning = _reasoning
                            .Select(static run => run.Materialize())
                            .ToArray(),
                    };

                    yield break;

                case IntelligenceEventType.Error:
                    // Every error frame is built by ErrorFrame and carries its typed code; Hub.Error
                    // is only the backstop for a frame that arrives without one.
                    yield return new RunFailed(
                        correlation,
                        new Error(frame.Data ?? ErrorCodes.Hub.Error, frame.Message) { ContextOverflow = frame.ContextOverflow, FailureEvidence = frame.FailureEvidence },
                        TurnTerminationReason.PipelineFailure,
                        frame.Usage,
                        frame.Warnings,
                        Interrupted: false,
                        PartialText: null);

                    yield break;

                default:
                    yield break;
            }
        }

        private void AppendReasoning(ReasoningContentSegment reasoning)
        {
            if (_reasoning.Count > 0 && _reasoning[^1].Output == reasoning.Output)
            {
                _reasoning[^1].Append(reasoning.Text);
                return;
            }

            _reasoning.Add(new ReasoningContentRun(reasoning));
        }
    }

    private sealed class ReasoningContentRun
    {
        private readonly StringBuilder _text;

        public ReasoningContentRun(ReasoningContentSegment initial)
        {
            Output = initial.Output;
            _text = new StringBuilder(initial.Text);
        }

        public ReasoningOutputMode Output { get; }

        public void Append(string text) => _ = _text.Append(text);

        public ReasoningContentSegment Materialize() => new(_text.ToString(), Output);
    }

    private sealed class BufferedOutputFrameAccumulator
    {
        private readonly List<BufferedOutputRun> _runs = [];

        public bool HasToken { get; private set; }

        public void Clear()
        {
            _runs.Clear();
            HasToken = false;
        }

        public void AppendToken(string modelCallId, string text)
        {
            HasToken = true;
            Append(modelCallId, IntelligenceEventType.Token, output: null, text);
        }

        public void AppendReasoning(
            string modelCallId,
            ReasoningContentSegment reasoning) =>
            Append(
                modelCallId,
                IntelligenceEventType.Reasoning,
                reasoning.Output,
                reasoning.Text);

        public IEnumerable<IntelligenceEvent> Materialize()
        {
            foreach (BufferedOutputRun run in _runs)
            {
                string text = run.Text.ToString();
                yield return run.Type == IntelligenceEventType.Reasoning
                    ? new IntelligenceEvent(
                        IntelligenceEventType.Reasoning,
                        text,
                        Reasoning: new ReasoningContentSegment(text, run.Output!.Value))
                    : new IntelligenceEvent(
                        IntelligenceEventType.Token,
                        string.Empty,
                        text);
            }
        }

        private void Append(
            string modelCallId,
            IntelligenceEventType type,
            ReasoningOutputMode? output,
            string text)
        {
            if (_runs.Count > 0
                && _runs[^1].ModelCallId == modelCallId
                && _runs[^1].Type == type
                && _runs[^1].Output == output)
            {
                _ = _runs[^1].Text.Append(text);
                return;
            }

            _runs.Add(new BufferedOutputRun(
                modelCallId,
                type,
                output,
                new StringBuilder(text)));
        }

        private sealed record BufferedOutputRun(
            string ModelCallId,
            IntelligenceEventType Type,
            ReasoningOutputMode? Output,
            StringBuilder Text);
    }

    private async Task<Result<PromptTurnResult>> ExecutePromptCoreAsync(
        PingRequest request,
        ArcanumInvocationContext invocationContext,
        CancellationToken cancellationToken = default,
        InferenceAuditContext? auditContext = null,
        Func<IntelligenceEvent, CancellationToken, ValueTask>?
            eventSink = null)
    {
        if (invocationContext.GuildBinding is GuildProviderCallBinding guild)
            return await ExecuteGuildPromptCoreAsync(guild, request, cancellationToken).ConfigureAwait(false);

        if (invocationContext.GuildBinding is not null || GuildMemoryAccess.IsGuildInvocation)
        {
            return Result<PromptTurnResult>.Failure(GuildContextUnavailable);
        }

        MemoryDelegationRootBinding? memoryDelegation = MemoryDelegationRootBinding.TryCapture(request, invocationContext);

        string prompt = request.Prompt;

        Result guardrailsInput = await FilterGuardrailsInputAsync(request, cancellationToken).ConfigureAwait(false);

        if (guardrailsInput.IsFailure)
        {
            return Result<PromptTurnResult>.Failure(guardrailsInput.Error);
        }

        Result preflight = PingRequestPreflightValidator.Validate(
            request,
            settings.Value);

        if (preflight.IsFailure)
        {
            return Result<PromptTurnResult>.Failure(preflight.Error);
        }

        if (!InferenceContextBuilder.HasStatelessMessages(request) && string.IsNullOrWhiteSpace(prompt))
        {
            return Result<PromptTurnResult>.Failure(new Error(ErrorCodes.Validation.InvalidPrompt, "Prompt is required."));
        }

        CancellationToken callerToken = cancellationToken;

        CancellationToken inferenceToken = callerToken;

        (SessionRecoveryCheckpointRecord Checkpoint, ProviderSettings Provider, string Model)? recoveryRoute = null;

        if (request.RecoveryCheckpointId is not null)
        {
            var resolved = await ResolveRecoveryRouteAsync(request, invocationContext, inferenceToken).ConfigureAwait(false);

            if (resolved.IsFailure) return Result<PromptTurnResult>.Failure(resolved.Error);

            recoveryRoute = resolved.Value;
        }

        bool resilienceEnabled = recoveryRoute is null && (healthTracker is not null || memoryDelegation is not null);

        Result<CovenantTurnScope> covenantAcquisition = await BeginCovenantTurnAsync(request, invocationContext, cancellationToken)
            .ConfigureAwait(false);

        if (covenantAcquisition.IsFailure)
        {
            return covenantAcquisition.Error;
        }

        CovenantTurnScope covenantScope = covenantAcquisition.Value;

        CovenantScopeOwnership covenantScopeOwner = new(covenantScope, invocationContext,
            serviceProvider?.GetService<MemoryRecallResponseLifetime>());

        if (memoryDelegation is not null) covenantScope.BindProtection(memoryDelegation.CaptureOutputProtection);

        try
        {
            if (!resilienceEnabled)
            {
                ChatClientLease singleLease;

                using (ChatClientFactory.ResolutionObservation resolution = ChatClientFactory.ObserveResolution(chatClientFactory))
                {
                    try
                    {
                        singleLease = recoveryRoute is { } selected
                            ? await chatClientFactory.ResolveClientAsync(selected.Provider, selected.Model, inferenceToken).ConfigureAwait(false)
                            : await chatClientFactory.ResolveClientAsync(request.Model, inferenceToken).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex)
                    {
                        LogModelResolutionFailure(resolution.Consume(ex), ex);

                        return Result<PromptTurnResult>.Failure(new Error(ErrorCodes.Hub.Model, PublicModelResolutionFailureMessage));
                    }
                }

                using (singleLease)
                {
                    Result capabilityValidation = ValidateModelCapabilitiesForCandidate(
                        request,
                        singleLease.Provider,
                        singleLease.ResolvedModel,
                        settings.Value.Features.Reasoning);

                    if (capabilityValidation.IsFailure)
                    {
                        return Result<PromptTurnResult>.Failure(capabilityValidation.Error);
                    }

                    InferenceAttemptResult single = await DrainBufferedInferenceAttemptAsync(
                            singleLease,
                            request,
                            invocationContext,
                            inferenceToken,
                            callerToken,
                            auditContext,
                            eventSink,
                            covenantScope: covenantScope,
                            memoryDelegation: memoryDelegation)
                        .ConfigureAwait(false);

                    return single.Result;
                }
            }

            return await ExecutePromptWithFallbackAsync(
                    request,
                    invocationContext,
                    inferenceToken,
                    callerToken,
                    auditContext,
                    eventSink,
                    covenantScope,
                    memoryDelegation)
                .ConfigureAwait(false);
        }
        finally
        {
            await covenantScopeOwner.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<Result<PromptTurnResult>> ExecutePromptWithFallbackAsync(
        PingRequest request,
        ArcanumInvocationContext invocationContext,
        CancellationToken inferenceToken,
        CancellationToken callerToken,
        InferenceAuditContext? auditContext,
        Func<IntelligenceEvent, CancellationToken, ValueTask>?
            eventSink,
        CovenantTurnScope? covenantScope = null,
        MemoryDelegationRootBinding? memoryDelegation = null)
    {
        IReadOnlyList<(ProviderSettings Provider, string CanonicalModelId)> candidates =
            memoryDelegation is null
                ? ProviderResolver.ResolveCandidates(settings.Value, request.Model, healthTracker)
                : MemoryDelegationNativeCandidates.Resolve(settings.Value, request.Model, healthTracker);

        if (candidates.Count == 0)
        {
            LogModelResolutionFailure(ChatClientFactory.ResolutionFailureReason.NoConfiguredCandidate);

            return Result<PromptTurnResult>.Failure(memoryDelegation is null
                ? new Error(ErrorCodes.Hub.Model, PublicModelResolutionFailureMessage)
                : MemoryDelegationNativeCandidates.Unavailable());
        }

        Result<PromptTurnResult> lastFailure = Result<PromptTurnResult>.Failure(
            new Error(ErrorCodes.Hub.Model, PublicModelResolutionFailureMessage));

        // Built once for the whole logical run and shared by every candidate (DESIGN §10.7.2).
        TurnContextSeed seed = new();

        try
        {
            for (int attemptIndex = 0; attemptIndex < candidates.Count; attemptIndex++)
            {
                (ProviderSettings provider, string resolvedModel) = candidates[attemptIndex];

                bool isLastAttempt = attemptIndex == candidates.Count - 1;

                // Configuration may have changed since the ordered candidate set was captured.
                if (memoryDelegation is not null && !MemoryDelegationNativeCandidates.SupportsTools(provider, resolvedModel))
                {
                    lastFailure = Result<PromptTurnResult>.Failure(MemoryDelegationNativeCandidates.Unavailable());

                    continue;
                }

                Result capabilityValidation = ValidateModelCapabilitiesForCandidate(
                    request,
                    provider,
                    resolvedModel,
                    settings.Value.Features.Reasoning);

                if (capabilityValidation.IsFailure)
                {
                    return lastFailure = Result<PromptTurnResult>.Failure(capabilityValidation.Error);
                }

                ChatClientLease lease;

                using (ChatClientFactory.ResolutionObservation resolution = ChatClientFactory.ObserveResolution(chatClientFactory))
                {
                    try
                    {
                        lease = await chatClientFactory.ResolveClientAsync(provider, resolvedModel, inferenceToken).ConfigureAwait(false);
                    }
                    catch (ProviderWorkDeferredException)
                    {
                        throw;
                    }
                    catch (OperationCanceledException) when (InferenceWorkAttempt.IsCancellationRequested(callerToken))
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        InferenceWorkAttempt.OperatorStopToken.ThrowIfCancellationRequested();

                        // Only mark the provider unhealthy for a genuine connectivity failure — matching
                        // the inference-failure handling below (attempt.IsConnectivityFailure). A lease
                        // construction error can also be a local misconfiguration or transient overload,
                        // neither of which means the provider itself is down; marking it failed regardless
                        // would incorrectly drain its health status and could take it out of rotation for
                        // unrelated reasons.
                        bool isConnectivityFailure = chatClientFactory is not ChatClientFactory
                            && IsConnectivityFailure(ex, callerToken);

                        if (isConnectivityFailure)
                        {
                            healthTracker?.MarkFailed(provider.Name);
                        }

                        LogModelResolutionFailure(resolution.Consume(ex), ex, provider, resolvedModel);

                        lastFailure = Result<PromptTurnResult>.Failure(new Error(
                            ErrorCodes.Hub.Error,
                            chatClientFactory is ChatClientFactory ? PublicInferenceFailureMessage : BuildInferenceFailureMessage(provider, ex)));

                        if (!isConnectivityFailure || isLastAttempt)
                        {
                            return lastFailure;
                        }

                        continue;
                    }
                }

                using (lease)
                {
                    // The concrete lease can differ from the settings used for preflight/resolution.
                    if (memoryDelegation is not null && !MemoryDelegationNativeCandidates.SupportsTools(lease.Provider, lease.ResolvedModel))
                    {
                        return lastFailure = Result<PromptTurnResult>.Failure(MemoryDelegationNativeCandidates.Unavailable());
                    }

                    InferenceAttemptResult attempt = await DrainBufferedInferenceAttemptAsync(
                            lease,
                            request,
                            invocationContext,
                            inferenceToken,
                            callerToken,
                            auditContext,
                            eventSink,
                            seed,
                            canFallBack: !isLastAttempt,
                            covenantScope,
                            memoryDelegation)
                        .ConfigureAwait(false);

                    if (attempt.IsConnectivityFailure)
                    {
                        healthTracker?.MarkFailed(provider.Name);
                    }

                    if (attempt.Result.IsSuccess)
                    {
                        if (!attempt.IsConnectivityFailure)
                        {
                            healthTracker?.MarkHealthy(provider.Name);
                        }

                        return attempt.Result;
                    }

                    lastFailure = attempt.Result;

                    bool eligibleForFallback = attempt.IsConnectivityFailure
                        && !attempt.ProviderCommitted
                        && !isLastAttempt;
                    if (!eligibleForFallback)
                    {
                        return lastFailure;
                    }

                    if (ModelCallExecutor is not NativeModelCallExecutor)
                    {
                        logger.LogWarning(
                            "Provider {ProviderName} inference failed with a connectivity error (fallback candidate {Attempt}/{CandidateCount}); trying next candidate.",
                            provider.Name,
                            attemptIndex + 1,
                            candidates.Count);
                    }
                }
            }
        }
        finally
        {
            await ResolveDeferredTurnAsync(seed, !InferenceWorkAttempt.IsCancellationRequested(callerToken) && lastFailure.IsFailure ? lastFailure.Error : null).ConfigureAwait(false);
        }

        return lastFailure;
    }

    /// <summary>
    /// Applies model-capability validation to the actual resolved lease candidate before provider
    /// I/O. Both direct and resilience-enabled paths use this gate so unsupported explicit controls
    /// are rejected consistently with provider/model-specific diagnostics.
    /// </summary>
    private static Result ValidateModelCapabilitiesForCandidate(
        PingRequest request,
        ProviderSettings provider,
        string resolvedModel,
        bool featuresReasoningEnabled)
    {
        ModelEntry? modelEntry =
            ProviderResolver.TryResolveModelEntry(provider, resolvedModel, out ModelEntry? entry)
                ? entry
                : null;

        Result reasoning = ReasoningRequestValidator.ValidateForModel(
            request.Reasoning,
            modelEntry,
            featuresReasoningEnabled,
            resolvedModel,
            provider.Name);

        return reasoning.IsFailure
            ? reasoning
            : ClientToolCapabilityValidator.ValidateForModel(
                request,
                modelEntry,
                resolvedModel,
                provider.Name);
    }

    private async Task<InferenceAttemptResult> DrainBufferedInferenceAttemptAsync(
        ChatClientLease lease,
        PingRequest request,
        ArcanumInvocationContext invocationContext,
        CancellationToken inferenceToken,
        CancellationToken callerToken,
        InferenceAuditContext? auditContext,
        Func<IntelligenceEvent, CancellationToken, ValueTask>?
            eventSink,
        TurnContextSeed? seed = null,
        bool canFallBack = false,
        CovenantTurnScope? covenantScope = null,
        MemoryDelegationRootBinding? memoryDelegation = null)
    {
        StreamFailureClassification classification = new();

        try
        {
            await foreach (IntelligenceEvent frame in RunInferenceAttemptAsync(
                    lease,
                    request,
                    invocationContext,
                    request.Prompt,
                    TurnResponseMode.Buffered,
                    classification,
                    inferenceToken,
                    callerToken,
                    auditContext,
                    seed,
                    canFallBack,
                    covenantScope,
                    memoryDelegation)
                .ConfigureAwait(false))
            {
                if (eventSink is not null)
                {
                    await eventSink(frame, callerToken).ConfigureAwait(false);
                }
            }
        }
        catch (ProviderWorkDeferredException)
        {
            throw;
        }
        catch (OperationCanceledException) when (InferenceWorkAttempt.IsCancellationRequested(callerToken))
        {
            throw;
        }
        catch (Exception ex) when (ModelCallExecutor is NativeModelCallExecutor)
        {
            LogPipelineFailure(lease.Provider, lease.ResolvedModel, request.SessionId, ex);

            return new InferenceAttemptResult(
                Result<PromptTurnResult>.Failure(classification.LocalFailure(PublicInferenceFailureMessage)),
                IsConnectivityFailure: false,
                classification.ProviderCommitted);
        }

        if (classification.BufferedTerminal is { } terminal)
        {
            return new InferenceAttemptResult(
                terminal,
                classification.IsConnectivityFailure,
                classification.ProviderCommitted);
        }

        return new InferenceAttemptResult(
            Result<PromptTurnResult>.Failure(
                new Error(ErrorCodes.Hub.Error, PublicInferenceFailureMessage)),
            classification.IsConnectivityFailure,
            classification.ProviderCommitted);
    }

    private async IAsyncEnumerable<IntelligenceEvent> StreamPromptCoreAsync(
        PingRequest request,
        ArcanumInvocationContext invocationContext,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        InferenceAuditContext? auditContext = null)
    {
        if (invocationContext.GuildBinding is not null || GuildMemoryAccess.IsGuildInvocation)
        {
            yield return ErrorFrame(GuildContextUnavailable);

            yield break;
        }

        string prompt = request.Prompt;

        Result guardrailsInput = await FilterGuardrailsInputAsync(request, cancellationToken).ConfigureAwait(false);

        if (guardrailsInput.IsFailure)
        {
            yield return ErrorFrame(guardrailsInput.Error);

            yield break;
        }

        Result streamPreflight = PingRequestPreflightValidator.Validate(
            request,
            settings.Value);

        if (streamPreflight.IsFailure)
        {
            yield return ErrorFrame(streamPreflight.Error);

            yield break;
        }

        if (!InferenceContextBuilder.HasStatelessMessages(request) && string.IsNullOrWhiteSpace(prompt))
        {
            yield return ErrorFrame(new Error(ErrorCodes.Validation.InvalidPrompt, "Prompt is required."));

            yield break;
        }

        CancellationToken callerToken = cancellationToken;

        CancellationToken inferenceToken = callerToken;

        (SessionRecoveryCheckpointRecord Checkpoint, ProviderSettings Provider, string Model)? recoveryRoute = null;

        if (request.RecoveryCheckpointId is not null)
        {
            var resolved = await ResolveRecoveryRouteAsync(request, invocationContext, inferenceToken).ConfigureAwait(false);

            if (resolved.IsFailure)
            {
                yield return ErrorFrame(resolved.Error);

                yield break;
            }

            recoveryRoute = resolved.Value;
        }

        bool resilienceEnabled = recoveryRoute is null && healthTracker is not null;

        // One scope for the whole streamed run, disposed with the enumerator so that an abandoned
        // stream releases the turn lease as reliably as a completed one.
        Result<CovenantTurnScope> covenantAcquisition =
            await BeginCovenantTurnAsync(request, invocationContext, cancellationToken).ConfigureAwait(false);

        if (covenantAcquisition.IsFailure)
        {
            yield return ErrorFrame(covenantAcquisition.Error);

            yield break;
        }

        CovenantTurnScope streamCovenantScope = covenantAcquisition.Value;

        await using CovenantScopeOwnership streamCovenantOwner = new(streamCovenantScope, invocationContext,
            serviceProvider?.GetService<MemoryRecallResponseLifetime>());

        if (!resilienceEnabled)
        {
            InvalidOperationException? resolveFailure = null;

            ChatClientLease? leaseOrNull = null;

            ChatClientFactory.ResolutionFailureReason reason = ChatClientFactory.ResolutionFailureReason.Unknown;

            using (ChatClientFactory.ResolutionObservation resolution = ChatClientFactory.ObserveResolution(chatClientFactory))
            {
                try
                {
                    leaseOrNull = recoveryRoute is { } selected
                        ? await chatClientFactory.ResolveClientAsync(selected.Provider, selected.Model, inferenceToken).ConfigureAwait(false)
                        : await chatClientFactory.ResolveClientAsync(request.Model, inferenceToken).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    resolveFailure = ex;

                    reason = resolution.Consume(ex);
                }
            }

            if (resolveFailure is not null)
            {
                LogModelResolutionFailure(reason, resolveFailure);

                yield return ErrorFrame(new Error(ErrorCodes.Hub.Model, PublicModelResolutionFailureMessage));

                yield break;
            }

            ChatClientLease singleLease = leaseOrNull!;

            Result capabilityValidation = ValidateModelCapabilitiesForCandidate(
                request,
                singleLease.Provider,
                singleLease.ResolvedModel,
                settings.Value.Features.Reasoning);

            if (capabilityValidation.IsFailure)
            {
                singleLease.Dispose();

                yield return ErrorFrame(capabilityValidation.Error);

                yield break;
            }

            StreamFailureClassification singleClassification = new();

            IAsyncEnumerator<IntelligenceEvent> singleEnumerator = RunInferenceAttemptAsync(
                singleLease,
                request,
                invocationContext,
                prompt,
                TurnResponseMode.Streaming,
                singleClassification,
                inferenceToken,
                callerToken,
                auditContext,
                covenantScope: streamCovenantScope).GetAsyncEnumerator(inferenceToken);

            Exception? singleMoveFailure = null;

            try
            {
                while (true)
                {
                    bool moved;

                    try
                    {
                        moved = await singleEnumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (ProviderWorkDeferredException)
                    {
                        throw;
                    }
                    catch (OperationCanceledException) when (InferenceWorkAttempt.IsCancellationRequested(callerToken))
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        singleMoveFailure = ex;

                        break;
                    }

                    if (!moved)
                    {
                        yield break;
                    }

                    yield return singleEnumerator.Current;
                }
            }
            finally
            {
                await singleEnumerator.DisposeAsync().ConfigureAwait(false);

                singleLease.Dispose();
            }

            if (singleMoveFailure is not null)
            {
                LogPipelineFailure(singleLease.Provider, singleLease.ResolvedModel, request.SessionId, singleMoveFailure);

                yield return ErrorFrame(singleClassification.LocalFailure(PublicInferenceFailureMessage),
                    singleClassification.PartialReplyDropped);
            }

            yield break;
        }

        IReadOnlyList<(ProviderSettings Provider, string CanonicalModelId)> streamCandidates =
            ProviderResolver.ResolveCandidates(settings.Value, request.Model, healthTracker);

        if (streamCandidates.Count == 0)
        {
            LogModelResolutionFailure(ChatClientFactory.ResolutionFailureReason.NoConfiguredCandidate);

            yield return ErrorFrame(new Error(ErrorCodes.Hub.Model, PublicModelResolutionFailureMessage));

            yield break;
        }

        // Built once for the whole logical run and shared by every candidate (DESIGN §10.7.2).
        TurnContextSeed streamSeed = new();

        Error? deferredTerminal = null;

        IntelligenceEvent TerminalFrame(Error error, bool partialReplyDropped = false)
        {
            deferredTerminal = error;

            return ErrorFrame(error, partialReplyDropped);
        }

        // Suppress exact informational repeats only across attempts, never genuine progress within one attempt.
        Dictionary<string, int> informationalOrigins = new(StringComparer.Ordinal);

        try
        {
            for (int attemptIndex = 0; attemptIndex < streamCandidates.Count; attemptIndex++)
            {
                (ProviderSettings candidateProvider, string candidateModel) = streamCandidates[attemptIndex];

                bool isLastAttempt = attemptIndex == streamCandidates.Count - 1;

                Result capabilityValidation = ValidateModelCapabilitiesForCandidate(
                    request,
                    candidateProvider,
                    candidateModel,
                    settings.Value.Features.Reasoning);

                if (capabilityValidation.IsFailure)
                {
                    yield return TerminalFrame(capabilityValidation.Error);

                    yield break;
                }

                ChatClientLease? candidateLease = null;

                Exception? leaseBuildFailure = null;

                ChatClientFactory.ResolutionFailureReason reason = ChatClientFactory.ResolutionFailureReason.Unknown;

                using (ChatClientFactory.ResolutionObservation resolution = ChatClientFactory.ObserveResolution(chatClientFactory))
                {
                    try
                    {
                        candidateLease = await chatClientFactory.ResolveClientAsync(candidateProvider, candidateModel, inferenceToken).ConfigureAwait(false);
                    }
                    catch (ProviderWorkDeferredException)
                    {
                        throw;
                    }
                    catch (OperationCanceledException) when (InferenceWorkAttempt.IsCancellationRequested(callerToken))
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        leaseBuildFailure = ex;

                        reason = resolution.Consume(ex);
                    }
                }

                if (leaseBuildFailure is not null)
                {
                    InferenceWorkAttempt.OperatorStopToken.ThrowIfCancellationRequested();

                    // Only mark the provider unhealthy for a genuine connectivity failure — a local
                    // misconfiguration or transient overload does not mean the provider itself is down.
                    bool buildFailureIsConnectivity = chatClientFactory is not ChatClientFactory
                        && IsConnectivityFailure(leaseBuildFailure, callerToken);

                    if (buildFailureIsConnectivity)
                    {
                        healthTracker!.MarkFailed(candidateProvider.Name);
                    }

                    bool retryableBuildFailure = buildFailureIsConnectivity && !isLastAttempt;

                    LogModelResolutionFailure(reason, leaseBuildFailure, candidateProvider, candidateModel);

                    if (retryableBuildFailure)
                    {
                        continue;
                    }

                    yield return TerminalFrame(new Error(
                        ErrorCodes.Hub.Error,
                        chatClientFactory is ChatClientFactory ? PublicInferenceFailureMessage : BuildInferenceFailureMessage(candidateProvider, leaseBuildFailure)));

                    yield break;
                }

                using ChatClientLease lease = candidateLease!;

                StreamFailureClassification classification = new();

                await using IAsyncEnumerator<IntelligenceEvent> enumerator = RunInferenceAttemptAsync(
                    lease,
                    request,
                    invocationContext,
                    prompt,
                    TurnResponseMode.Streaming,
                    classification,
                    inferenceToken,
                    callerToken,
                    auditContext,
                    streamSeed,
                    canFallBack: !isLastAttempt,
                    streamCovenantScope).GetAsyncEnumerator();

                Exception? moveNextFailure = null;

                bool hasFirst = false;

                try
                {
                    hasFirst = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (ProviderWorkDeferredException)
                {
                    throw;
                }
                catch (OperationCanceledException) when (InferenceWorkAttempt.IsCancellationRequested(callerToken))
                {
                    throw;
                }
                catch (Exception ex)
                {
                    moveNextFailure = ex;
                }

                if (moveNextFailure is not null)
                {
                    // Only mark the provider unhealthy for a genuine connectivity failure — matches
                    // the lease-build-failure handling above and the buffered inference path.
                    bool moveFailureIsConnectivity = ModelCallExecutor is not global::RetroDownfall.Arcanum.Api.Intelligence.ModelCallExecutor
                        && IsConnectivityFailure(moveNextFailure, callerToken);

                    if (moveFailureIsConnectivity)
                    {
                        healthTracker!.MarkFailed(candidateProvider.Name);
                    }

                    bool retryableMoveFailure = moveFailureIsConnectivity && !isLastAttempt;

                    if (ModelCallExecutor is NativeModelCallExecutor)
                    {
                        LogPipelineFailure(candidateProvider, candidateModel, request.SessionId, moveNextFailure);
                    }
                    else
                    {
                        logger.LogWarning(
                            "Provider {ProviderName} failed to start streaming (fallback candidate {Attempt}/{CandidateCount}); exception type {ExceptionType}.",
                            candidateProvider.Name,
                            attemptIndex + 1,
                            streamCandidates.Count,
                            moveNextFailure.GetType().FullName);
                    }

                    if (retryableMoveFailure)
                    {
                        continue;
                    }

                    yield return TerminalFrame(ModelCallExecutor is NativeModelCallExecutor
                        ? classification.LocalFailure(PublicInferenceFailureMessage)
                        : new Error(ErrorCodes.Hub.Error, BuildInferenceFailureMessage(candidateProvider, moveNextFailure)),
                        classification.PartialReplyDropped);

                    yield break;
                }

                if (!hasFirst)
                {
                    yield break;
                }

                IntelligenceEvent firstEvent = enumerator.Current;

                // Diagnostic frames must not close
                // the fallback window (ADR 0004: commit from ModelCallUpdate / tool proposal / empty
                // success — tracked on classification.ProviderCommitted).
                IntelligenceEvent? commitGateEvent = firstEvent;

                while (commitGateEvent is not null
                       && !classification.ProviderCommitted
                       && IsPreCommitStreamingEvent(commitGateEvent))
                {
                    if (commitGateEvent.Type == IntelligenceEventType.ProviderCall)
                    {
                        // The per-call identity and activity sequence are unique to this attempt.
                        yield return commitGateEvent;
                    }
                    else
                    {
                        string identity = JsonSerializer.Serialize(commitGateEvent, ArcanumJsonContext.Default.IntelligenceEvent);

                        if (!informationalOrigins.TryGetValue(identity, out int origin) || origin == attemptIndex)
                        {
                            informationalOrigins.TryAdd(identity, attemptIndex);

                            yield return commitGateEvent;
                        }
                    }

                    bool movedPre;

                    try
                    {
                        movedPre = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (ProviderWorkDeferredException)
                    {
                        throw;
                    }
                    catch (OperationCanceledException) when (InferenceWorkAttempt.IsCancellationRequested(callerToken))
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        moveNextFailure = ex;

                        movedPre = false;
                    }

                    if (moveNextFailure is not null)
                    {
                        break;
                    }

                    commitGateEvent = movedPre ? enumerator.Current : null;
                }

                if (moveNextFailure is not null)
                {
                    bool moveFailureIsConnectivity = ModelCallExecutor is not global::RetroDownfall.Arcanum.Api.Intelligence.ModelCallExecutor
                        && IsConnectivityFailure(moveNextFailure, callerToken);

                    if (moveFailureIsConnectivity)
                    {
                        healthTracker!.MarkFailed(candidateProvider.Name);
                    }

                    bool retryableMoveFailure = moveFailureIsConnectivity && !isLastAttempt && !classification.ProviderCommitted;

                    if (ModelCallExecutor is NativeModelCallExecutor)
                    {
                        LogPipelineFailure(candidateProvider, candidateModel, request.SessionId, moveNextFailure);
                    }
                    else
                    {
                        logger.LogWarning(
                            "Provider {ProviderName} failed during pre-commit streaming (fallback candidate {Attempt}/{CandidateCount}); exception type {ExceptionType}.",
                            candidateProvider.Name,
                            attemptIndex + 1,
                            streamCandidates.Count,
                            moveNextFailure.GetType().FullName);
                    }

                    if (retryableMoveFailure)
                    {
                        continue;
                    }

                    yield return TerminalFrame(ModelCallExecutor is NativeModelCallExecutor
                        ? classification.LocalFailure(PublicInferenceFailureMessage)
                        : new Error(ErrorCodes.Hub.Error, BuildInferenceFailureMessage(candidateProvider, moveNextFailure)),
                        classification.PartialReplyDropped);

                    yield break;
                }

                IntelligenceEvent? gateEvent = commitGateEvent;

                bool gateIsConnectivityError = gateEvent is { Type: IntelligenceEventType.Error }
                    && classification.IsConnectivityFailure;
                bool providerMarkedFailed = false;
                bool gateIsRetryableConnectivityError = gateIsConnectivityError
                    && !classification.ProviderCommitted
                    && !isLastAttempt;

                if (gateIsConnectivityError)
                {
                    healthTracker!.MarkFailed(candidateProvider.Name);
                    providerMarkedFailed = true;
                }

                if (gateIsRetryableConnectivityError)
                {
                    if (ModelCallExecutor is not NativeModelCallExecutor)
                    {
                        logger.LogWarning(
                            "Provider {ProviderName} streaming connection failed (fallback candidate {Attempt}/{CandidateCount}); trying next candidate.",
                            candidateProvider.Name,
                            attemptIndex + 1,
                            streamCandidates.Count);
                    }

                    continue;
                }

                Exception? midStreamFailure = null;

                if (gateEvent is not null)
                {
                    if (gateEvent.Type == IntelligenceEventType.Error)
                    {
                        deferredTerminal = new Error(gateEvent.Data ?? ErrorCodes.Hub.Error, gateEvent.Message);
                    }

                    yield return gateEvent;
                }

                while (true)
                {
                    bool moved;

                    try
                    {
                        moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (ProviderWorkDeferredException)
                    {
                        throw;
                    }
                    catch (OperationCanceledException) when (InferenceWorkAttempt.IsCancellationRequested(callerToken))
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        midStreamFailure = ex;
                        break;
                    }

                    if (!moved)
                    {
                        break;
                    }

                    yield return enumerator.Current;
                }

                if (midStreamFailure is not null)
                {
                    bool midStreamConnectivityFailure = ModelCallExecutor is not global::RetroDownfall.Arcanum.Api.Intelligence.ModelCallExecutor
                        && IsConnectivityFailure(midStreamFailure, callerToken);
                    if (midStreamConnectivityFailure && !providerMarkedFailed)
                    {
                        healthTracker!.MarkFailed(candidateProvider.Name);
                        providerMarkedFailed = true;
                    }

                    if (ModelCallExecutor is NativeModelCallExecutor)
                    {
                        LogPipelineFailure(candidateProvider, candidateModel, request.SessionId, midStreamFailure);
                    }
                    else
                    {
                        logger.LogError(
                            "Streaming inference threw mid-stream for provider {ProviderName}; exception type {ExceptionType}.",
                            candidateProvider.Name,
                            midStreamFailure.GetType().FullName);
                    }

                    yield return TerminalFrame(classification.LocalFailure(PublicInferenceFailureMessage),
                        classification.PartialReplyDropped);
                }

                if (classification.IsConnectivityFailure && !providerMarkedFailed)
                {
                    healthTracker!.MarkFailed(candidateProvider.Name);
                    providerMarkedFailed = true;
                }

                if (!providerMarkedFailed)
                {
                    healthTracker!.MarkHealthy(candidateProvider.Name);
                }

                yield break;
            }
        }
        finally
        {
            // Once yielded, the terminal error owns replay even if the caller disconnects before cleanup.
            // A cancellation before any terminal frame leaves deferredTerminal null.
            await ResolveDeferredTurnAsync(streamSeed, deferredTerminal).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Backstop owner for the run's shared Grimoire handle, run from the <c>finally</c> around both
    /// fallback loops. <see cref="ShouldDeferTurnToNextCandidate"/> hands an uncommitted turn to the
    /// next candidate instead of discarding it, which assumes a later candidate reaches inference —
    /// but the per-candidate reasoning gate and a non-connectivity lease-build failure both leave the
    /// loop before that happens, and a deferred handle then keeps a Session and an empty assistant
    /// <c>Entry</c> in flight with nobody left to resolve them. A handle a candidate already resolved
    /// is untouched: the writer no-ops on <c>IsFinalized</c> and on a null assistant entry, and it
    /// swallows its own failures so this can never mask the run's terminal error.
    /// </summary>
    private async Task ResolveDeferredTurnAsync(TurnContextSeed seed, Error? terminalError = null)
    {
        if (seed.Turn is not { } deferred)
        {
            return;
        }

        try
        {
            await grimoireTurnWriter
                .TryResolveInterruptedOnStreamExitAsync(deferred, null,
                    interruptionOutcome: terminalError is { } error ? SessionTurnClaimOutcome.RestoredInterrupted(
                        error.Code, Primitives.ArcanumErrorMapper.ResolveStatusCode(error.Code), []) : null)
                .ConfigureAwait(false);
        }
        finally
        {
            grimoireTurnWriter.CompleteSagaExtractionHandoff(deferred);
        }
    }

    /// <summary>
    /// True when this candidate must hand the Grimoire turn to the next provider untouched: it died
    /// on a connectivity error before committing any output, and another candidate is still to be
    /// tried. Discarding the empty assistant row here would force the next candidate to seed the
    /// turn again — a second user <c>Entry</c>, and a second Session for a session-less request
    /// (DESIGN §10.7.2). <see cref="ResolveDeferredTurnAsync"/> owns whatever the last candidate
    /// leaves behind, so a run that exits the loop before any later candidate runs still resolves it.
    /// </summary>
    private static bool ShouldDeferTurnToNextCandidate(
        TurnContextSeed? seed,
        bool canFallBack,
        StreamFailureClassification classification,
        int streamedLength) =>
        seed is not null
        && canFallBack
        && classification.IsConnectivityFailure
        && !classification.ProviderCommitted
        && streamedLength == 0;

    private static Error GuildContextUnavailable => new(ErrorCodes.Guild.AuthorityUnavailable,
        "The ordinary context pipeline is unavailable to Guild execution.");

    /// <summary>
    /// The one shape of an <c>error</c> frame for a typed failure: the message, with the failure's
    /// code in <c>Data</c>.
    /// </summary>
    /// <remarks>
    /// The streaming projection reads the code from <c>Data</c> and falls back to <c>Hub.Error</c>
    /// when it is absent, so a frame built from a typed <see cref="Error"/> without it reports a
    /// budget refusal, a busy Session, or a guardrail block as a generic failure that a client cannot
    /// back off from or retry correctly. <c>Data</c> doubles as the payload of other frame types,
    /// which is why the code is set here and only here.
    /// </remarks>
    private static IntelligenceEvent ErrorFrame(Error error, bool partialReplyDropped = false) =>
        new(IntelligenceEventType.Error,
            partialReplyDropped
                ? $"{error.Message} The partial reply was dropped because the turn ended before it could be committed."
                : error.Message,
            error.Code)
        { ContextOverflow = error.ContextOverflow, FailureEvidence = error.FailureEvidence };

    /// <summary>
    /// Frames a candidate can emit before it has committed anything. <c>Context</c> belongs here:
    /// <c>ModelCallExecutor</c> yields the token-accounting frame before the provider socket is
    /// dialled at all, so every streaming turn emits one ahead of a connectivity error. Leaving it
    /// out closed the fallback window on that frame, the gate never reached the terminal
    /// <c>error</c>, and streaming fallback never advanced to the next candidate.
    /// </summary>
    private static bool IsPreCommitStreamingEvent(IntelligenceEvent evt) =>
        evt.Type is IntelligenceEventType.Status
            or IntelligenceEventType.SessionBound
            or IntelligenceEventType.ConversationBound
            or IntelligenceEventType.Context
            or IntelligenceEventType.ProviderCall;

    // CS8425: intentionally no [EnumeratorCancellation] parameter — every caller (StreamPromptAsync)
    // passes inferenceToken/callerToken as ordinary arguments and drives the enumerator manually via
    // GetAsyncEnumerator()/MoveNextAsync() rather than `await foreach ... .WithCancellation(...)`.
    // Attributing a parameter here would let an incidental token passed to GetAsyncEnumerator silently
    // override the explicit per-candidate inferenceToken, which is not what the fallback loop wants.
#pragma warning disable CS8425
    private async IAsyncEnumerable<IntelligenceEvent> RunInferenceAttemptAsync(
        ChatClientLease lease,
        PingRequest request,
        ArcanumInvocationContext invocationContext,
        string prompt,
        TurnResponseMode mode,
        StreamFailureClassification classification,
        CancellationToken inferenceToken,
        CancellationToken callerToken,
        InferenceAuditContext? auditContext,
        TurnContextSeed? seed = null,
        bool canFallBack = false,
        CovenantTurnScope? covenantScope = null,
        MemoryDelegationRootBinding? memoryDelegation = null)
#pragma warning restore CS8425
    {
        InferenceAttemptExitCleanup cleanup = new();

        Error? unexpected = null;

        IAsyncEnumerator<IntelligenceEvent> iterator = RunInferenceAttemptCoreAsync(lease, request, invocationContext,
            prompt, mode, classification, inferenceToken, callerToken, auditContext, cleanup, seed, canFallBack,
            covenantScope, memoryDelegation).GetAsyncEnumerator(inferenceToken);

        try
        {
            while (true)
            {
                bool moved;

                try
                {
                    moved = await iterator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (ProviderWorkDeferredException)
                {
                    throw;
                }
                catch (OperationCanceledException) when (InferenceWorkAttempt.IsCancellationRequested(callerToken) || inferenceToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    unexpected = new Error(ErrorCodes.Hub.Error, PublicInferenceFailureMessage);

                    throw;
                }

                if (!moved) yield break;

                yield return iterator.Current;
            }
        }
        finally
        {
            try
            {
                await iterator.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (cleanup.CompleteAsync is { } complete) await complete(unexpected).ConfigureAwait(false);
            }
        }
    }

    private sealed class InferenceAttemptExitCleanup
    {
        public Func<Error?, Task>? CompleteAsync { get; set; }
    }

#pragma warning disable CS8425
    private async IAsyncEnumerable<IntelligenceEvent> RunInferenceAttemptCoreAsync(
        ChatClientLease lease,
        PingRequest request,
        ArcanumInvocationContext invocationContext,
        string prompt,
        TurnResponseMode mode,
        StreamFailureClassification classification,
        CancellationToken inferenceToken,
        CancellationToken callerToken,
        InferenceAuditContext? auditContext,
        InferenceAttemptExitCleanup exitCleanup,
        TurnContextSeed? seed = null,
        bool canFallBack = false,
        CovenantTurnScope? covenantScope = null,
        MemoryDelegationRootBinding? memoryDelegation = null)
#pragma warning restore CS8425
    {
        bool streaming = mode == TurnResponseMode.Streaming;

        InferenceWorkAttempt? workAttempt = InferenceWorkAttempt.Current;

        CompatibilityDiagnostics.Attempt? compatibilityAttempt = _compatibilityDiagnostics?.Capture(lease);

        // A Session claimed later in this attempt cannot add a source scope to the accepted request.
        PingRequest tapestryScopeRequest = request;

        GrimoireTurnWriter.TurnHandle grimoireTurn = new();

        StringBuilder streamAccumulator = new(1024);

        ModelCallReasoningAccumulator ephemeralReasoningSegments = new();

        List<InferenceNotice> operationalNotices = seed?.Notices ?? [];

        InferenceNotice? CaptureToolEvidenceEviction(ContextTokenBreakdown breakdown)
        {
            if (breakdown.ToolEvidenceEviction is not { } eviction) return null;

            InferenceNotice notice = new(InferenceNoticeCode.ToolEvidenceTrimmed) { ToolEvidenceEviction = eviction };

            int existingNotice = operationalNotices.FindIndex(static value => value.Code == InferenceNoticeCode.ToolEvidenceTrimmed);

            if (existingNotice >= 0)
            {
                operationalNotices[existingNotice] = notice;

                return null;
            }

            operationalNotices.Add(notice);

            return notice;
        }

        Stopwatch inferenceStopwatch = Stopwatch.StartNew();

        Channel<IntelligenceEvent>? liveHumanPromptChannel = null;

        ChannelHumanPromptLiveEmitter? liveHumanPromptEmitter = null;

        TurnAccountingHandle? streamAccounting = null;

        // Failed until the turn earns better: only the success path sets Completed, and the finally
        // records Abandoned only for a turn the caller's cancellation ended. Starting at Abandoned
        // made every failure exit that did not overwrite it read as if the caller had walked away.
        InferenceRunStatus streamAccountingStatus = InferenceRunStatus.Failed;

        // Set by every failure exit as it reports its failure. The iterator cannot catch around its
        // own yields, so the finally cannot see which exception (if any) ended the turn; what it can
        // see is whether the turn had already decided it failed. A failure the turn reported stays
        // Failed even when the caller cancels while the turn unwinds.
        bool streamFailureReported = false;

        CampaignRollupTurnSnapshot? campaignTurn = null;

        SessionTurnClaimOutcome? terminalOutcome = null;

        string? recoveryWorkspace = null;

        (FunctionCallContent Function, string Question, int Round, int Index)? liveRecoveryQuestion = null;

        var recoveryStore = invocationContext.IsOperatorSurface && request.SessionId is not null && !request.UnattendedMode
            ? serviceProvider.GetService<ISessionRecoveryCheckpointStore>() : null;

        bool CanSaveRecovery() => recoveryStore is not null && grimoireTurn.ClaimLease is not null
            && !grimoireTurn.IsFinalized && covenantScope?.Protection is null && covenantScope?.DerivedSensitivity is null;

        SessionTurnClaimOutcome RecordTerminal(Error error)
        {
            terminalOutcome = SessionTurnClaimOutcome.RestoredInterrupted(error.Code,
                Primitives.ArcanumErrorMapper.ResolveStatusCode(error.Code), []);

            if (!ShouldDeferTurnToNextCandidate(seed, canFallBack, classification, streamAccumulator.Length))
            {
                campaignTurn?.RecordTerminal(error);
            }

            return terminalOutcome;
        }

        async Task<IntelligenceEvent> FailureFrameAsync(Error error)
        {
            streamFailureReported = true;

            RecordTerminal(error);

            if (streaming
                && !grimoireTurn.IsFinalized
                && streamAccumulator.Length > 0
                && covenantScope?.StagedCommit() is { } stagedCommit)
            {
                // Resolve before emitting the terminal frame, including failures (such as schema
                // validation) whose cleanup otherwise runs only after that frame in finally.
                await grimoireTurnWriter.TryResolveInterruptedOnStreamExitAsync(
                    grimoireTurn,
                    streamAccumulator.ToString(),
                    covenantScope.DerivedSensitivity,
                    stagedCommit, terminalOutcome).ConfigureAwait(false);
            }

            return ErrorFrame(error, streaming && grimoireTurn.PartialReplyDropped);
        }

        bool publishedStreamAmbient = false;

        TurnAccountingHandle? previousAmbient = TurnAccountingAmbient.Current;

        ITurnRunWriter? previousAmbientWriter = TurnAccountingAmbient.Writer;

        List<PromptToolCall>? observedToolCalls = null;

        Dictionary<string, ContextTokenBreakdown> contextBreakdownsByCall = new(StringComparer.Ordinal);

        ChatResponse? bufferedFinalResponse = null;

        // R-008: every ambient a tool call reads, captured as the turn creates it. This method is an
        // async iterator, so an AsyncLocal it writes is gone after its next yield return; the set is
        // re-applied inside ProcessWithLiveWardsAsync before each tool call, and the turn's own
        // bookkeeping and cleanup go through these captured objects rather than ambient reads.
        TurnAmbientSet streamTurnAmbients = new();

        async Task CompleteAttemptAsync(Error? unexpected)
        {
            if (!ShouldDeferTurnToNextCandidate(
                    seed,
                    canFallBack,
                    classification,
                    streamAccumulator.Length))
            {
                if (terminalOutcome is null)
                {
                    if (workAttempt?.WasSteered == true)
                    {
                        RecordTerminal(new Error(ErrorCodes.Hub.InferenceWorkSteered, "This attempt was interrupted by a correction."));
                    }
                    else if (InferenceWorkAttempt.IsCancellationRequested(callerToken) && CanSaveRecovery())
                    {
                        var progress = await ReadSessionRecoveryProgressAsync(grimoireTurn.ClaimLease!).ConfigureAwait(false);

                        SessionRecoveryCheckpoint? checkpoint = null;

                        if (progress.IsSuccess)
                        {
                            Guid? pending = progress.Value.OutstandingInvocationId;

                            SessionRecoveryKind kind = pending is not null ? SessionRecoveryKind.ReconciliationRequired
                                : liveRecoveryQuestion is not null ? SessionRecoveryKind.AwaitingInput
                                : SessionRecoveryKind.Interrupted;

                            var saved = await SaveSessionRecoveryAsync(recoveryStore!, grimoireTurn.ClaimLease!, lease,
                                invocationContext, recoveryWorkspace, kind,
                                kind == SessionRecoveryKind.AwaitingInput ? liveRecoveryQuestion?.Function : null,
                                kind == SessionRecoveryKind.AwaitingInput ? liveRecoveryQuestion?.Question : null,
                                liveRecoveryQuestion?.Round ?? 0, liveRecoveryQuestion?.Index ?? 0, pending,
                                progress.Value.LastVerifiedInvocationId).ConfigureAwait(false);

                            if (saved.IsSuccess) checkpoint = saved.Value;
                        }

                        RecordTerminal(new Error(ErrorCodes.Hub.SessionRecoveryCancelled, "The Session turn was cancelled.")
                        {
                            FailureEvidence = (TurnCanceledException.CreateFailure().FailureEvidence!) with { RecoveryCheckpoint = checkpoint },
                        });
                    }
                    else if (unexpected is { } failure) RecordTerminal(failure);
                    else if (classification.BufferedTerminal is { IsFailure: true } terminal) RecordTerminal(terminal.Error);
                }

                try
                {
                    // Reached after a failed finalize as well as after a genuine interrupt, and the
                    // handle is still unfinalized in both. Passing the staged batch is what stops this
                    // cleanup from committing the answer a moment after the atomic arm refused to.
                    await grimoireTurnWriter
                        .TryResolveInterruptedOnStreamExitAsync(
                            grimoireTurn,
                            streamAccumulator.Length > 0
                                ? streamAccumulator.ToString() + (workAttempt?.WasSteered == true ? "\n… [interrupted by a correction]" : string.Empty)
                                : null,
                            covenantScope?.DerivedSensitivity,
                            covenantScope?.StagedCommit(), terminalOutcome)
                        .ConfigureAwait(false);
                }
                finally
                {
                    // An exception can bypass FailureFrameAsync while the caller is still connected.
                    // Its outer error projection needs the disposition established by this cleanup.
                    classification.PartialReplyDropped = grimoireTurn.PartialReplyDropped;

                    // Idempotent after the successful handoff; a necessary backstop for every path
                    // that exits before reaching it.
                    grimoireTurnWriter.CompleteSagaExtractionHandoff(grimoireTurn);
                }
            }
        }

        exitCleanup.CompleteAsync = CompleteAttemptAsync;

        try
        {
            string targetModel = lease.ResolvedModel;

            bool reasoningEnabled = ResolveReasoningEnabled(lease);
            ReasoningOutputMode clientReasoningOutput = ResolveClientReasoningOutput(
                request.Reasoning?.Output,
                reasoningEnabled,
                settings.Value.Features.ReasoningSummaries,
                streaming);

            IChatClient chatClient = lease.ChatClient;

            bool humanInteractionAvailable = streaming && !request.UnattendedMode;

            bool preserveBufferedQuestion = !streaming && recoveryStore is not null;

            Guid? recoveryQuestionEntryId = null;

            if (request.RecoveryCheckpointId is not null)
            {
                var checkedRecovery = await CheckSessionRecoveryBoundaryAsync(request, invocationContext, lease, inferenceToken)
                    .ConfigureAwait(false);

                if (checkedRecovery.IsFailure)
                {
                    classification.BufferedTerminal = Result<PromptTurnResult>.Failure(checkedRecovery.Error);

                    yield return await FailureFrameAsync(checkedRecovery.Error);

                    yield break;
                }

                recoveryQuestionEntryId = checkedRecovery.Value.QuestionEntryId;
            }

            bool streamModelDeclaresToolsUnsupported =
                ModelDeclaresToolsUnsupported(lease);

            List<AITool>? prevalidatedClientToolSet = null;

            if (request.ForwardClientTools)
            {
                prevalidatedClientToolSet = request.DisableAllTools
                    || streamModelDeclaresToolsUnsupported
                    ? []
                    : BuildClientForwardedToolSet(request);

                IReadOnlyList<AITool> preflightClientTools = ApplyInferenceToolFilters(
                    request,
                    prevalidatedClientToolSet,
                    humanInteractionAvailable);

                Result clientToolAvailability =
                    ClientToolCapabilityValidator.ValidateEffectiveToolSet(
                        request,
                        preflightClientTools);

                if (clientToolAvailability.IsFailure)
                {
                    if (!streaming)
                    {
                        classification.BufferedTerminal = Result<PromptTurnResult>.Failure(
                            clientToolAvailability.Error);
                    }

                    yield return await FailureFrameAsync(clientToolAvailability.Error);

                    yield break;
                }
            }

            if (streaming)
            {
                yield return new IntelligenceEvent(IntelligenceEventType.Status, "Mage is generating response...");
            }

            // A server tool can add protected sensitivity after the first dispatch. Reserve genuine Session ownership
            // before any tool executes, even when no memory is currently admitted and maintenance is disabled.
            bool requireProtectedToolPersistence = memoryDelegation is not null
                || (covenantDispatch is not null && !request.DisableAllTools && !request.ForwardClientTools
                    && !streamModelDeclaresToolsUnsupported && request.ToolPolicy is not ToolPolicy.NoTools);

            if (CampaignRollupTurnPreparer.IsLiveEligible(settings.Value, request, invocationContext, requireProtectedToolPersistence: requireProtectedToolPersistence)
                || (TurnIdempotencyAmbient.RequestIdentity is not null && campaignRollups is not null))
            {
                if (campaignRollups is null || covenantScope is null)
                {
                    Error unavailable = new(ErrorCodes.Covenant.Unavailable, "Campaign summary turn preparation is unavailable.");

                    classification.BufferedTerminal = Result<PromptTurnResult>.Failure(unavailable);

                    yield return await FailureFrameAsync(unavailable);

                    yield break;
                }

                // Only a streaming turn has a client to tell, so only a streaming turn holds the preparer for the telling.
                CampaignPreparationProgress preparationProgress = new(holdUntilAcknowledged: streaming);

                covenantScope.CampaignPreparation ??= campaignRollups.PrepareLiveAsync(
                    request, invocationContext, streaming, inferenceToken,
                    CampaignRollupTurnPreparer.ConfigurationDigest(settings.Value), preparationProgress,
                    requireProtectedToolPersistence: requireProtectedToolPersistence);

                Task<Result<CampaignRollupTurnSnapshot?>> preparation = covenantScope.CampaignPreparation;

                // Protected Long Rest maintenance finishes under this turn before the assistant begins, and can take a while. Say so once,
                // before it starts, to a client that is streaming; a turn with no protected maintenance to finish never reaches this event.
                if (streaming
                    && !preparation.IsCompleted
                    && await Task.WhenAny(preparation, preparationProgress.ProtectedMaintenanceStarted).ConfigureAwait(false) != preparation)
                {
                    yield return new IntelligenceEvent(IntelligenceEventType.Status, "Finishing protected memory maintenance...")
                    {
                        DeliveryAcknowledgement = new(preparationProgress.AcknowledgeProtectedMaintenance),
                    };
                }

                Result<CampaignRollupTurnSnapshot?> prepared = await preparation.ConfigureAwait(false);

                if (prepared.IsFailure)
                {
                    classification.BufferedTerminal = Result<PromptTurnResult>.Failure(prepared.Error);

                    yield return await FailureFrameAsync(prepared.Error);

                    yield break;
                }

                campaignTurn = prepared.Value;

                if (campaignTurn is not null)
                {
                    request = request with { SessionId = campaignTurn.SessionId };

                    if (campaignTurn.Artifact is { } campaignArtifact)
                    {
                        covenantScope.BindCampaignArtifact(campaignArtifact);
                    }

                    if (campaignTurn.Replay is { } replay)
                    {
                        classification.BufferedTerminal = replay;

                        if (replay.IsFailure)
                        {
                            yield return await FailureFrameAsync(replay.Error);
                        }
                        else if (streaming)
                        {
                            yield return new IntelligenceEvent(IntelligenceEventType.SessionBound, "Session", campaignTurn.SessionId?.ToString("D"));

                            yield return new IntelligenceEvent(IntelligenceEventType.Token, string.Empty, replay.Value.Text);

                            yield return new IntelligenceEvent(IntelligenceEventType.Result, "Complete", "0", FinishReason: "stop");
                        }

                        yield break;
                    }
                }
            }

            // One thread snapshot for the whole run (DESIGN §10.7.2), taken before any candidate begins
            // the turn. A later candidate reloading it would read the turn's own user Entry, and with
            // the prompt appended again the fallback provider would be sent it twice.
            Session? thread;

            if (seed is { ThreadLoaded: true })
            {
                thread = seed.Thread;
            }
            else
            {
                thread = await inferenceContextBuilder
                    .LoadThreadAsync(request, inferenceToken)
                    .ConfigureAwait(false);

                if (seed is not null)
                {
                    seed.Thread = thread;

                    seed.ThreadLoaded = true;
                }
            }

            if (recoveryQuestionEntryId is { } questionEntryId)
            {
                Result retained = await RetainRecoveryQuestionAsync(thread, questionEntryId, inferenceToken).ConfigureAwait(false);

                if (retained.IsFailure)
                {
                    classification.BufferedTerminal = Result<PromptTurnResult>.Failure(retained.Error);

                    yield return await FailureFrameAsync(retained.Error);

                    yield break;
                }
            }

            bool attachmentsEnabled = settings.Value.ResolveAttachments().Enabled;

            string? streamPendingTurnId = null;

            if (attachmentsEnabled
                && request.SessionId is null
                && HasSessionAttachmentPayload(request))
            {
                streamPendingTurnId = Guid.NewGuid().ToString("N");
            }

            bool streamTurnBegunEarly = false;

            // A retried candidate inherits the turn the run already opened (DESIGN §10.7.2). Beginning
            // it again would insert a second user Entry — and, for a session-less request, a second
            // orphaned Session — because interrupted-turn cleanup only discards the empty assistant row.
            // A handle some exit path already finalized is dead: its assistant row is resolved and its
            // Session lease released, so it is never adopted, and this candidate begins its own turn.
            if (seed?.Turn is { IsFinalized: false } seededTurn)
            {
                grimoireTurn = seededTurn;

                grimoireTurn.OutputProtection = () => covenantScope?.Protection;

                streamTurnBegunEarly = true;
            }
            else if (!streaming)
            {
                classification.PreparingAssistantEntry = true;

                Result<GrimoireTurnWriter.TurnHandle> begun = await grimoireTurnWriter
                    .BeginBufferedAssistantReplyAsync(
                        request,
                        invocationContext,
                        prompt,
                        targetModel,
                        inferenceToken,
                        claimLease: campaignTurn?.ClaimLease)
                    .ConfigureAwait(false);

                classification.PreparingAssistantEntry = false;

                if (begun.IsFailure)
                {
                    // Fail before prompt construction, tool advertisement, or provider dispatch. A turn
                    // whose Session or Campaign binding could not be honoured has no answer to give, and
                    // continuing would produce one nothing durable is attached to (§10.12). The typed
                    // begin failure is the terminal result: without it the drain reports the generic
                    // Hub.Error, and a client racing two turns on one Session never sees its 409.
                    classification.BufferedTerminal = Result<PromptTurnResult>.Failure(begun.Error);

                    yield return await FailureFrameAsync(begun.Error);

                    yield break;
                }

                grimoireTurn = begun.Value;

                grimoireTurn.OutputProtection = () => covenantScope?.Protection;

                campaignTurn?.MarkBegun();

                streamTurnBegunEarly = true;

                if (seed is not null)
                {
                    seed.Turn = grimoireTurn;
                }
            }
            else if (attachmentsEnabled && !InferenceContextBuilder.HasStatelessMessages(request))
            {
                classification.PreparingAssistantEntry = true;

                Result<GrimoireTurnWriter.TurnHandle> begun = await grimoireTurnWriter
                    .BeginStreamedAssistantReplyAsync(
                        request,
                        invocationContext,
                        prompt,
                        targetModel,
                        inferenceToken,
                        claimLease: campaignTurn?.ClaimLease)
                    .ConfigureAwait(false);

                classification.PreparingAssistantEntry = false;

                if (begun.IsFailure)
                {
                    yield return await FailureFrameAsync(begun.Error);

                    yield break;
                }

                grimoireTurn = begun.Value;

                grimoireTurn.OutputProtection = () => covenantScope?.Protection;

                campaignTurn?.MarkBegun();

                streamTurnBegunEarly = true;

                if (seed is not null)
                {
                    seed.Turn = grimoireTurn;
                }
            }

            SessionAttachmentTurnPreparation streamAttachmentPrep = await SessionAttachmentTurnService
                .PrepareAsync(
                    request,
                    sessionAttachmentStore,
                    settings.Value,
                    grimoireTurn.SessionId,
                    grimoireTurn.AssistantEntryId,
                    streamPendingTurnId,
                    inferenceToken,
                    logger,
                    frozenAttachments: workAttempt?.Input?.Payload?.Attachments)
                .ConfigureAwait(false);

            SessionContextPinMaterialization streamPinMaterialization =
                sessionContextPinMaterializer is not null
                && (grimoireTurn.SessionId ?? request.SessionId) is { } contextPinSessionId
                    ? await sessionContextPinMaterializer.MaterializeAsync(
                        contextPinSessionId, request.WorkingDirectory, inferenceToken).ConfigureAwait(false)
                    : new SessionContextPinMaterialization([], 0, 0);

            if (streamAttachmentPrep.ErrorMessage is not null)
            {
                if (!streaming)
                {
                    classification.BufferedTerminal = Result<PromptTurnResult>.Failure(
                        new Error(streamAttachmentPrep.ErrorCode, streamAttachmentPrep.ErrorMessage));
                }

                if (streaming)
                {
                    yield return await FailureFrameAsync(
                        new Error(streamAttachmentPrep.ErrorCode, streamAttachmentPrep.ErrorMessage));
                }

                await grimoireTurnWriter
                    .ResolveInterruptedAndMarkFinalizedAsync(grimoireTurn, null, CancellationToken.None,
                        interruptionOutcome: RecordTerminal(new Error(streamAttachmentPrep.ErrorCode, streamAttachmentPrep.ErrorMessage)))
                    .ConfigureAwait(false);

                yield break;
            }

            streamTurnAmbients.AttachmentBudgetTurn = SessionAttachmentTurnBudget.BeginTurn();

            AttachmentsSettings streamAttachmentSettings = settings.Value.ResolveAttachments();

            EmbeddingSettings streamEmbeddingSettings = settings.Value.ResolveEmbeddings();

            AttachmentEmbeddingSettings streamRetrievalSettings = streamEmbeddingSettings.Attachments;

            ContextMaterializationLedger streamMaterializationLedger = new(
                grimoireTurn.SessionId ?? request.SessionId,
                new ContextMaterializationLimits(
                    ArcanumSettingClamps.EmbeddingsAttachmentMaxRetrievedChunks(
                        streamRetrievalSettings.MaxRetrievedChunks),
                    ArcanumSettingClamps.EmbeddingsAttachmentMaxRetrievedAttachments(
                        streamRetrievalSettings.MaxRetrievedAttachments),
                    ArcanumSettingClamps.EmbeddingsAttachmentMaxRetrievedBytes(
                        streamRetrievalSettings.MaxRetrievedBytes),
                    ArcanumSettingClamps.EmbeddingsAttachmentMaxRetrievedTokens(
                        streamRetrievalSettings.MaxRetrievedTokens)));

            streamTurnAmbients.MaterializationTurn = ContextMaterializationLedgerAmbient.Begin(streamMaterializationLedger);

            List<AIContent> acceptedAppendedContext = [];

            HashSet<int> acceptedAttachedFileIndices = [];

            HashSet<int> acceptedScryingFocusIndices = [];

            List<(SessionAttachmentExplicitMaterialization Materialization,
                ContextMaterializationIdentity Identity)> deferredAttachmentMaterializations = [];

            if (!attachmentsEnabled && request.AttachedFiles is { Count: > 0 } directAttachedFiles)
            {
                acceptedAttachedFileIndices.UnionWith(AcceptCurrentTextAttachments(
                    streamMaterializationLedger, directAttachedFiles, grimoireTurn.SessionId ?? request.SessionId));
            }

            if (!attachmentsEnabled && request.ScryingFoci is { Count: > 0 } directScryingFoci)
            {
                for (int index = 0; index < directScryingFoci.Count; index++)
                {
                    byte[] bytes = Convert.FromBase64String(directScryingFoci[index].Data);

                    string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

                    ContextMaterializationEntry accepted = streamMaterializationLedger.Accept(
                        new ContextMaterializationCandidate(
                            grimoireTurn.SessionId ?? request.SessionId,
                            ContextMaterializationSourceKind.CurrentTurnAttachment,
                            $"current-image:{index.ToString(CultureInfo.InvariantCulture)}",
                            hash,
                            VersionOrdinal: null,
                            ContextMaterializationRange.Whole,
                            ContextMaterializationOrigin.Explicit,
                            $"image-{index.ToString(CultureInfo.InvariantCulture)}",
                            hash,
                            EstimateMaterializedTokens(bytes.Length),
                            bytes.Length,
                            ContextMaterializationTrust.UntrustedData),
                        materialized: true);

                    if (accepted.Accepted)
                    {
                        _ = streamMaterializationLedger.TryMarkInjected(
                            accepted.Identity,
                            providerRound: 0);

                        acceptedScryingFocusIndices.Add(index);
                    }
                }
            }

            foreach (SessionAttachmentExplicitMaterialization materialization
                     in streamAttachmentPrep.ExplicitMaterializations ?? [])
            {
                SessionAttachmentRecord record = materialization.Record;

                ContextMaterializationEntry accepted = streamMaterializationLedger.Accept(
                    new ContextMaterializationCandidate(
                        record.SessionId ?? grimoireTurn.SessionId ?? request.SessionId,
                        materialization.SourceKind,
                        record.Id.ToString("N"),
                        record.Version.ToString(CultureInfo.InvariantCulture),
                        record.Version,
                        ContextMaterializationRange.Whole,
                        ContextMaterializationOrigin.Explicit,
                        record.OriginalFileName,
                        record.ContentSha256,
                        EstimateMaterializedTokens(record.ByteLength),
                        int.CreateSaturating(record.ByteLength),
                        ContextMaterializationTrust.UntrustedData)
                    {
                        AttachmentProvenance = BuildAttachmentMemoryProvenance(record),
                    },
                    materialized: true);

                if (!accepted.Accepted)
                {
                    continue;
                }

                if (record.Source is
                    {
                        Kind: AttachmentSourceKind.WorkspaceFile,
                        WorkspaceRelativePath: { Length: > 0 } workspaceRelativePath,
                    })
                {
                    streamMaterializationLedger.RegisterExplicitWorkspaceSource(
                        workspaceRelativePath);
                }

                if (materialization.RequiresMaterialization)
                {
                    deferredAttachmentMaterializations.Add((materialization, accepted.Identity));

                    continue;
                }

                _ = streamMaterializationLedger.TryMarkInjected(accepted.Identity, providerRound: 0);

                acceptedAppendedContext.AddRange(materialization.Contents);

                if (materialization.AttachedFileIndex is { } attachedFileIndex)
                {
                    acceptedAttachedFileIndices.Add(attachedFileIndex);
                }

                if (materialization.ScryingFocusIndex is { } scryingFocusIndex)
                {
                    acceptedScryingFocusIndices.Add(scryingFocusIndex);
                }
            }

            int deferredAttachmentInsertionIndex = acceptedAppendedContext.Count;

            foreach (ContextPinMaterializedItem pin in streamPinMaterialization.Items ?? [])
            {
                ContextMaterializationEntry accepted = streamMaterializationLedger.Accept(
                    new ContextMaterializationCandidate(
                        grimoireTurn.SessionId ?? request.SessionId,
                        ContextMaterializationSourceKind.ExplicitContextPin,
                        Guid.TryParse(pin.SourceId, out Guid pinSourceId)
                            ? pinSourceId.ToString("N")
                            : pin.SourceId,
                        pin.VersionOrdinal?.ToString(CultureInfo.InvariantCulture)
                            ?? pin.ContentHash,
                        pin.VersionOrdinal,
                        ContextMaterializationRange.Whole,
                        ContextMaterializationOrigin.Explicit,
                        pin.SourceLabel,
                        pin.ContentHash,
                        EstimateMaterializedTokens(pin.MaterializedBytes),
                        pin.MaterializedBytes,
                        ContextMaterializationTrust.UntrustedData),
                    materialized: true);

                if (accepted.Accepted)
                {
                    _ = streamMaterializationLedger.TryMarkInjected(accepted.Identity, providerRound: 0);

                    acceptedAppendedContext.Add(pin.Content);

                    if (pin.Kind == SessionContextPinKind.File)
                    {
                        streamMaterializationLedger.RegisterExplicitWorkspaceSource(pin.SourceId);
                    }
                }
            }

            HashSet<AIContent> trackedPinContents = new(ReferenceEqualityComparer.Instance);

            trackedPinContents.UnionWith(
                (streamPinMaterialization.Items ?? []).Select(static item => item.Content));

            acceptedAppendedContext.AddRange(
                streamPinMaterialization.Contents.Where(content => !trackedPinContents.Contains(content)));

            IReadOnlyList<AIContent> streamAppendedContext = acceptedAppendedContext;

            List<AttachedFileDto>? streamAcceptedAttachedFiles = request.AttachedFiles is null
                ? null
                : request.AttachedFiles
                    .Where((_, index) => acceptedAttachedFileIndices.Contains(index))
                    .ToList();

            ToolLoopProgressDetector toolLoopProgressDetector = new(
                operationalNotices.FirstOrDefault(static notice => notice.Code == InferenceNoticeCode.ToolEvidenceTrimmed)?.ToolEvidenceEviction);

            bool ollama = ProviderWorkClientIdentity.Lookup(chatClient)?.Ollama == true;

            ToolStrategyRecovery strategyRecovery = new(ollama);

            // The isolated runner owns exactly one instruction and one user message.
            // Fold only that instruction into the counted document, including every rebuild.
            string? childInstruction = ollama && SubagentExecutionAmbient.IsIsolated
                && request.StatelessMessages is
                    [{ Role: "system", Content: { Length: > 0 } instruction, ContentParts: null, ToolCalls: null }, { Role: "user" }]
                ? instruction : null;

            SystemPromptDocument CompleteDocument(SystemPromptDocument document)
            {
                document = MemoryDelegationMaterializer.Append(document, covenantScope?.MemorySources);

                return childInstruction is null ? document : new SystemPromptDocument(
                    [.. document.OrderedSegments, new PromptSegment(PromptSegmentKind.AdditionalInstructions,
                        PromptSegmentStability.Stable, "\n\n" + childInstruction)]);
            }

            PingRequest streamContextRequest = request with
            {
                StatelessMessages = childInstruction is null ? request.StatelessMessages : [request.StatelessMessages![1]],
                AttachedFiles = streamAcceptedAttachedFiles,
                ScryingFoci = request.ScryingFoci is null
                    ? null
                    : request.ScryingFoci
                        .Where((_, index) => acceptedScryingFocusIndices.Contains(index))
                        .ToList(),
            };

            TurnAccountingHandle streamAccountingLocal = TurnAccountingAmbient.Current
                ?? await TurnAccountingHandle.BeginAsync(
                    turnRunWriter,
                    grimoireTurn.SessionId ?? request.SessionId,
                    surface: streaming ? "stream" : "buffered",
                    purpose: "chat",
                    requestId: Activity.Current?.Id ?? Guid.NewGuid().ToString("N"),
                    cancellationToken: inferenceToken).ConfigureAwait(false);

            streamAccounting = streamAccountingLocal;

            if (previousAmbient is null)
            {
                TurnAccountingAmbient.Publish(streamAccountingLocal, turnRunWriter);
                publishedStreamAmbient = true;
            }

            streamTurnAmbients.SetAccounting(
                streamAccountingLocal,
                publishedStreamAmbient ? turnRunWriter : previousAmbientWriter);

            List<MeAiChatMessage> chatMessages = InferenceContextBuilder.BuildInitialMeAiChatMessages(
                streamContextRequest,
                thread,
                prompt,
                preserveToolHistory: covenantScope?.HistoryTainted is true,
                recoveryQuestionEntryId: recoveryQuestionEntryId,
                restoreNativeRecoveryQuestion: !request.ConfirmRecoveryRouteChange,
                useOllamaHistoryRoles: ollama);

            string? streamCodexContent = await CodexReader
                .ReadCodexAsync(
                    request.WorkingDirectory,
                    ArcanumSettingClamps.EffectiveCodexMaxSizeBytes(),
                    inferenceToken)
                .ConfigureAwait(false);

            ResolvedSpell? streamResolvedSpell;

            SemanticSpellRouter.QueryEmbeddingHandoff? streamRoutingQuery = null;

            if (request.SkipSpellRouting)
            {
                streamResolvedSpell = null;
            }
            else
            {
                string? streamSpellWorkspaceRoot = RetroDownfall.Arcanum.Infrastructure.Security.WorkspacePathPolicy.TryNormalizeWorkspace(
                    request.WorkingDirectory,
                    out string? streamSpellRoot,
                    out _)
                    ? streamSpellRoot
                    : null;

                Result<RoutedSpellResolution> streamRoutedSpell = await ResolveRoutedSpellAsync(
                    request,
                    chatClient,
                    lease.Provider,
                    targetModel,
                    streamSpellWorkspaceRoot,
                    inferenceToken).ConfigureAwait(false);

                if (streamRoutedSpell.IsFailure)
                {
                    if (!streaming)
                    {
                        await grimoireTurnWriter
                            .ResolveInterruptedAndMarkFinalizedAsync(
                                grimoireTurn,
                                null,
                                CancellationToken.None,
                        interruptionOutcome: RecordTerminal(streamRoutedSpell.Error))
                            .ConfigureAwait(false);

                        classification.BufferedTerminal = Result<PromptTurnResult>.Failure(streamRoutedSpell.Error);
                    }

                    if (streaming)
                    {
                        yield return await FailureFrameAsync(streamRoutedSpell.Error);
                    }

                    yield break;
                }

                streamResolvedSpell = streamRoutedSpell.Value.Spell;

                streamRoutingQuery = streamRoutedSpell.Value.QueryEmbedding;
            }

            ParsedSpell? streamActiveSpell = streamResolvedSpell?.Primary;

            IReadOnlyList<ParsedSpell>? streamResonants = streamResolvedSpell?.Resonants;

            TapestryInvocationSelection? streamTapestrySelection = await tapestryInvocationValidator
                .AuthorizeAsync(tapestryScopeRequest, invocationContext, inferenceToken).ConfigureAwait(false);

            RetrievalDiagnostics retrievalDiagnostics = seed?.RetrievalDiagnostics ?? new();

            retrievalDiagnostics.SessionId = grimoireTurn.SessionId ?? request.SessionId;

            Embedding<float>? streamQueryEmbedding;

            // Provider-independent and billed through TryRecordAuxiliaryUsageAsync, so the run resolves
            // it once and every fallback candidate reuses it (DESIGN §10.7.2).
            if (seed is { QueryEmbeddingResolved: true })
            {
                streamQueryEmbedding = seed.QueryEmbedding;
            }
            else
            {
                streamQueryEmbedding = await ResolveRagQueryEmbeddingAsync(request, streamTapestrySelection is not null, inferenceToken, retrievalDiagnostics, streamRoutingQuery).ConfigureAwait(false);

                if (seed is not null)
                {
                    seed.QueryEmbedding = streamQueryEmbedding;

                    seed.QueryEmbeddingResolved = true;
                }
            }

            SemanticContextChunk[]? streamSemanticContext = await RetrieveSemanticContextAsync(request, streamQueryEmbedding, inferenceToken, retrievalDiagnostics).ConfigureAwait(false);

            SagaMemory[]? streamSagaMemories = await RetrieveSagaMemoriesAsync(streamQueryEmbedding, invocationContext, inferenceToken, retrievalDiagnostics).ConfigureAwait(false);

            SessionAttachmentRetrievedChunk[]? streamAttachmentContext = await RetrieveSessionAttachmentContextAsync(
                request,
                streamQueryEmbedding,
                inferenceToken, retrievalDiagnostics).ConfigureAwait(false);

            streamAttachmentContext = AcceptAttachmentRagMaterializations(
                streamMaterializationLedger,
                streamAttachmentContext,
                lease.Provider,
                lease.ResolvedModel);

            streamSemanticContext = AcceptWorkspaceRagMaterializations(
                streamMaterializationLedger,
                streamSemanticContext,
                lease.Provider,
                lease.ResolvedModel,
                grimoireTurn.SessionId ?? request.SessionId);

            streamSagaMemories = AcceptSagaMaterializations(
                streamMaterializationLedger,
                streamSagaMemories,
                lease.Provider,
                lease.ResolvedModel,
                grimoireTurn.SessionId ?? request.SessionId);

            // Admitted last of the semantic sources so an exact raw leaf already in the ledger wins the
            // duplicate-content check against a Tapestry node covering the same text (DESIGN §21.11).
            TapestryRetrievedNode[]? streamRetrievedTapestry = await RetrieveAuthorizedTapestryAsync(
                streamTapestrySelection, streamQueryEmbedding, lease.Provider, lease.ResolvedModel, inferenceToken, retrievalDiagnostics).ConfigureAwait(false);

            TapestryContextNode[]? streamTapestryContext = AcceptTapestryMaterializations(
                streamMaterializationLedger,
                streamRetrievedTapestry,
                lease.Provider,
                lease.ResolvedModel,
                grimoireTurn.SessionId ?? request.SessionId);

            IReadOnlyList<LexiconEntryDto>? streamLexiconEntries = await RetrieveLexiconEntriesAsync(
                request,
                streamResolvedSpell?.Entities ?? Array.Empty<string>(),
                chatClient,
                lease.Provider,
                targetModel,
                invocationContext,
                inferenceToken, retrievalDiagnostics).ConfigureAwait(false);

            int streamMaxIndexItems = ArcanumSettingClamps.AttachmentsMaxIndexItemsInPrompt(
                streamAttachmentSettings.MaxIndexItemsInPrompt);

            int streamMaxIndexBytes = ArcanumSettingClamps.AttachmentsMaxIndexBytesInPrompt(
                streamAttachmentSettings.MaxIndexBytesInPrompt);

            // Declared here so that every prompt build in this attempt reads the same admitted content,
            // and resolved once below, at the first point where the attempt's own tool surface and options
            // exist: measuring head-room without them would overstate what fits.
            CovenantDispatchPlan streamCovenantDispatch = CovenantDispatchPlan.Empty;

            bool localReadContinuation = false;

            CovenantPromptContent? streamCovenantContent = null;

            SystemPromptDocument baseSystemPromptDocument = SystemPromptBuilder.BuildDocument(
                request,
                streamCodexContent,
                streamActiveSpell,
                streamAcceptedAttachedFiles,
                dependencySpells: streamResonants,
                maxResonantBytes: ArcanumSettingClamps.MaxResonantBytes(
                    ArcanumRuntimeDefaults.Spells.MaxResonantBytes),
                semanticContext: streamSemanticContext,
                sagaMemories: streamSagaMemories,
                lexiconEntries: streamLexiconEntries,
                maxLexiconInjectedBytes: ArcanumSettingClamps.LexiconMaxInjectedBytes(
                    settings.Value.ResolveIntelligence().LexiconMaxInjectedBytes),
                sessionAttachmentsIndex: streamAttachmentPrep.IndexItems,
                maxIndexItems: streamMaxIndexItems,
                maxIndexBytes: streamMaxIndexBytes,
                sessionAttachmentContext: streamAttachmentContext,
                tapestryContext: streamTapestryContext,
                covenant: streamCovenantContent,
                    campaignRollup: campaignTurn?.Artifact?.Content,
                    enableCampaignRollups: settings.Value.ResolveIntelligence().EnableCampaignRollups,
                    campaignRollupSensitive: campaignTurn?.Artifact?.Sensitivity is ContentSensitivity.CovenantDerived);
            baseSystemPromptDocument = CompleteDocument(baseSystemPromptDocument);

            SystemPromptDocument streamSystemPromptDocument = baseSystemPromptDocument;

            SystemPromptDocument ordinarySystemPromptDocument = baseSystemPromptDocument;

            PromptCachePreparedPrompt? streamCachePrepared = null;

            bool ordinaryCacheFallbackSelected = false;

            bool cacheV2Enabled = settings.Value.Features.DynamicContextInjectionV2
                && invocationContext.Surface is ArcanumExecutionSurface.SessionBackedOperatorTurn or ArcanumExecutionSurface.StatelessOperatorTurn
                && !SubagentExecutionAmbient.IsIsolated;

            PromptCacheDispatchValidator? cacheValidator = cacheV2Enabled
                ? serviceProvider.GetService<PromptCacheDispatchValidator>() : null;

            SystemPromptBuildResult ordinarySystemPromptBuild = ordinarySystemPromptDocument.BuildResult();

            SystemPromptBuildResult selectedSystemPromptBuild = ordinarySystemPromptBuild;

            string streamBuiltSystemPrompt = selectedSystemPromptBuild.Prompt;

            bool streamContextUsesCompressedSummary = false;

            InferenceContextBuilder.PrependDynamicSystemMessage(chatMessages, streamBuiltSystemPrompt);

            void RebuildMaterializedSystemPrompt()
            {
                streamSystemPromptDocument = SystemPromptBuilder.BuildDocument(
                    request,
                    streamCodexContent,
                    streamActiveSpell,
                    streamAcceptedAttachedFiles,
                    sessionSummary: streamContextUsesCompressedSummary ? thread?.Summary : null,
                    dependencySpells: streamResonants,
                    maxResonantBytes: ArcanumSettingClamps.MaxResonantBytes(
                        ArcanumRuntimeDefaults.Spells.MaxResonantBytes),
                    semanticContext: streamSemanticContext,
                    sagaMemories: streamSagaMemories,
                    lexiconEntries: streamLexiconEntries,
                    maxLexiconInjectedBytes: ArcanumSettingClamps.LexiconMaxInjectedBytes(
                        settings.Value.ResolveIntelligence().LexiconMaxInjectedBytes),
                    sessionAttachmentsIndex: streamAttachmentPrep.IndexItems,
                    maxIndexItems: streamMaxIndexItems,
                    maxIndexBytes: streamMaxIndexBytes,
                    sessionAttachmentContext: streamAttachmentContext,
                    tapestryContext: streamTapestryContext,
                    covenant: streamCovenantContent,
                    campaignRollup: campaignTurn?.Artifact?.Content,
                    enableCampaignRollups: settings.Value.ResolveIntelligence().EnableCampaignRollups,
                    campaignRollupSensitive: campaignTurn?.Artifact?.Sensitivity is ContentSensitivity.CovenantDerived);

                streamSystemPromptDocument = CompleteDocument(streamSystemPromptDocument);

                ordinarySystemPromptDocument = streamSystemPromptDocument;

                if (!streamContextUsesCompressedSummary)
                {
                    baseSystemPromptDocument = ordinarySystemPromptDocument;
                }

                ordinarySystemPromptBuild = ordinarySystemPromptDocument.BuildResult();

                streamCachePrepared = streamCachePrepared?.Rebuild(ordinarySystemPromptDocument);
                streamSystemPromptDocument = streamCachePrepared?.Document ?? ordinarySystemPromptDocument;

                selectedSystemPromptBuild = streamCachePrepared?.Build ?? ordinarySystemPromptBuild;

                streamBuiltSystemPrompt = selectedSystemPromptBuild.Prompt;

                if (chatMessages.Count > 0 && chatMessages[0].Role == ChatRole.System)
                {
                    chatMessages[0] = new MeAiChatMessage(ChatRole.System, streamBuiltSystemPrompt);
                }
            }

            ContentSensitivity ResolveCallSensitivity() => covenantScope is { } scope
                ? CovenantDispatchGate.ResolveSensitivity(scope, streamCovenantDispatch).Level
                : campaignTurn?.Artifact?.Sensitivity ?? ContentSensitivity.None;

            bool CanDiscloseWorkspaceMutations() => covenantScope?.Protection is null && ResolveCallSensitivity() == ContentSensitivity.None;

            bool TrySelectOrdinaryCacheFallback(ModelCallRetryDirective directive)
            {
                if (directive != ModelCallRetryDirective.OrdinaryPromptCacheFallback
                    || ordinaryCacheFallbackSelected || streamCachePrepared is null)
                {
                    return false;
                }

                // One ordinary restart per provider attempt. Keep later rounds ordinary after proof loss.
                ordinaryCacheFallbackSelected = true;

                streamCachePrepared = null;

                streamSystemPromptDocument = ordinarySystemPromptDocument;

                selectedSystemPromptBuild = ordinarySystemPromptBuild;

                streamBuiltSystemPrompt = selectedSystemPromptBuild.Prompt;

                chatMessages[0] = new MeAiChatMessage(ChatRole.System, streamBuiltSystemPrompt);

                return true;
            }

            async ValueTask RefreshCacheLayoutAsync(ChatOptions options, CancellationToken ct)
            {
                if (!cacheV2Enabled)
                {
                    return;
                }

                streamCachePrepared = cacheValidator is null || ordinaryCacheFallbackSelected ? null : await cacheValidator.PrepareAsync(
                    lease, ordinarySystemPromptDocument, options, invocationContext.Campaign, ResolveCallSensitivity(), ct).ConfigureAwait(false);

                streamSystemPromptDocument = streamCachePrepared?.Document ?? ordinarySystemPromptDocument;

                selectedSystemPromptBuild = streamCachePrepared?.Build ?? ordinarySystemPromptBuild;

                streamBuiltSystemPrompt = selectedSystemPromptBuild.Prompt;

                if (chatMessages.Count > 0 && chatMessages[0].Role == ChatRole.System)
                {
                    chatMessages[0] = new MeAiChatMessage(ChatRole.System, streamBuiltSystemPrompt);
                }

                if (streamCachePrepared is { } prepared && !prepared.CanBind(chatMessages, options))
                {
                    streamCachePrepared = null;

                    streamSystemPromptDocument = ordinarySystemPromptDocument;

                    selectedSystemPromptBuild = ordinarySystemPromptBuild;

                    streamBuiltSystemPrompt = selectedSystemPromptBuild.Prompt;

                    chatMessages[0] = new MeAiChatMessage(ChatRole.System, streamBuiltSystemPrompt);
                }
            }

            bool RemoveSemanticMaterialization(ContextMaterializationEntry removed)
            {
                bool changed = removed.SourceKind switch
                {
                    ContextMaterializationSourceKind.AttachmentRag =>
                        RemoveAttachmentRagChunk(ref streamAttachmentContext, removed),

                    ContextMaterializationSourceKind.WorkspaceRag =>
                        RemoveWorkspaceRagChunk(ref streamSemanticContext, removed),

                    ContextMaterializationSourceKind.SagaMemory =>
                        RemoveSagaMemory(ref streamSagaMemories, removed),

                    ContextMaterializationSourceKind.TapestryMemory =>
                        RemoveTapestryNode(ref streamTapestryContext, removed),

                    _ => false,
                };

                if (!changed)
                {
                    return false;
                }

                RebuildMaterializedSystemPrompt();

                return true;
            }

            void ReconcileSuppressedSemanticContext()
            {
                bool changed = PruneSuppressedAttachmentRag(
                    ref streamAttachmentContext,
                    streamMaterializationLedger);

                changed |= PruneSuppressedWorkspaceRag(
                    ref streamSemanticContext,
                    streamMaterializationLedger);

                if (!changed)
                {
                    return;
                }

                RebuildMaterializedSystemPrompt();
            }

            if (streaming && !streamTurnBegunEarly && !InferenceContextBuilder.HasStatelessMessages(request))
            {
                classification.PreparingAssistantEntry = true;

                Result<GrimoireTurnWriter.TurnHandle> lateBegun = await grimoireTurnWriter
                    .BeginStreamedAssistantReplyAsync(
                        request,
                        invocationContext,
                        prompt,
                        targetModel,
                        inferenceToken,
                        claimLease: campaignTurn?.ClaimLease)
                    .ConfigureAwait(false);

                classification.PreparingAssistantEntry = false;

                if (lateBegun.IsFailure)
                {
                    yield return await FailureFrameAsync(lateBegun.Error);

                    yield break;
                }

                grimoireTurn = lateBegun.Value;

                grimoireTurn.OutputProtection = () => covenantScope?.Protection;

                campaignTurn?.MarkBegun();

                if (seed is not null)
                {
                    seed.Turn = grimoireTurn;
                }
            }

            if (grimoireTurn.SessionId is { } bcid)
            {
                if (streaming)
                {
                    yield return new IntelligenceEvent(
                        IntelligenceEventType.SessionBound,
                        "Session started",
                        bcid.ToString());

                    yield return new IntelligenceEvent(
                        IntelligenceEventType.ConversationBound,
                        "Conversation started",
                        bcid.ToString());
                }

                if (streamAttachmentPrep.PendingTurnId is not null)
                {
                    string? promoteError = await SessionAttachmentTurnService
                        .PromotePendingAsync(
                            sessionAttachmentStore,
                            streamAttachmentPrep.PendingTurnId,
                            bcid,
                            grimoireTurn.AssistantEntryId,
                            inferenceToken,
                            logger)
                        .ConfigureAwait(false);

                    if (promoteError is not null)
                    {
                        if (!streaming)
                        {
                            classification.BufferedTerminal = Result<PromptTurnResult>.Failure(
                                new Error(ErrorCodes.Validation.AttachedFiles, promoteError));
                        }

                        if (streaming)
                        {
                            yield return await FailureFrameAsync(new Error(ErrorCodes.Validation.AttachedFiles, promoteError));
                        }

                        await grimoireTurnWriter
                            .ResolveInterruptedAndMarkFinalizedAsync(
                                grimoireTurn,
                                null,
                                CancellationToken.None,
                        interruptionOutcome: RecordTerminal(new Error(ErrorCodes.Validation.AttachedFiles, promoteError)))
                            .ConfigureAwait(false);

                        yield break;
                    }
                }
            }

            // Per-turn live HITL emitter — created before server tool-set assembly. The availability bit
            // was fixed before auxiliary inference so a required client ask_human can fail without a
            // routing or Lexicon model call when this surface cannot provide a live response channel.
            // Also published via AsyncLocal for the tool-call site: in-process tools read it directly, and
            // SdkMcpClientWrapper.CallToolAsync hands it to the connection's McpElicitationSink so the MCP
            // ElicitationHandler, which runs on the SDK receive loop where the ambient is never visible,
            // can emit ask_human-shaped frames on this same channel during nested tool calls.
            Func<IntelligenceEvent, CancellationToken, Task>? liveHumanPromptEmit = null;

            // Buffered turns never have a live HITL channel — ask_human would deadlock until timeout.
            if (streaming && !request.UnattendedMode)
            {
                liveHumanPromptChannel = Channel.CreateUnbounded<IntelligenceEvent>();

                // One emitter instance per turn: the MCP connection's elicitation sink tells turns apart
                // by emitter identity, so every tool call of this turn must present the same instance.
                liveHumanPromptEmitter = new ChannelHumanPromptLiveEmitter(liveHumanPromptChannel, workAttempt);

                liveHumanPromptEmit = async (evt, ct) =>
                {
                    await liveHumanPromptChannel.Writer.WriteAsync(evt, ct).ConfigureAwait(false);
                };

                // V-2: NOT set here. This method is an async iterator, and an AsyncLocal write does
                // not survive a `yield return` — only an `await` does. The very next yield (the
                // ToolCall frame, before any tool executes) would silently discard this assignment,
                // so every tool invocation would observe HumanPromptLiveEmitterAmbient.Current as
                // null regardless. It is captured on the turn's ambient set instead and (re-)established
                // inside ProcessWithLiveWardsAsync, a plain non-yielding local function invoked with
                // zero intervening yields after each tool call's own ToolCall frame — see the comment
                // there. R-008 extended the same treatment to every other per-turn ambient.
                streamTurnAmbients.HumanPromptEmitter = liveHumanPromptEmitter;
            }

            GuildOperatorWorkspaceWrite? workspaceWrite = streamModelDeclaresToolsUnsupported
                ? null
                : await ResolveWorkspaceWriteAsync(request, invocationContext, grimoireTurn, inferenceToken).ConfigureAwait(false);

            List<AITool> streamToolSet = request.DisableAllTools
                || streamModelDeclaresToolsUnsupported
                ? []
                : request.ForwardClientTools
                    ? prevalidatedClientToolSet ?? []
                    : await BuildToolSetWithMcpAsync(
                        request,
                        streamResolvedSpell,
                        grimoireTurn.SessionId ?? request.SessionId,
                        grimoireTurn.AssistantEntryId,
                        inferenceToken,
                        memoryDelegation: memoryDelegation,
                        recallInvocation: invocationContext,
                        recallTurn: covenantScope,
                        workspaceWrite: workspaceWrite).ConfigureAwait(false);

            ToolExecutionPipeline.TurnContext streamTurnContext = await BuildTurnContextAsync(
                request,
                streamToolSet,
                humanInteractionAvailable || (preserveBufferedQuestion && CanSaveRecovery()),
                grimoireTurn,
                targetModel,
                streamAttachmentPrep.VisibleAttachmentIds,
                invocationContext,
                inferenceToken,
                workspaceWrite).ConfigureAwait(false);

            recoveryWorkspace = streamTurnContext.WorkspaceRoot;

            Result effectiveClientTools = ClientToolCapabilityValidator.ValidateEffectiveToolSet(
                request,
                streamTurnContext.InferenceTools);

            if (effectiveClientTools.IsFailure)
            {
                if (!streaming)
                {
                    classification.BufferedTerminal = Result<PromptTurnResult>.Failure(
                        effectiveClientTools.Error);
                }

                await grimoireTurnWriter
                    .ResolveInterruptedAndMarkFinalizedAsync(
                        grimoireTurn,
                        null,
                        CancellationToken.None,
                        interruptionOutcome: RecordTerminal(effectiveClientTools.Error))
                    .ConfigureAwait(false);

                yield return await FailureFrameAsync(effectiveClientTools.Error);

                yield break;
            }

            bool streamUsesTools = !request.DisableAllTools && streamTurnContext.InferenceTools.Count > 0;

            if (deferredAttachmentMaterializations.Count > 0)
            {
                ChatOptions attachmentAdmissionOptions = CreateInferenceChatOptions(
                    streamUsesTools,
                    streamTurnContext.InferenceTools,
                    request,
                    lease);

                foreach ((SessionAttachmentExplicitMaterialization materialization,
                         ContextMaterializationIdentity identity)
                         in deferredAttachmentMaterializations)
                {
                    SessionAttachmentReferenceMaterialization reference =
                        await SessionAttachmentTurnService.MaterializeReferenceAsync(
                            materialization.Record,
                            sessionAttachmentStore,
                            settings.Value,
                            lease.ResolvedModel,
                            inferenceToken,
                            logger,
                            frozenReference: materialization.FrozenReference).ConfigureAwait(false);

                    if (reference.ErrorMessage is not null)
                    {
                        Error referenceError = new(
                            reference.ErrorCode,
                            reference.ErrorMessage);

                        if (!streaming)
                        {
                            classification.BufferedTerminal = Result<PromptTurnResult>.Failure(referenceError);
                        }

                        if (streaming)
                        {
                            yield return await FailureFrameAsync(referenceError);
                        }

                        await grimoireTurnWriter
                            .ResolveInterruptedAndMarkFinalizedAsync(
                                grimoireTurn,
                                null,
                                CancellationToken.None,
                        interruptionOutcome: RecordTerminal(referenceError))
                            .ConfigureAwait(false);

                        yield break;
                    }

                    List<AIContent> candidateAppendedContext = [.. acceptedAppendedContext];

                    candidateAppendedContext.InsertRange(
                        deferredAttachmentInsertionIndex,
                        reference.Contents);

                    List<MeAiChatMessage> admissionMessages = chatMessages
                        .Select(static message => new MeAiChatMessage(
                            message.Role,
                            [.. message.Contents])
                        {
                            AuthorName = message.AuthorName,
                        })
                        .ToList();

                    InferenceContextBuilder.AppendContentsToLastMessage(
                        admissionMessages,
                        candidateAppendedContext);

                    ModelCallContext attachmentAdmissionContext = BuildModelCallContext(lease, request);

                    (bool admissionCompressed, List<MeAiChatMessage> preparedAdmissionMessages) =
                        inferenceContextBuilder.TryApplyContextCompressionIfNeeded(
                            new ContextCompressionRequest
                            {
                                Request = streamContextRequest,

                                Messages = admissionMessages,

                                Thread = thread,

                                NewUserPrompt = prompt,

                                PreserveToolHistory = covenantScope?.HistoryTainted is true,
                                RecoveryQuestionEntryId = recoveryQuestionEntryId,
                                RestoreNativeRecoveryQuestion = !request.ConfirmRecoveryRouteChange,

                                Lease = lease,

                                ChatOptions = attachmentAdmissionOptions,

                                CodexContent = streamCodexContent,

                                ActiveSpell = streamActiveSpell,

                                DependencySpells = streamResonants,

                                ReservedAnswerTokens = attachmentAdmissionContext.ReservedAnswerTokens,

                                ReservedReasoningTokens = attachmentAdmissionContext.ReservedReasoningTokens,

                                AppendedContents = candidateAppendedContext,

                                SemanticContext = streamSemanticContext,

                                SagaMemories = streamSagaMemories,

                                SessionAttachmentContext = streamAttachmentContext,

                                TapestryContext = streamTapestryContext,

                                LexiconEntries = streamLexiconEntries,

                                SessionAttachmentsIndex = streamAttachmentPrep.IndexItems,

                                MaxIndexItems = streamMaxIndexItems,

                                MaxIndexBytes = streamMaxIndexBytes,

                                ScryingFoci = streamContextRequest.ScryingFoci,

                                CampaignRollup = campaignTurn?.Artifact,

                                EnableCampaignRollups = settings.Value.ResolveIntelligence().EnableCampaignRollups,
                            });

                    bool RemoveSemanticForAttachmentAdmission(ContextMaterializationEntry removed)
                    {
                        bool changed = RemoveSemanticMaterialization(removed);

                        if (!changed)
                        {
                            return false;
                        }

                        SystemPromptDocument admissionSystemPrompt = SystemPromptBuilder.BuildDocument(
                            request,
                            streamCodexContent,
                            streamActiveSpell,
                            streamAcceptedAttachedFiles,
                            sessionSummary: admissionCompressed ? thread?.Summary : null,
                            dependencySpells: streamResonants,
                            maxResonantBytes: ArcanumSettingClamps.MaxResonantBytes(
                                ArcanumRuntimeDefaults.Spells.MaxResonantBytes),
                            semanticContext: streamSemanticContext,
                            sagaMemories: streamSagaMemories,
                            lexiconEntries: streamLexiconEntries,
                            maxLexiconInjectedBytes: ArcanumSettingClamps.LexiconMaxInjectedBytes(
                                settings.Value.ResolveIntelligence().LexiconMaxInjectedBytes),
                            sessionAttachmentsIndex: streamAttachmentPrep.IndexItems,
                            maxIndexItems: streamMaxIndexItems,
                            maxIndexBytes: streamMaxIndexBytes,
                            sessionAttachmentContext: streamAttachmentContext,
                            tapestryContext: streamTapestryContext,
                    covenant: streamCovenantContent,
                    campaignRollup: campaignTurn?.Artifact?.Content,
                    enableCampaignRollups: settings.Value.ResolveIntelligence().EnableCampaignRollups,
                    campaignRollupSensitive: campaignTurn?.Artifact?.Sensitivity is ContentSensitivity.CovenantDerived);

                        admissionSystemPrompt = CompleteDocument(admissionSystemPrompt);

                        if (preparedAdmissionMessages.Count > 0
                            && preparedAdmissionMessages[0].Role == ChatRole.System)
                        {
                            preparedAdmissionMessages[0] = new MeAiChatMessage(
                                ChatRole.System,
                                admissionSystemPrompt.Render());
                        }

                        return true;
                    }

                    Result attachmentAdmission = EnsureContextBudgetWithMaterializations(
                        preparedAdmissionMessages,
                        attachmentAdmissionOptions,
                        lease,
                        request,
                        streamMaterializationLedger,
                        RemoveSemanticForAttachmentAdmission,
                        out _,
                        // Candidate messages are discarded after this attachment fit check. Keep
                        // their notice-size accounting without publishing hypothetical evictions.
                        progress: new ToolLoopProgressDetector());

                    if (attachmentAdmission.IsFailure)
                    {
                        string attachmentLabel = SystemPromptBuilder.HardenAttachmentIndexName(
                            materialization.Record.OriginalFileName);

                        if (attachmentLabel.Length == 0)
                        {
                            attachmentLabel = materialization.Record.Id.ToString();
                        }

                        Error boundaryError = attachmentAdmission.Error with
                        {
                            Message = $"Attachment '{attachmentLabel}' cannot fit in the resolved provider context. "
                                + attachmentAdmission.Error.Message
                                + " Use a larger-context model or reference fewer attachments in this turn.",
                        };

                        if (!streaming)
                        {
                            classification.BufferedTerminal = Result<PromptTurnResult>.Failure(boundaryError);
                        }

                        if (streaming)
                        {
                            yield return await FailureFrameAsync(boundaryError);
                        }

                        await grimoireTurnWriter
                            .ResolveInterruptedAndMarkFinalizedAsync(
                                grimoireTurn,
                                null,
                                CancellationToken.None,
                        interruptionOutcome: RecordTerminal(boundaryError))
                            .ConfigureAwait(false);

                        yield break;
                    }

                    acceptedAppendedContext.InsertRange(
                        deferredAttachmentInsertionIndex,
                        reference.Contents);

                    deferredAttachmentInsertionIndex += reference.Contents.Count;

                    _ = streamMaterializationLedger.TryMarkInjected(identity, providerRound: 0);
                }
            }

            string? inferenceError;

            Error? inferenceTypedError = null;

            string? streamFinishReason = null;

            UsageDetails? streamFinalUsage = null;

            ChatCompletionUsage? streamAccumulatedUsage = null;

            StructuredOutputSettings structuredOutput = ResolveStructuredOutputPolicy(request);
            GuardrailsSettings guardrails = settings.Value.ResolveGuardrails();
            GuardrailsStreamingMode guardrailsStreamingMode = guardrails.StreamingMode;

            bool guardrailsOutputActive = !HostProcessToolPolicy.AllowsUnrestrictedForegroundExecution && guardrails.Enabled
                && (guardrails.BlockToxicity
                    || guardrails.BlockedTopics is { Length: > 0 });

            if (streaming && guardrailsOutputActive && guardrailsStreamingMode == GuardrailsStreamingMode.Passthrough)
            {
                logger.LogWarning(
                    "Internal guardrail streaming mode resolved to Passthrough; blocked assistant output may reach the client before the post-hoc filter runs. Public configuration fixes this policy to Buffered.");
            }

            bool bufferTokens = streaming
                && ((guardrailsStreamingMode == GuardrailsStreamingMode.Buffered && guardrailsOutputActive)
                    || (string.Equals(request.ResponseFormat?.Trim(), "json_schema", StringComparison.OrdinalIgnoreCase)
                        && structuredOutput.Enabled
                        && structuredOutput.StrictMode));

            BufferedOutputFrameAccumulator bufferedOutputFrames = new();

            bool replacementOutputPreservesContentOrder = false;

            bool suppressInvocationFailures =
                streaming || settings.Value.ResolveIntelligence().TolerateToolFailures;

            ChatOptions? lastInferenceChatOptions = null;

            bool streamingContextPrepared = false;

            bool streamToolCompatibilityRetry = false;

            while (true)
            {
                bool streamOuterRestart = false;

                // The outer loop repeats only for the pre-commit no-tools compatibility restart.
                streamAccumulator.Clear();

                ephemeralReasoningSegments.Clear();

                bufferedOutputFrames.Clear();

                replacementOutputPreservesContentOrder = false;

                streamAccumulatedUsage = null;

                bufferedFinalResponse = null;

                if (!streaming)
                {
                    // Buffered no-tools restart rebuilds the message list each outer attempt.
                    chatMessages = InferenceContextBuilder.BuildInitialMeAiChatMessages(
                        streamContextRequest,
                        thread,
                        prompt,
                        preserveToolHistory: covenantScope?.HistoryTainted is true,
                        recoveryQuestionEntryId: recoveryQuestionEntryId,
                        restoreNativeRecoveryQuestion: !request.ConfirmRecoveryRouteChange,
                        useOllamaHistoryRoles: ollama);

                    InferenceContextBuilder.PrependDynamicSystemMessage(chatMessages, streamBuiltSystemPrompt);

                    streamSystemPromptDocument = baseSystemPromptDocument;

                    ordinarySystemPromptDocument = baseSystemPromptDocument;

                    ordinarySystemPromptBuild = ordinarySystemPromptDocument.BuildResult();

                    streamCachePrepared = null;
                }

                ChatOptions streamChatOptions = CreateInferenceChatOptions(streamUsesTools, streamTurnContext.InferenceTools, request, lease);

                if (streamCovenantContent is not null)
                {
                    // Head-room is measured against the transcript as it stands, and only a Covenant-free
                    // transcript makes that measurement honest. A restart inheriting the previous attempt's
                    // Covenant bytes counts them as somebody else's context and admits less than fits, and
                    // if the shrunken head-room refuses outright, the rebuild below is skipped and this
                    // attempt would dispatch the very content its own planner declined.
                    streamCovenantContent = null;

                    RebuildMaterializedSystemPrompt();
                }

                // Give ordinary Covenant content its full budget before offering an optional declaration.
                streamCovenantDispatch = ResolveCovenantAdmission(
                    covenantScope,
                    lease,
                    request,
                    chatMessages,
                    streamChatOptions);

                bool ProtectedInputs() => streamCovenantDispatch.HasAdmittedContent || covenantScope?.HistoryTainted == true
                    || covenantScope?.Protection is not null || covenantScope?.DerivedSensitivity is not null
                    || campaignTurn?.Artifact?.Sensitivity is ContentSensitivity.CovenantDerived;

                if (workAttempt?.Work.ObserveOrdinaryTools == true
                    && MetamagicSelection.OperationDigest(streamChatOptions) is { } digest)
                    logger.LogInformation("Metamagic ordinary tools {Digest}", digest);

                void RecordDecision(MetamagicDisposition outcome) =>
                    logger.LogInformation("Metamagic decision {Attempt} {Outcome}", workAttempt!.Id, outcome);

                MetamagicAttempt? metamagic = null;

                LocalRuntimeInspector? metamagicInspector = null;

                if (workAttempt?.Work.ForAttempt(request) is { } revision)
                {
                    metamagic = MetamagicAttempt.TryCreate(revision, lease, streamChatOptions, streamTurnContext,
                        request, memoryDelegation is not null, streamActiveSpell is not null, ProtectedInputs, out var disposition);

                    if (metamagic is not null)
                    {
                        metamagicInspector = serviceProvider?.GetService<LocalRuntimeInspector>();

                        if (!await revision.IsValidAsync(lease, metamagicInspector, settings.Value, inferenceToken).ConfigureAwait(false))
                        {
                            disposition = MetamagicDisposition.StalePrerequisite;

                            metamagic = null;
                        }
                    }

                    RecordDecision(disposition);
                }

                using var sequenceMetrics = metamagic?.UsesSequence == true
                    ? new MetamagicSequenceMetrics(logger, workAttempt!.Id) : null;

                ChatOptions providerChatOptions = metamagic?.DescribeToProvider(streamChatOptions) ?? streamChatOptions;

                if (metamagic?.RequestedPair is { } requestedPair && !ReferenceEquals(providerChatOptions, streamChatOptions))
                {
                    providerChatOptions.Instructions += "\n\n" + MetamagicManifest.RequestedInstruction + "\n"
                        + MetamagicAttempt.ArgumentsJson(requestedPair);

                    sequenceMetrics!.Opportunities++;
                }

                if (streamCovenantDispatch.HasAdmittedContent)
                {
                    streamCovenantContent = streamCovenantDispatch.Content;

                    RebuildMaterializedSystemPrompt();
                }

                if (streamCovenantDispatch.Admission is { ConfirmedAdmitted: true } streamCovenantAdmission)
                {
                    // Recorded whether or not anything was dropped: zero is a measurement here, and an
                    // operator asking why a preference was not honored needs to see that the answer is
                    // "nothing was pressured" rather than "nobody looked".
                    streamMaterializationLedger.RecordCovenantPressure(
                        streamCovenantAdmission.ProposedRemovals,
                        (int)Math.Min(int.MaxValue, streamCovenantAdmission.PressuredProposedTokens));
                }
                else if (streamCovenantDispatch.Admission is not null)
                {
                    // A refusal marks every candidate Pressured and counts every Proposed entry as a
                    // removal, but nothing was trimmed: Confirmed is all-or-fail, so the entire section
                    // was withheld. Reporting those counts as Proposed pressure would tell an operator
                    // their standing agreement was honored minus a few preferences, when none of it was
                    // sent at all -- the one outcome that must never be silent.
                    streamMaterializationLedger.RecordCovenantConfirmedNoFit();
                }

                // Structured-output repair cannot interpret a Metamagic proposal.
                // Retain the native options even if the initial declaration is later retired.
                lastInferenceChatOptions = streamChatOptions;

                if (!streaming || !streamingContextPrepared)
                {
                    ModelCallContext preparationContext = BuildModelCallContext(lease, request);
                    InferenceContextBuilder.AppendContentsToLastMessage(
                        chatMessages,
                        streamAppendedContext);
                    (bool compressed, List<MeAiChatMessage> preparedMessages) =
                        inferenceContextBuilder.TryApplyContextCompressionIfNeeded(
                            new ContextCompressionRequest
                            {
                                Request = streamContextRequest,
                                Messages = chatMessages,
                                Thread = thread,
                                NewUserPrompt = prompt,

                                PreserveToolHistory = covenantScope?.HistoryTainted is true,
                                RecoveryQuestionEntryId = recoveryQuestionEntryId,
                                RestoreNativeRecoveryQuestion = !request.ConfirmRecoveryRouteChange,
                                Lease = lease,
                                ChatOptions = providerChatOptions,
                                CodexContent = streamCodexContent,
                                ActiveSpell = streamActiveSpell,
                                DependencySpells = streamResonants,
                                ReservedAnswerTokens = preparationContext.ReservedAnswerTokens,
                                ReservedReasoningTokens = preparationContext.ReservedReasoningTokens,
                                AppendedContents = streamAppendedContext,
                                SemanticContext = streamSemanticContext,
                                SagaMemories = streamSagaMemories,
                                SessionAttachmentContext = streamAttachmentContext,
                                TapestryContext = streamTapestryContext,
                                LexiconEntries = streamLexiconEntries,
                                SessionAttachmentsIndex = streamAttachmentPrep.IndexItems,
                                MaxIndexItems = streamMaxIndexItems,
                                MaxIndexBytes = streamMaxIndexBytes,
                                ScryingFoci = streamContextRequest.ScryingFoci,

                                CampaignRollup = campaignTurn?.Artifact,

                                EnableCampaignRollups = settings.Value.ResolveIntelligence().EnableCampaignRollups,
                                Covenant = streamCovenantContent,
                            });
                    chatMessages = preparedMessages;
                    streamingContextPrepared = true;

                    if (compressed)
                    {
                        streamContextUsesCompressedSummary = true;

                        // The one rebuild path, rather than a second copy of the same call. Compression
                        // replaced the whole transcript, so the document and chatMessages[0] have to be
                        // rewritten together: the dispatch gate compares them and fails the turn closed on
                        // any divergence, so a rebuild that refreshed only the document would refuse every
                        // compressed turn that carried Covenant content.
                        RebuildMaterializedSystemPrompt();

                        if (streaming)
                        {
                            yield return new IntelligenceEvent(
                                IntelligenceEventType.Status,
                                IntelligenceStatusMessages.MemoryCompressionNotice);
                        }
                        else
                        {
                            logger.LogInformation(IntelligenceStatusMessages.MemoryCompressionNotice);
                        }
                    }
                }

                strategyRecovery.EscapeToolResults(chatMessages);

                int streamToolRoundCount = 0;

                // A terminal condition belongs to this attempt even if provider drift or a
                // context rebuild later retires the optional Metamagic policy.
                bool answerOnly = false;

                int hostToolRoundCount = 0;

                bool onlyLocalReads = memoryDelegation is null && streamActiveSpell is null
                    && invocationContext is { Surface: ArcanumExecutionSurface.SessionBackedOperatorTurn, GuildBinding: null }
                    && !request.ForwardClientTools && !streamTurnContext.SanctumEnabled && !streamTurnContext.SanctumPolicyUnreadable;

                localReadContinuation = false;

                MetamagicAttempt.Callback? scheduledAction = null;

                string? metamagicAuthor = null;

                string? metamagicMiss = null;

                (string CallId, MeAiChatMessage Message, bool IsRead, MetamagicReadPair? Pair)? discovery = null;

                bool readHintOffered = false;

                bool correctingSequence = false;

                inferenceError = null;

                inferenceTypedError = null;

                Exception? streamingMoveNextFailure = null;

                // A Familiar can perform work inside its own process. Let its call settle before
                // handing off the Session, while Ollama and other request/response transports can
                // interrupt an otherwise idle generation as soon as a correction arrives.
                if (lease.Provider.Type is not (AiProviderKind.ClaudeCodeCli or AiProviderKind.CodexCli))
                {
                    workAttempt?.Arm();
                }

                while (true)
                {
                    MetamagicAttempt.Callback? hostAction = scheduledAction;

                    scheduledAction = null;

                    MetamagicAttempt.Proposal? deferredAction = null;

                    bool unplannedSequenceRead = false;

                    string? roundText = null;

                    IReadOnlyList<TextReasoningContent> rawRoundReasoning = [];

                    List<FunctionCallContent> toolCalls;

                    // Steering can suppress Settle's callback. The resulting provider
                    // fallback belongs to the same retired attempt and must stop too.
                    if (metamagic is not null && (streamToolRoundCount > 0 || correctingSequence))
                    {
                        workAttempt!.Token.ThrowIfCancellationRequested();

                        InferenceWorkAttempt.ThrowIfDispatchCancelled(inferenceToken);
                    }

                    var continuation = metamagic is not null && streamToolRoundCount > 0
                        ? new MetamagicContinuation(logger, workAttempt!.Work.Metamagic!.WitnessKey, workAttempt,
                            metamagic.Revision, metamagicAuthor, streamToolRoundCount, hostAction,
                            metamagicMiss ?? metamagic.FallbackReason)
                        : null;

                    if (metamagic is not null && (streamToolRoundCount > 0 || correctingSequence))
                    {
                        var access = await workAttempt!.Work.Metamagic!.IsValidAsync(
                            lease, metamagicInspector, settings.Value, inferenceToken).ConfigureAwait(false)
                            ? metamagic.CurrentAccess : MetamagicDisposition.StalePrerequisite;

                        if (access != MetamagicDisposition.Eligible)
                        {
                            RecordDecision(access);

                            if (hostAction is not null) continuation?.Retire(logger, "authorityChanged");

                            if (correctingSequence)
                            {
                                inferenceError = "The invalid sequence could not be retried because the attempt changed.";

                                inferenceTypedError = new Error(ErrorCodes.Hub.ProviderToolCallInvalid, inferenceError);

                                streamAccountingStatus = InferenceRunStatus.Failed;

                                break;
                            }

                            hostAction = null;

                            metamagic = null;

                            providerChatOptions = streamChatOptions;
                        }
                    }

                    if (hostAction is not null && metamagic!.TryConsume(hostAction))
                    {
                        InferenceWorkAttempt.ThrowIfDispatchCancelled(inferenceToken);

                        logger.LogInformation("Metamagic handoff {Attempt} {Round} {Outcome}",
                            workAttempt!.Id, hostAction.Decision.Round, "consumed");

                        hostToolRoundCount++;

                        toolCalls = [hostAction.Decision.CreateCall()];
                    }
                    else
                    {
                        if (hostAction is not null)
                        {
                            RecordDecision(MetamagicDisposition.StalePrerequisite);

                            continuation?.Retire(logger, "inputChanged");
                        }

                        hostAction = null;

                        metamagic?.Prepare(streamMaterializationLedger, streamToolRoundCount);

                        if (metamagic?.RetireDeclaration == true) providerChatOptions = metamagic.AfterProposal(streamChatOptions);

                        if (correctingSequence && metamagic is not null)
                        {
                            providerChatOptions = metamagic.DescribeToProvider(streamChatOptions);

                            if (!ReferenceEquals(providerChatOptions, streamChatOptions))
                                providerChatOptions.Instructions += "\n\n" + MetamagicManifest.CorrectionInstruction;
                        }

                        List<ChatResponseUpdate> roundUpdates = [];

                        ProviderCallProgress? completedProviderCall = null;

                        bool restartWithOrdinaryCache = false;

                        ChatResponse? bufferedRoundResponse = null;

                        streamTurnAmbients.SetProviderRound(streamToolRoundCount - hostToolRoundCount);

                        ReconcileSuppressedSemanticContext();

                        // Scope substitutions to this physical provider pass, including cache binding,
                        // budget attribution and disclosure. Restore on every exit, including retries.
                        using var historyProjection = metamagic?.History?.Project(chatMessages, request.Prompt,
                            metamagic.CanProjectHistory, inferenceToken);

                        using var discoveryHint = metamagic is { RetireDeclaration: false }
                            ? ToolStrategyRecovery.ProjectDiscovery(chatMessages, discovery) : null;

                        discovery = null;

                        await RefreshCacheLayoutAsync(providerChatOptions, inferenceToken).ConfigureAwait(false);

                        Result AdmitProviderPass(out ContextTokenBreakdown breakdown) => EnsureContextBudgetWithMaterializations(
                            chatMessages,
                            providerChatOptions,
                            lease,
                            request,
                            streamMaterializationLedger,
                            RemoveSemanticMaterialization,
                            out breakdown,
                            systemPromptAttribution: () => selectedSystemPromptBuild.Attribution,
                            progress: toolLoopProgressDetector,
                            discloseWorkspaceMutations: CanDiscloseWorkspaceMutations(),
                            strategyRecovery: strategyRecovery,
                            discoveryHint: discoveryHint);

                        Result streamContextGate = AdmitProviderPass(out ContextTokenBreakdown callBreakdown);

                        // Eviction notices are cumulative. Only a change to this projection's
                        // actual tool sequence can invalidate its ordinal references.
                        if (historyProjection is { IsIntact: false })
                        {
                            discoveryHint?.Dispose();

                            historyProjection.Dispose();

                            // Prepare already retired the prior plan. No callback or new proposal
                            // may rely on a lost observation. Rebind the surviving ordinary view.
                            metamagic = null;

                            providerChatOptions = streamChatOptions;

                            await RefreshCacheLayoutAsync(providerChatOptions, inferenceToken).ConfigureAwait(false);

                            streamContextGate = AdmitProviderPass(out callBreakdown);
                        }

                        if (CaptureToolEvidenceEviction(callBreakdown) is { } evictionNotice && streaming)
                            yield return new IntelligenceEvent(IntelligenceEventType.Status, evictionNotice.Message) { Notices = [evictionNotice] };

                        if (streamContextGate.IsFailure)
                        {
                            inferenceError = streamContextGate.Error.Message;
                            inferenceTypedError = streamContextGate.Error;

                            streamAccountingStatus = InferenceRunStatus.Failed;

                            if (!streaming)
                            {
                                await grimoireTurnWriter
                                    .ResolveInterruptedAndMarkFinalizedAsync(
                                        grimoireTurn,
                                        null,
                                        CancellationToken.None,
                            interruptionOutcome: RecordTerminal(streamContextGate.Error))
                                    .ConfigureAwait(false);

                                classification.BufferedTerminal = Result<PromptTurnResult>.Failure(streamContextGate.Error);
                            }

                            break;
                        }

                        // Disclosure precedes egress. Every physical dispatch that carries admitted
                        // Covenant content or tainted history commits its own durable receipt here, before
                        // the executor is reached; a receipt written afterwards could not record the one
                        // case it exists for, a call that left the process and then crashed. A turn that
                        // may stage also passes through, discloses nothing, and earns the admission its
                        // proposal tool runs under — the two obligations are separate, and treating them
                        // as one is what made a first proposal impossible to author.
                        localReadContinuation = onlyLocalReads && streamToolRoundCount > 0 && !ProtectedInputs()
                            && !streamTurnContext.ProtectedContent && covenantScope?.MayStage != true;

                        Result<CovenantDispatchAdmission?> streamCovenantGate = await AcknowledgeCovenantDispatchAsync(
                                covenantScope,
                                streamCovenantDispatch,
                                lease,
                                targetModel,
                                streaming,
                                streamSystemPromptDocument,
                                chatMessages,
                                providerChatOptions,
                                callBreakdown,
                                inferenceToken, localReadContinuation)
                            .ConfigureAwait(false);

                        if (streamCovenantGate.IsFailure)
                        {
                            inferenceError = streamCovenantGate.Error.Message;
                            inferenceTypedError = streamCovenantGate.Error;

                            streamAccountingStatus = InferenceRunStatus.Failed;

                            if (!streaming)
                            {
                                await grimoireTurnWriter
                                    .ResolveInterruptedAndMarkFinalizedAsync(
                                        grimoireTurn,
                                        null,
                                        CancellationToken.None,
                            interruptionOutcome: RecordTerminal(streamCovenantGate.Error))
                                    .ConfigureAwait(false);

                                classification.BufferedTerminal = Result<PromptTurnResult>.Failure(streamCovenantGate.Error);
                            }

                            break;
                        }

                        // Staging material only for a dispatch that earned an admission receipt, because a
                        // staging capability is minted from that receipt; a round that earned none
                        // replaces the previous round's with nothing.
                        streamTurnAmbients.StageCovenantRound(
                            streamCovenantGate.Value is { Receipt: not null } streamAdmitted
                            && covenantScope is { Collector: not null, HeadProbe: not null } stagingScope
                            && invocationContext.Campaign is { } stagingCampaign
                            && covenantToolCapabilities is not null
                                ? new CovenantToolStagingContext(
                                    stagingScope.Collector,
                                    stagingCampaign,
                                    streamAdmitted.Receipt,
                                    streamAdmitted.Receipt.Materialization,
                                    stagingScope.HeadProbe,
                                    invocationContext.CanStageCovenantMutation,
                                    covenantToolCapabilities,
                                    inferenceToken)
                                : null);

                        ModelCallPurpose streamPurpose = correctingSequence || (streamToolRoundCount == 0 && streamToolCompatibilityRetry)
                            ? ModelCallPurpose.ToolCompatibilityRetry
                            : streamToolRoundCount == 0 ? ModelCallPurpose.MainInference : ModelCallPurpose.ToolContinuation;
                        MemoryDelegationProtection? roundProtection = BindProtectedUsage(covenantScope, streamAccountingLocal,
                            lease.Provider.Name, targetModel, streamPurpose, out MemoryDelegationUsageCommit? roundUsageCommit);

                        PromptCachePlan streamPromptCachePlan = BuildPromptCachePlan(
                            lease,
                            streamSystemPromptDocument,
                            providerChatOptions,
                            PromptCacheSemanticNamespace.Main,
                            streamCachePrepared);

                        using NativeModelCallExecutor.FailureObservation? failureObservation =
                            ModelCallExecutor is NativeModelCallExecutor ? new() : null;

                        if (!streaming)
                        {
                            ModelCallOutcome modelCall;

                            {
                                modelCall = await ExecuteWizardBufferedAsync(
                                        chatClient,
                                        chatMessages,
                                        providerChatOptions,
                                        streamAccountingLocal.Budget,
                                        streamPurpose,
                                        inferenceToken,
                                        BuildModelCallContext(
                                            lease,
                                            request,
                                            callBreakdown,
                                            streamPromptCachePlan,
                                            ResolveCallSensitivity(),
                                            streamCachePrepared?.Bind(chatMessages, providerChatOptions),
                                            selectedSystemPromptBuild.Attribution,
                                            roundProtection,
                                            CreateTapestryObservation(streamTapestrySelection, streamQueryEmbedding, streamRetrievedTapestry, streamTapestryContext)), failureObservation, roundUsageCommit)
                                    .ConfigureAwait(false);
                            }

                            if (modelCall.IsFailure)
                            {
                                if (modelCall.Failure.HasUncertainProviderEffect)
                                    streamAccountingLocal.RecordUncertainProviderEffect();

                                if (TrySelectOrdinaryCacheFallback(modelCall.Failure.RetryDirective))
                                {
                                    continue;
                                }

                                if (modelCall.Failure.Cause is null)
                                {
                                    inferenceTypedError = modelCall.Error;
                                }

                                // Do not break the tool-round loop yet — the inferenceError handler
                                // below owns no-tools compatibility restart.
                                streamingMoveNextFailure = modelCall.Failure.Cause
                                    ?? new InvalidOperationException(modelCall.Error.Message);

                                bool invocationFailure = failureObservation is null
                                    || failureObservation.OriginOf(modelCall.Failure.Cause) == NativeModelCallExecutor.FailureOrigin.ModelInvocation;

                                inferenceError = invocationFailure
                                    ? BuildInferenceFailureMessage(lease, streamingMoveNextFailure) : PublicInferenceFailureMessage;

                                if (failureObservation is not null && inferenceTypedError is null)
                                    inferenceTypedError = ObservedCallFailure(inferenceError, invocationFailure);

                                classification.IsConnectivityFailure = invocationFailure && roundProtection?.Revocation.IsCancellationRequested != true
                                    && (modelCall.Failure.IsConnectivityFailure || IsConnectivityFailure(streamingMoveNextFailure, callerToken));
                            }
                            else
                            {
                                ModelCallResult bufferedCall = modelCall.Value;

                                metamagicAuthor = bufferedCall.ModelCallId;

                                if (bufferedCall.ContextBreakdown is { } bufferedBreakdown)
                                {
                                    contextBreakdownsByCall[bufferedCall.ModelCallId] = bufferedBreakdown;
                                }

                                bufferedRoundResponse = bufferedCall.Response;

                                bufferedFinalResponse = bufferedRoundResponse;

                                ChatCompletionUsage? bufferedUsage = MapUsageDetails(bufferedRoundResponse.Usage);

                                await RecordProviderCallUsageAsync(
                                        streamAccountingLocal,
                                        bufferedUsage,
                                        lease.Provider.Name,
                                        targetModel,
                                        streamPurpose,
                                        CancellationToken.None, roundUsageCommit)
                                    .ConfigureAwait(false);

                                string bufferedText = bufferedRoundResponse.Text ?? string.Empty;

                                if (bufferedText.Length > 0)
                                {
                                    _ = streamAccumulator.Append(bufferedText);

                                    if (ProviderAttemptCommitTracker.CommitsProviderAttempt(
                                            new ModelCallTextDelta(streamPurpose, modelCall.Value.ModelCallId, bufferedText)))
                                    {
                                        classification.ProviderCommitted = true;
                                    }
                                }

                                if (ProviderAttemptCommitTracker.CommitsProviderAttempt(bufferedCall.Reasoning))
                                {
                                    // Buffered responses do not yield ModelCallUpdate instances, so commit
                                    // from the executor's normalized metadata before validation/projection.
                                    classification.ProviderCommitted = true;
                                }

                                if (bufferedCall.Reasoning.Segments.Count > 0)
                                {
                                    foreach (ModelCallReasoningSegment segment in bufferedCall.Reasoning.Segments)
                                    {
                                        ephemeralReasoningSegments.Append(segment);
                                    }
                                }

                                streamAccumulatedUsage = AccumulateUsage(streamAccumulatedUsage, bufferedUsage);
                            }
                        }
                        else
                        {
                            IAsyncEnumerator<ModelCallUpdate> streamEnumerator = ExecuteWizardStreamingAsync(
                                        chatClient,
                                        chatMessages,
                                        providerChatOptions,
                                        streamAccountingLocal.Budget,
                                        streamPurpose,
                                        inferenceToken,
                                        BuildModelCallContext(
                                            lease,
                                            request,
                                            callBreakdown,
                                            streamPromptCachePlan,
                                            ResolveCallSensitivity(),
                                            streamCachePrepared?.Bind(chatMessages, providerChatOptions),
                                            selectedSystemPromptBuild.Attribution,
                                                roundProtection,
                                            CreateTapestryObservation(streamTapestrySelection, streamQueryEmbedding, streamRetrievedTapestry, streamTapestryContext)), failureObservation)
                                .GetAsyncEnumerator(inferenceToken);

                            try
                            {
                                while (true)
                                {
                                    bool hasNext;

                                    try
                                    {
                                        hasNext = await streamEnumerator.MoveNextAsync().ConfigureAwait(false);
                                    }
                                    catch (ProviderWorkDeferredException)
                                    {
                                        throw;
                                    }
                                    catch (OperationCanceledException) when (InferenceWorkAttempt.IsCancellationRequested(callerToken))
                                    {
                                        // Filtered on the caller's token, as ModelCallExecutor's buffered path
                                        // is: a provider timeout surfaces as a cancellation while the caller is
                                        // still listening, and it belongs in the generic catch below, which
                                        // classifies it as connectivity so the turn defers to the next
                                        // candidate instead of being finalized on the way out.
                                        //
                                        // Retain usage already reported by the provider before the client disconnected.
                                        await RecordPartialRoundUsageAsync(
                                                roundUpdates,
                                                streamAccountingLocal,
                                                lease.Provider.Name,
                                                targetModel,
                                                streamPurpose, roundUsageCommit)
                                            .ConfigureAwait(false);

                                        throw;
                                    }
                                    catch (Exception ex)
                                    {
                                        // The same spend rule for a round the provider ended: a timeout or a
                                        // dropped connection after usage arrived still cost what it reported.
                                        await RecordPartialRoundUsageAsync(
                                                roundUpdates,
                                                streamAccountingLocal,
                                                lease.Provider.Name,
                                                targetModel,
                                                streamPurpose, roundUsageCommit)
                                            .ConfigureAwait(false);

                                        streamingMoveNextFailure = ex;

                                        if (failureObservation is null)
                                        {
                                            logger.LogError(
                                                "Streaming read failed; exception type {ExceptionType}.",
                                                ex.GetType().FullName);
                                        }

                                        bool invocationFailure = failureObservation is null
                                            || failureObservation.OriginOf(ex) == NativeModelCallExecutor.FailureOrigin.ModelInvocation;

                                        if (invocationFailure && ex is ChatClientFactory.IncompleteProviderResponseException)
                                        {
                                            inferenceTypedError = new Error(
                                                ErrorCodes.Hub.IncompleteProviderResponse,
                                                "The provider stream ended before reporting completion. The response is incomplete; retry explicitly if needed.");

                                            inferenceError = inferenceTypedError.Value.Message;
                                        }
                                        else
                                        {
                                            inferenceError = invocationFailure ? BuildInferenceFailureMessage(lease, ex) : PublicInferenceFailureMessage;

                                            if (failureObservation is not null && inferenceTypedError is null)
                                                inferenceTypedError = ObservedCallFailure(inferenceError, invocationFailure);
                                        }

                                        // Only a genuine connectivity failure should trigger provider fallback.
                                        classification.IsConnectivityFailure = invocationFailure
                                            && roundProtection?.Revocation.IsCancellationRequested != true
                                            && IsConnectivityFailure(ex, callerToken);

                                        break;
                                    }

                                    if (!hasNext)
                                    {
                                        break;
                                    }

                                    ModelCallUpdate modelUpdate = streamEnumerator.Current;

                                    if (modelUpdate is ModelCallContextUpdate contextUpdate)
                                    {
                                        contextBreakdownsByCall[contextUpdate.ModelCallId] = contextUpdate.Breakdown;
                                        if (streaming)
                                        {
                                            yield return new IntelligenceEvent(
                                                IntelligenceEventType.Context,
                                                "Context token accounting",
                                                ContextBreakdown: contextUpdate.Breakdown);
                                        }

                                        continue;
                                    }

                                    if (streaming && modelUpdate is ModelCallProgressUpdate progressUpdate)
                                    {
                                        if (progressUpdate.Progress.Phase == ProviderCallPhase.Completed)
                                        {
                                            completedProviderCall = progressUpdate.Progress;

                                            metamagicAuthor = completedProviderCall.ModelCallId;
                                        }
                                        else
                                        {
                                            yield return new IntelligenceEvent(IntelligenceEventType.ProviderCall, string.Empty)
                                            {
                                                ProviderCall = progressUpdate.Progress,
                                            };
                                        }

                                        continue;
                                    }

                                    if (modelUpdate is ModelCallFailureUpdate failureUpdate)
                                    {
                                        if (failureUpdate.HasUncertainProviderEffect)
                                            streamAccountingLocal.RecordUncertainProviderEffect();

                                        if (TrySelectOrdinaryCacheFallback(failureUpdate.RetryDirective))
                                        {
                                            restartWithOrdinaryCache = true;

                                            break;
                                        }

                                        inferenceTypedError = failureUpdate.Error;
                                        inferenceError = failureUpdate.Error.Message;
                                        streamAccountingStatus = InferenceRunStatus.Failed;
                                        break;
                                    }

                                    if (ProviderAttemptCommitTracker.CommitsProviderAttempt(modelUpdate))
                                    {
                                        // Semantic updates precede their raw response update, so commitment always
                                        // happens before any client-visible Token (including buffered guardrails).
                                        classification.ProviderCommitted = true;
                                    }

                                    if (modelUpdate is ModelCallReasoningUpdate reasoningUpdate
                                        && (reasoningUpdate.VisibleText.Length > 0 || reasoningUpdate.HasProtectedData))
                                    {
                                        ephemeralReasoningSegments.Append(reasoningUpdate);

                                        if (streaming
                                            && TryProjectClientReasoning(
                                                reasoningUpdate.VisibleText,
                                                clientReasoningOutput,
                                                out ReasoningContentSegment? projectedReasoning))
                                        {
                                            if (bufferTokens)
                                            {
                                                bufferedOutputFrames.AppendReasoning(
                                                    reasoningUpdate.ModelCallId,
                                                    projectedReasoning);
                                            }
                                            else
                                            {
                                                yield return new IntelligenceEvent(
                                                    IntelligenceEventType.Reasoning,
                                                    projectedReasoning.Text,
                                                    Reasoning: projectedReasoning);
                                            }
                                        }
                                    }

                                    if (modelUpdate is ModelCallTextDelta textDelta)
                                    {
                                        _ = streamAccumulator.Append(textDelta.Text);

                                        if (bufferTokens)
                                        {
                                            bufferedOutputFrames.AppendToken(
                                                textDelta.ModelCallId,
                                                textDelta.Text);
                                        }
                                        else
                                        {
                                            yield return new IntelligenceEvent(
                                                IntelligenceEventType.Token,
                                                string.Empty,
                                                textDelta.Text);
                                        }

                                        continue;
                                    }

                                    if (modelUpdate is not ModelCallResponseUpdate responseUpdate)
                                    {
                                        continue;
                                    }

                                    ChatResponseUpdate update = responseUpdate.Update;

                                    roundUpdates.Add(update);

                                    workAttempt?.ObserveProvider();
                                }
                            }
                            finally
                            {
                                await streamEnumerator.DisposeAsync().ConfigureAwait(false);
                            }
                        }

                        if (restartWithOrdinaryCache)
                        {
                            continue;
                        }

                        if (inferenceError is not null)
                        {
                            // An explicit SupportsTools=false declaration is handled before tool discovery
                            // and before the first provider call. This compatibility restart is only for an
                            // undeclared model whose provider rejects the advertised tools at runtime.
                            bool providerRejectedTools = streamUsesTools
                                && (failureObservation is null
                                    || failureObservation.OriginOf(streamingMoveNextFailure) == NativeModelCallExecutor.FailureOrigin.ModelInvocation)
                                && streamingMoveNextFailure is { Message: var moveMsg }
                                && LooksLikeModelDoesNotSupportTools(moveMsg)
                                && !classification.ProviderCommitted
                                && (streaming ? streamAccumulator.Length == 0 : true);

                            bool requiredClientToolCall =
                                ClientToolCapabilityValidator.RequiresToolCall(request);

                            bool allowNoToolsRestart = providerRejectedTools
                                && !requiredClientToolCall
                                && memoryDelegation is null;

                            if (providerRejectedTools && memoryDelegation is not null)
                            {
                                Error unavailable = MemoryDelegationNativeCandidates.Unavailable();

                                inferenceTypedError = unavailable;

                                inferenceError = unavailable.Message;

                                classification.IsConnectivityFailure = false;
                            }
                            else if (providerRejectedTools && requiredClientToolCall)
                            {
                                Error modelUnsupportedError = ClientToolCapabilityValidator.CreateModelUnsupportedError(
                                    lease.ResolvedModel,
                                    lease.Provider.Name);

                                inferenceTypedError = modelUnsupportedError;

                                inferenceError = modelUnsupportedError.Message;

                                classification.IsConnectivityFailure = false;
                            }
                            else if (allowNoToolsRestart)
                            {
                                if (failureObservation is null)
                                {
                                    logger.LogInformation(
                                        "Model does not support tools; retrying without local tools (exception type {ExceptionType}).",
                                        streamingMoveNextFailure!.GetType().FullName);
                                }
                                else
                                {
                                    if (compatibilityAttempt?.TryReport() != false)
                                    {
                                        LogObservedModelFailure(LogLevel.Warning, lease, failureObservation, streamingMoveNextFailure,
                                            grimoireTurn.SessionId, streamAccountingLocal.RunId, restartingWithoutTools: true);
                                    }
                                }

                                InferenceNotice notice = new(InferenceNoticeCode.ToolCompatibilityRestart);

                                if (!operationalNotices.Any(static existing => existing.Code == InferenceNoticeCode.ToolCompatibilityRestart))
                                {
                                    operationalNotices.Add(notice);

                                    if (streaming)
                                    {
                                        yield return new IntelligenceEvent(IntelligenceEventType.Status, notice.Message);
                                    }
                                }

                                streamUsesTools = false;

                                streamToolCompatibilityRetry = true;

                                inferenceError = null;

                                streamingMoveNextFailure = null;

                                classification.IsConnectivityFailure = false;

                                streamOuterRestart = true;
                            }
                            else if (!streaming && streamingMoveNextFailure is not null)
                            {
                                if (failureObservation is null)
                                {
                                    logger.LogError(
                                        "Hub inference failed; exception type {ExceptionType}.",
                                        streamingMoveNextFailure.GetType().FullName);
                                }
                                else
                                {
                                    LogObservedModelFailure(
                                        ShouldDeferTurnToNextCandidate(seed, canFallBack, classification, streamAccumulator.Length) ? LogLevel.Warning : LogLevel.Error,
                                        lease, failureObservation, streamingMoveNextFailure,
                                        grimoireTurn.SessionId, streamAccountingLocal.RunId, restartingWithoutTools: false);
                                }

                                if (!ShouldDeferTurnToNextCandidate(
                                        seed,
                                        canFallBack,
                                        classification,
                                        streamAccumulator.Length))
                                {
                                    await grimoireTurnWriter
                                        .ResolveInterruptedAndMarkFinalizedAsync(
                                            grimoireTurn,
                                            null,
                                            CancellationToken.None,
                            interruptionOutcome: RecordTerminal(inferenceTypedError ?? new Error(ErrorCodes.Hub.Error, inferenceError)))
                                        .ConfigureAwait(false);
                                }

                                classification.BufferedTerminal = Result<PromptTurnResult>.Failure(
                                    inferenceTypedError ?? new Error(
                                        ErrorCodes.Hub.Error,
                                        inferenceError));
                            }
                            else if (failureObservation is not null)
                            {
                                LogObservedModelFailure(
                                        ShouldDeferTurnToNextCandidate(seed, canFallBack, classification, streamAccumulator.Length) ? LogLevel.Warning : LogLevel.Error,
                                        lease, failureObservation, streamingMoveNextFailure,
                                        grimoireTurn.SessionId, streamAccountingLocal.RunId, restartingWithoutTools: false);
                            }

                            break;
                        }

                        ChatResponse combinedRound = bufferedRoundResponse ?? roundUpdates.ToChatResponse();

                        strategyRecovery.CompleteProviderRound(chatMessages);

                        if (streaming)
                        {
                            ChatCompletionUsage? streamingUsage = MapUsageDetails(combinedRound.Usage);

                            await RecordProviderCallUsageAsync(
                                    streamAccountingLocal,
                                    streamingUsage,
                                    lease.Provider.Name,
                                    targetModel,
                                    streamPurpose,
                                    CancellationToken.None, roundUsageCommit)
                                .ConfigureAwait(false);

                            streamAccumulatedUsage = AccumulateUsage(streamAccumulatedUsage, streamingUsage);

                            if (completedProviderCall is not null)
                            {
                                yield return new IntelligenceEvent(IntelligenceEventType.ProviderCall, string.Empty)
                                {
                                    ProviderCall = completedProviderCall with
                                    {
                                        FinishReason = ReadReportedFinishReason(combinedRound.FinishReason),
                                        Usage = ReadReportedUsage(combinedRound.Usage),
                                    },
                                };
                            }
                        }

                        if (correctingSequence || (streamToolRoundCount == 0 && metamagic?.RequestedPair is not null))
                        {
                            correctingSequence = false;

                            providerChatOptions = metamagic?.DescribeToProvider(streamChatOptions) ?? streamChatOptions;
                        }

                        toolCalls = ToolExecutionPipeline.CollectActionableFunctionCalls(combinedRound);

                        Result toolCallAdmission = answerOnly && toolCalls.Count != 0
                            ? Result.Failure(new Error(ErrorCodes.Hub.ProviderToolCallInvalid,
                                "The requested prerequisite was not confirmed. Only a final answer is allowed.")
                            {
                                FailureEvidence = new(TurnFailurePhase.ToolPrecondition, TurnEffectState.NotDispatched,
                                    TurnRecoveryAction.InspectSession, 0),
                            })
                            : ToolExecutionPipeline.ValidateProviderToolCalls(toolCalls);

                        if (toolCallAdmission.IsFailure)
                        {
                            inferenceTypedError = toolCallAdmission.Error;

                            inferenceError = toolCallAdmission.Error.Message;

                            streamAccountingStatus = InferenceRunStatus.Failed;

                            break;
                        }

                        if (metamagic is not null) sequenceMetrics?.ObserveActor(toolCalls);

                        Result<MetamagicAttempt.Proposal?> proposal = metamagic is null
                            ? Result<MetamagicAttempt.Proposal?>.Success(null)
                            : metamagic.Decode(toolCalls, roundUpdates, streamToolRoundCount);

                        if (metamagic is not null && toolCalls.Count != 0)
                        {
                            sequenceMetrics?.ObserveProposal(metamagic.ProposalOutcome);

                            logger.LogInformation("Metamagic proposal {Attempt} {Round} {Outcome}",
                                workAttempt!.Id, streamToolRoundCount, metamagic.ProposalOutcome);
                        }

                        if (metamagic?.IsUnplannedCall(toolCalls, roundUpdates) == true)
                        {
                            unplannedSequenceRead = metamagic.UsesSequence;

                            if (sequenceMetrics is not null) sequenceMetrics.NoPlan++;

                            RecordDecision(MetamagicDisposition.NoAuthoredPlan);
                        }

                        if (metamagic?.IsSearch == true && toolCalls.Count != 0)
                            logger.LogInformation("Metamagic input {Attempt} {Round} {Outcome}",
                                workAttempt!.Id, streamToolRoundCount, metamagic.InputOutcome);

                        if (proposal.IsFailure)
                        {
                            if (streamAccumulator.Length == 0 && string.IsNullOrEmpty(combinedRound.Text)
                                && metamagic?.TryCorrectSequence(proposal.Error) == true)
                            {
                                inferenceToken.ThrowIfCancellationRequested();

                                correctingSequence = true;

                                if (sequenceMetrics is not null) sequenceMetrics.Corrections++;

                                logger.LogInformation("Metamagic correction {Attempt} {Round} invalidSequence",
                                    workAttempt!.Id, streamToolRoundCount);

                                continue;
                            }

                            inferenceTypedError = proposal.Error;

                            inferenceError = proposal.Error.Message;

                            streamAccountingStatus = InferenceRunStatus.Failed;

                            break;
                        }

                        deferredAction = proposal.Value;

                        rawRoundReasoning = CollectRawReasoningContent(combinedRound);

                        roundText = combinedRound.Text;

                        bool roundHasText = streamAccumulator.Length > 0 || !string.IsNullOrEmpty(combinedRound.Text);

                        if (ProviderAttemptCommitTracker.CommitsOnCompleteToolProposal(toolCalls.Count > 0))
                        {
                            // Commit before ToolCall yield / authorize.
                            classification.ProviderCommitted = true;
                        }
                        else if (ProviderAttemptCommitTracker.CommitsOnEmptySuccessfulRound(roundHasText, hasToolCalls: false))
                        {
                            classification.ProviderCommitted = true;
                        }

                        if (toolCalls.Count == 0)
                        {
                            streamFinishReason = MapChatFinishReasonToOpenAi(combinedRound.FinishReason);

                            streamFinalUsage = combinedRound.Usage;

                            break;
                        }

                        if (request.ForwardClientTools)
                        {
                            int forwardToolCallIndex = 0;

                            foreach (FunctionCallContent fcc in toolCalls)
                            {
                                string argsSnapshot = ToolExecutionPipeline.SerializeToolArgumentsForGrimoire(fcc);

                                string toolCallData = ToolExecutionPipeline.FormatToolCallEventData(fcc, argsSnapshot);

                                string callId = toolExecutionPipeline.ResolveCallId(fcc);

                                (observedToolCalls ??= []).Add(new PromptToolCall(callId, fcc.Name ?? string.Empty, argsSnapshot));

                                if (streaming)
                                {
                                    yield return new IntelligenceEvent(
                                        IntelligenceEventType.ToolCall,
                                        fcc.Name ?? string.Empty,
                                        toolCallData,
                                        null,
                                        new IntelligenceToolCallEvent(callId, fcc.Name ?? string.Empty, argsSnapshot, forwardToolCallIndex, PreserveProviderCallId: true));
                                }

                                forwardToolCallIndex++;
                            }

                            streamFinishReason = "tool_calls";

                            break;
                        }
                    }

                    // A cold Ollama model can become resident during the first provider response.
                    // Refresh the estimate before budgeting the returned tool evidence.
                    await lease.RefreshOllamaTokenizerAsync(inferenceToken).ConfigureAwait(false);

                    int firstToolExchangeMessage = chatMessages.Count;

                    List<ToolLoopProgressEntry> toolLoopProgressEntries = new(
                        toolCalls.Count);

                    List<TurnFailureEvidence>? roundFailures = null;

                    Dictionary<string, bool>? readableCheckOutputs = null;

                    int externalOperationErrors = 0;

                    bool roundCompletedSuccessfully = true;

                    bool terminalReadFailure = false;

                    ToolExecutionPipeline.ConfirmedNativeRead? confirmedRead = null;

                    NativeCheckEvidence? confirmedCheck = null;

                    if (sequenceMetrics is not null && metamagic is not null && toolCalls.Count > 1)
                        sequenceMetrics.Batches++;

                    streamToolRoundCount++;

                    streamTurnAmbients.SetProviderRound(streamToolRoundCount - hostToolRoundCount);

                    int toolCallIndex = 0;

                    // Published to each tool call by streamTurnAmbients.Apply(), not here: a write here
                    // would not survive this round's first ToolCall frame.
                    streamTurnAmbients.SessionId = grimoireTurn.SessionId ?? request.SessionId;

                    try
                    {
                        List<AIContent>? streamPendingAttachmentExtras = null;

                        foreach (FunctionCallContent fcc in toolCalls)
                        {
                            FunctionCallContent invokeFcc = fcc;

                            IHumanPromptReservation? askHumanReservation = null;

                            Task<ToolExecutionPipeline.ProcessedToolCall>? processTask = null;

                            // Set once the happy path has recorded this call (or its receipt already
                            // did), so the finally records a returned tool only when that never happened.
                            bool toolInteractionRecorded = false;

                            try
                            {
                                bool asksHuman = IsAskHumanTool(fcc);

                                // A returned no-channel proposal can still record its synthetic denial.
                                if (!asksHuman || humanInteractionAvailable) inferenceToken.ThrowIfCancellationRequested();

                                if (asksHuman)
                                {
                                    if (!humanInteractionAvailable)
                                    {
                                        if (!inferenceToken.IsCancellationRequested
                                            && CanSaveRecovery()
                                            && streamTurnContext.InferenceTools.OfType<AIFunction>().Any(static tool => tool.Name == "ask_human")
                                            && TryGetRecoveryQuestion(fcc) is { } bufferedQuestion)
                                        {
                                            var progress = await ReadSessionRecoveryProgressAsync(grimoireTurn.ClaimLease!).ConfigureAwait(false);

                                            if (!inferenceToken.IsCancellationRequested)
                                            {
                                                Result<SessionRecoveryCheckpoint> saved = progress.IsFailure ? progress.Error
                                                    : await SaveSessionRecoveryAsync(recoveryStore!, grimoireTurn.ClaimLease!, lease,
                                                        invocationContext, recoveryWorkspace, SessionRecoveryKind.AwaitingInput,
                                                        fcc, bufferedQuestion, streamToolRoundCount - 1, toolCallIndex, progress.Value.OutstandingInvocationId,
                                                        progress.Value.LastVerifiedInvocationId).ConfigureAwait(false);

                                                Error paused = saved.IsSuccess
                                                    ? new Error(ErrorCodes.Hub.SessionRecoveryInputRequired, "This Session needs your input before it can continue.")
                                                    {
                                                        FailureEvidence = new(TurnFailurePhase.ToolExecution, TurnEffectState.NotDispatched,
                                                            TurnRecoveryAction.ProvideInput, toolCallIndex, streamToolRoundCount - 1, "ask_human")
                                                        { RecoveryCheckpoint = saved.Value },
                                                    }
                                                    : saved.Error;

                                                classification.BufferedTerminal = Result<PromptTurnResult>.Failure(paused);

                                                await grimoireTurnWriter.ResolveInterruptedAndMarkFinalizedAsync(grimoireTurn,
                                                    streamAccumulator.Length > 0 ? streamAccumulator.ToString() : null, CancellationToken.None,
                                                    interruptionOutcome: RecordTerminal(paused)).ConfigureAwait(false);

                                                yield return await FailureFrameAsync(paused);

                                                yield break;
                                            }
                                        }

                                        ToolExecutionPipeline.ProcessedToolCall denied = CreateSyntheticAskHumanDenial(
                                            fcc,
                                            AskHumanUnavailableMessage);

                                        toolLoopProgressEntries.Add(
                                            toolLoopProgressDetector.CreateEntry(
                                                denied.ToolName,
                                                denied.ArgsSnapshot,
                                                denied.ResultText,
                                                covenantScope?.Protection is not null));

                                        if (!streaming)
                                        {
                                            (observedToolCalls ??= []).Add(new PromptToolCall(denied.CallId, denied.ToolName, denied.ArgsSnapshot));

                                            auditContext?.ToolNames.Add(denied.ToolName);

                                            auditContext?.ToolArgumentsJson.Add(covenantScope?.Protection is null ? denied.ArgsSnapshot : string.Empty);

                                            ToolExecutionPipeline.AppendToolExchangeToMessages(
                                                chatMessages,
                                                fcc,
                                                denied.CallId,
                                                denied.ResultText,
                                                toolCallIndex == 0 ? rawRoundReasoning : null,
                                                toolCallIndex == 0 ? roundText : null);

                                            // The model has been told it was denied; recording that
                                            // is bookkeeping and outlives the caller's token.
                                            await PersistToolInteractionAsync(covenantScope, grimoireTurn,
                                                denied.ToolName,
                                                denied.ArgsSnapshot,
                                                denied.ResultText,
                                                targetModel,
                                                CancellationToken.None)
                                                .ConfigureAwait(false);
                                        }
                                        else
                                        {
                                            await foreach (IntelligenceEvent denialEvent in EmitSyntheticAskHumanDenialAsync(
                                                               fcc,
                                                               AskHumanUnavailableMessage,
                                                               toolCallIndex,
                                                               chatMessages,
                                                               grimoireTurn,
                                                               targetModel,
                                                               auditContext,
                                                               toolCallIndex == 0 ? rawRoundReasoning : null,
                                                               toolCallIndex == 0 ? roundText : null,
                                                               inferenceToken,
                                                               covenantScope)
                                                               .ConfigureAwait(false))
                                            {
                                                yield return denialEvent;
                                            }
                                        }

                                        inferenceToken.ThrowIfCancellationRequested();

                                        toolCallIndex++;

                                        continue;
                                    }

                                    askHumanReservation = await humanPromptRegistry
                                        .CreateReservationAsync(inferenceToken)
                                        .ConfigureAwait(false);

                                    invokeFcc = PrepareAskHumanFunctionCall(fcc, askHumanReservation.PromptId);

                                    if (CanSaveRecovery()
                                        && streamTurnContext.InferenceTools.OfType<AIFunction>().Any(static tool => tool.Name == "ask_human")
                                        && TryGetRecoveryQuestion(fcc) is { } question)
                                        liveRecoveryQuestion = (fcc, question, streamToolRoundCount - 1, toolCallIndex);
                                }

                                string argsSnapshot = ToolExecutionPipeline.SerializeToolArgumentsForGrimoire(invokeFcc);

                                string toolCallData = ToolExecutionPipeline.FormatToolCallEventData(invokeFcc, argsSnapshot);

                                string callId = toolExecutionPipeline.ResolveCallId(invokeFcc);

                                yield return new IntelligenceEvent(
                                    IntelligenceEventType.ToolCall,
                                    invokeFcc.Name ?? string.Empty,
                                    toolCallData,
                                    null,
                                    new IntelligenceToolCallEvent(callId, invokeFcc.Name ?? string.Empty, argsSnapshot, toolCallIndex));

                                Channel<IntelligenceEvent> liveWards = Channel.CreateUnbounded<IntelligenceEvent>();

                                async Task<ToolExecutionPipeline.ProcessedToolCall> ProcessWithLiveWardsAsync()
                                {
                                    // V-2: (re-)established here, not at the top of the attempt. This
                                    // local function is a plain, non-yielding async method invoked
                                    // (via the call below) with zero intervening yield returns since
                                    // this tool call's own ToolCall frame — so, unlike a set made
                                    // earlier in the enclosing async-iterator method, this one is
                                    // still active by the time control reaches ProcessSingleToolCallAsync
                                    // and, through it, the tool's own body: a plain method call and a
                                    // regular `await` both preserve AsyncLocal state; only a `yield
                                    // return` discards it. Re-set on every tool call (not once for the
                                    // whole attempt) because each preceding ToolCall/ToolResult/ward
                                    // frame's own yield return already discarded whatever the previous
                                    // call established.
                                    //
                                    // R-008: the whole per-turn set, not only the emitter — session id,
                                    // ledger and provider round, inject-once tracker, attachment promotion
                                    // state, accounting and its writer, and Covenant staging — applied
                                    // together because they bound each other.
                                    streamTurnAmbients.Apply();

                                    streamTurnContext.ReadObservation = hostAction?.Decision is MetamagicAttempt.ReadDecision read
                                        ? new NativeReadFileObservation(read.Input, hostAction.Prerequisite!)
                                        {
                                            AllowTerminalEof = hostAction.TerminalSequenceRead,
                                            CheckAuthority = metamagic!.CheckAuthority,
                                            Ancestors = hostAction.Ancestors,
                                        }
                                        : deferredAction is MetamagicAttempt.ReadDecision or MetamagicAttempt.AuthoredPlan
                                            || (invokeFcc.Name == "read_file"
                                                && (unplannedSequenceRead || metamagic?.History is not null
                                                    || (streamToolRoundCount == 1 && metamagic?.RequiresPrerequisite == true)))
                                            ? new NativeReadFileObservation() : null;

                                    streamTurnContext.CheckObservation = metamagic?.Observe(invokeFcc, deferredAction, hostAction);

                                    try
                                    {
                                        return await toolExecutionPipeline
                                            .ProcessSingleToolCallAsync(
                                                invokeFcc,
                                                request,
                                                streamChatOptions,
                                                streamActiveSpell,
                                                grimoireTurn.SessionId?.ToString(),
                                                streamTurnContext,
                                                suppressInvocationFailures: suppressInvocationFailures,
                                                inferenceToken,
                                                liveWardEmit: streaming
                                                    ? async (wardEvent, ct) =>
                                                    {
                                                        await liveWards.Writer.WriteAsync(wardEvent, ct).ConfigureAwait(false);
                                                    }
                                        : null,
                                                observer: streaming
                                                    ? async toolEvent =>
                                                    {
                                                        // Request-before-wait: surface human-input prompts on the
                                                        // live channel while ask_human is still blocked (ADR 0004).
                                                        if (toolEvent is ToolHumanInputRequestedEvent human)
                                                        {
                                                            await liveWards.Writer
                                                                .WriteAsync(
                                                                    new IntelligenceEvent(
                                                                        IntelligenceEventType.Status,
                                                                        human.Prompt,
                                                                        human.CallId),
                                                                    inferenceToken)
                                                                .ConfigureAwait(false);
                                                        }
                                                    }
                                        : null,
                                                argumentsSnapshot: argsSnapshot,
                                                toolRoundOrdinal: streamToolRoundCount - 1,
                                                callOrdinal: toolCallIndex)
                                            .ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        if (sequenceMetrics is not null && hostAction is not null
                                            && streamTurnContext.ReadObservation?.Dispatched == true)
                                            sequenceMetrics.Dispatched++;

                                        streamTurnContext.ReadObservation = null;

                                        streamTurnContext.CheckObservation = null;

                                        liveWards.Writer.TryComplete();
                                    }
                                }

                                if (covenantScope?.DerivedSensitivity is { } inheritedSensitivity)
                                    memoryDelegation?.RecordDerived(inheritedSensitivity);

                                streamTurnContext.ProtectedContent = covenantScope?.Protection is not null
                                    || covenantScope?.DerivedSensitivity?.Level is ContentSensitivity.CovenantDerived;

                                using InferenceWorkAttempt.ToolEffect? steeringEffect = asksHuman ? null : workAttempt?.BeginToolEffect();

                                processTask = ProcessWithLiveWardsAsync();

                                // Pump wards and elicitation/HITL frames concurrently while the tool runs.
                                // Elicitation emits ask_human-shaped ToolCall frames on the per-turn channel
                                // and blocks until the operator answers — those frames must reach the client
                                // before AwaitReservedAsync can complete.
                                if (streaming)
                                {
                                    await foreach (IntelligenceEvent liveEvent in PumpWardAndHumanEventsAsync(
                                                       liveWards.Reader,
                                                       liveHumanPromptChannel?.Reader,
                                                       processTask,
                                                       inferenceToken)
                                                       .ConfigureAwait(false))
                                    {
                                        yield return liveEvent;
                                    }
                                }

                                ToolExecutionPipeline.ProcessedToolCall processed = await processTask.ConfigureAwait(false);

                                onlyLocalReads &= processed.ConfirmedReadFile;

                                if (metamagic is not null && processed.Denied)
                                    RecordDecision(MetamagicDisposition.DeniedOperation);

                                confirmedRead = processed.NativeRead;

                                confirmedCheck = processed.NativeCheck;

                                if (confirmedCheck is { } check)
                                {
                                    logger.LogInformation(
                                        "Metamagic check {Profile} receipt {Receipt} run {Run} sdk {Sdk} snapshot {Snapshot} status {Status} exit {Exit} tests {Total} passed {Passed} failed {Failed} skipped {Skipped} identity {Identity} configuration {Configuration} complete {Complete}",
                                        check.Profile, check.Receipt, check.Run, check.Binding.Sdk.Version, check.Binding.Snapshot,
                                        check.Status, check.Exit, check.Total, check.Passed, check.Failed, check.Skipped, check.Identity, check.Configuration, check.CompleteOutput);
                                }

                                if (askHumanReservation is not null) liveRecoveryQuestion = null;

                                if (processed.Sensitivity is { } toolSensitivity)
                                {
                                    covenantScope?.RecordDerived(toolSensitivity);

                                    memoryDelegation?.RecordDerived(toolSensitivity);
                                }

                                TurnFailureEvidence? toolFailure = processed.FailureEvidence is { } evidence
                                    ? evidence with { ToolName = processed.ToolName, ToolRound = streamToolRoundCount - 1, ToolIndex = toolCallIndex }
                                    : TurnFailureEvidence.FromToolOutcome(processed.ToolOutcome, processed.ToolName, streamToolRoundCount - 1, toolCallIndex);

                                if (toolFailure is not null) (roundFailures ??= []).Add(toolFailure);

                                terminalReadFailure = hostAction is null && toolCalls.Count == 1
                                    && metamagic?.ShouldStopAfterMissing(processed, toolFailure) == true;

                                roundCompletedSuccessfully &= !processed.Failed && !processed.Denied && toolFailure is null;

                                if (processed.ToolOutcome?.Code == ToolOutcomeCode.ExternalToolError) externalOperationErrors++;

                                if (processed.CanReadWorkspaceCheckOutput && toolFailure?.Output is { } checkOutput)
                                {
                                    (readableCheckOutputs ??= new(StringComparer.Ordinal))[checkOutput.Handle] = processed.ModelResultText is not null;
                                }

                                toolLoopProgressEntries.Add(
                                    toolLoopProgressDetector.CreateEntry(
                                        processed.ToolName,
                                        processed.ArgsSnapshot,
                                        processed.ResultText,
                                        covenantScope?.Protection is not null,
                                        toolFailure,
                                        processed.CommittedWorkspaceMutations,
                                        processed.CompletedWorkspaceCheckPassed,
                                        completedObservation: covenantScope?.DerivedSensitivity?.Level is not ContentSensitivity.CovenantDerived
                                            && (processed.CompletedWorkspaceCheckPassed.HasValue || processed.CompletedReadOnlyMcpCall)));

                                (observedToolCalls ??= []).Add(new PromptToolCall(processed.CallId, processed.ToolName, processed.ArgsSnapshot));

                                auditContext?.ToolNames.Add(processed.ToolName);

                                auditContext?.ToolArgumentsJson.Add(covenantScope?.Protection is null
                                    && !string.Equals(processed.ToolName, ArcanumBuiltInToolNames.RecallMemory, StringComparison.OrdinalIgnoreCase)
                                        ? processed.ArgsSnapshot : string.Empty);

                                ToolExecutionPipeline.AppendToolExchangeToMessages(
                                    chatMessages,
                                    invokeFcc,
                                    processed.CallId,
                                    processed.ModelResultText ?? processed.ResultText,
                                    toolCallIndex == 0 ? rawRoundReasoning : null,
                                    toolCallIndex == 0 ? roundText : null);

                                if (confirmedRead is { Evidence.VerifiedLastLine: null } && roundCompletedSuccessfully)
                                    metamagic?.History?.Observe(confirmedRead, chatMessages[^1]);

                                if (CanDiscloseWorkspaceMutations())
                                    toolLoopProgressDetector.WorkspaceMutations.Associate(chatMessages[^1], processed.CommittedWorkspaceMutations);

                                if (processed.AdditionalContextContents is { Count: > 0 } extras)
                                {
                                    // Defer User extras until every tool result in this round is appended
                                    // so providers never see User interleaved mid-tool-transcript.
                                    streamPendingAttachmentExtras ??= [];

                                    streamPendingAttachmentExtras.AddRange(extras);
                                }

                                toolInteractionRecorded = true;

                                if (!processed.ReceiptHandled)
                                {
                                    // The tool has returned, so its effect has happened: recording it
                                    // runs on CancellationToken.None, or a client that disconnects now
                                    // leaves an effect with no durable record of the call behind it.
                                    await PersistToolInteractionAsync(covenantScope, grimoireTurn,
                                        processed.ToolName,
                                        processed.ArgsSnapshot,
                                        processed.ResultText,
                                        targetModel,
                                        CancellationToken.None,
                                        processed.ProtectedInvocationCompletion)
                                        .ConfigureAwait(false);
                                }

                                toolInteractionRecorded = true;

                                if (toolFailure?.Effect is not TurnEffectState.Unknown) steeringEffect?.MarkSettled();

                                foreach (IntelligenceEvent wardEvent in processed.WardEvents)
                                {
                                    yield return wardEvent;
                                }

                                if (processed.Failed && processed.ToolOutcome is null)
                                {
                                    yield return new IntelligenceEvent(
                                        IntelligenceEventType.ToolError,
                                        processed.ToolName,
                                        "Tool invocation failed and was tolerated; a synthetic error result was returned to the model.",
                                        null,
                                        new IntelligenceToolCallEvent(processed.CallId, processed.ToolName, processed.ArgsSnapshot, toolCallIndex));
                                }

                                yield return new IntelligenceEvent(
                                    IntelligenceEventType.ToolResult,
                                    processed.ToolName,
                                    processed.ResultText,
                                    null,
                                    new IntelligenceToolCallEvent(processed.CallId, processed.ToolName, processed.ArgsSnapshot, toolCallIndex),
                                    ToolDenied: processed.Denied)
                                {
                                    ToolOutcome = processed.ToolOutcome,
                                    FailureEvidence = toolFailure,
                                };

                                if (processed.AttachmentRefresh is { } refreshDetail)
                                {
                                    yield return new IntelligenceEvent(
                                        IntelligenceEventType.AttachmentRefreshed,
                                        "Session attachment source refreshed",
                                        AttachmentRefresh: refreshDetail);
                                }

                                toolCallIndex++;

                                if (toolFailure is { Effect: TurnEffectState.Unknown, NextAction: TurnRecoveryAction.ReconcileTool })
                                    break;
                            }
                            finally
                            {
                                if (askHumanReservation is not null)
                                {
                                    await askHumanReservation.DisposeAsync().ConfigureAwait(false);
                                }

                                if (processTask is { IsCompleted: false } pendingToolTask)
                                {
                                    bool ownsWorkspaceCheck = streamTurnContext.WorkspaceWrite is not null
                                        && WorkspaceMutationFence.IsInstalled
                                        && invokeFcc.Name == ToolRiskClassifier.WorkspaceCheckToolName;

                                    await WaitForAbandonedToolAsync(
                                            pendingToolTask,
                                            ownsWorkspaceCheck
                                                ? ToolExecutionPipeline.ResolveRegisteredFunction(streamChatOptions, invokeFcc.Name)
                                                : null,
                                            ownsWorkspaceCheck,
                                            TimeProvider.System)
                                        .ConfigureAwait(false);

                                    if (!pendingToolTask.IsCompleted)
                                    {
                                        workAttempt?.Work.MarkToolCleanupUnconfirmed();
                                    }
                                }

                                if (!toolInteractionRecorded
                                    && processTask is { IsCompletedSuccessfully: true } finishedToolTask)
                                {
                                    // The turn unwound before recording a call whose tool did return —
                                    // the caller cancelled while it ran and it finished inside the grace,
                                    // or it finished just as the pump gave up. Its effect has happened
                                    // either way, so the call is recorded as the happy path would have,
                                    // and nothing here may replace the exception unwinding this finally.
                                    ToolExecutionPipeline.ProcessedToolCall late = finishedToolTask.Result;

                                    if (askHumanReservation is not null && !late.Failed && !late.Denied) liveRecoveryQuestion = null;

                                    if (late.Sensitivity is { } lateSensitivity) covenantScope?.RecordDerived(lateSensitivity);

                                    if (!late.ReceiptHandled)
                                    {
                                        try
                                        {
                                            await PersistToolInteractionAsync(covenantScope, grimoireTurn,
                                                late.ToolName,
                                                late.ArgsSnapshot,
                                                late.ResultText,
                                                targetModel,
                                                CancellationToken.None,
                                                late.ProtectedInvocationCompletion)
                                                .ConfigureAwait(false);
                                        }
                                        catch (Exception ex)
                                        {
                                            logger.LogWarning(
                                                "A tool call that returned after its turn was abandoned could not be recorded; exception type {ExceptionType}.",
                                                ex.GetType().FullName);
                                        }
                                    }
                                }
                            }
                        }

                        if (streamPendingAttachmentExtras is { Count: > 0 })
                        {
                            // Prefer a User message so vision providers receive DataContent on the next round
                            // (Tool-role messages are a poor carrier for multimodal payload).
                            chatMessages.Add(new MeAiChatMessage(ChatRole.User, streamPendingAttachmentExtras));
                        }
                    }
                    finally
                    {
                        // The session binding is a tool-loop ambient only.
                        streamTurnAmbients.SessionId = null;
                    }

                    bool repeatedRound = toolLoopProgressDetector.ObserveCompletedRound(
                        toolLoopProgressEntries,
                        chatMessages.GetRange(firstToolExchangeMessage, chatMessages.Count - firstToolExchangeMessage));

                    if (ToolStrategyRecovery.ReconciliationDependency(roundFailures) is { } dependency)
                    {
                        inferenceTypedError = dependency;

                        inferenceError = dependency.Message;

                        streamAccountingStatus = InferenceRunStatus.Failed;

                        break;
                    }

                    if (streamToolRoundCount == 1 && metamagic?.RequiresPrerequisite == true)
                        answerOnly = !roundCompletedSuccessfully || !metamagic.ConfirmedPrerequisite(confirmedRead);

                    bool offeredGuidance = strategyRecovery.Offer(
                        chatMessages,
                        firstToolExchangeMessage,
                        streamChatOptions,
                        toolLoopProgressDetector,
                        toolLoopProgressEntries,
                        roundFailures,
                        readableCheckOutputs,
                        externalOperationErrors == toolCalls.Count,
                        roundCompletedSuccessfully,
                        repeatedRound,
                        covenantScope?.Protection is not null || covenantScope?.DerivedSensitivity?.Level is ContentSensitivity.CovenantDerived,
                        terminalReadFailure);

                    if (hostAction is not null)
                    {
                        if ((confirmedRead?.ReceiptId ?? confirmedCheck?.Receipt) is { } successor)
                        {
                            continuation?.Confirm(logger, successor);

                            if (sequenceMetrics is not null && confirmedRead is not null)
                            {
                                if (confirmedRead.Evidence.VerifiedLastLine.HasValue) sequenceMetrics.Eof++;
                                else sequenceMetrics.Exact++;
                            }

                            RecordDecision(MetamagicDisposition.ExecutedCallback);
                        }
                        else
                            continuation?.Retire(logger, "unconfirmed");

                        if (metamagic?.IsSearch == true)
                            logger.LogInformation("Metamagic dispatch {Attempt} {Round} {Outcome}",
                                workAttempt!.Id, hostAction.Decision.Round, confirmedRead is not null ? "confirmed" : "retired");
                    }

                    if (repeatedRound && !offeredGuidance)
                    {
                        TurnFailureEvidence? blocking = roundFailures?.FirstOrDefault(static fact =>
                            fact.NextAction is TurnRecoveryAction.UseAuthorizedScope or TurnRecoveryAction.InspectSession);

                        string nextStep = blocking?.NextAction switch
                        {
                            TurnRecoveryAction.UseAuthorizedScope => "Continuing requires an authorized scope for the next observation.",
                            TurnRecoveryAction.InspectSession => "Inspect the current Session and its tool evidence before continuing.",
                            _ when strategyRecovery.OfferedAlternative => "Continuing requires fresh workspace evidence or updated guidance in this Session.",
                            _ => "Narrow or change the request, or inspect the tool output before retrying.",
                        };
                        string explanation = "Tool execution stopped because the latest call/result round repeated a recent round and produced no new evidence.";
                        Error noProgressError;

                        if (covenantScope?.Protection is null)
                        {
                            string toolNames = DescribeRepeatedTools(toolLoopProgressEntries, streamChatOptions);
                            noProgressError = new(ErrorCodes.Hub.NoProgressDetected,
                                $"{explanation} Tools: {toolNames}; calls: {toolLoopProgressEntries.Count}. {nextStep}")
                            { FailureEvidence = blocking ?? roundFailures?.FirstOrDefault() };
                            logger.LogWarning(
                                "Tool loop stopped for no progress; tools {ToolNames}; calls {ToolCallCount}; session {SessionId}; recurring round signature {ProgressSignature}. Narrow the request or inspect the tool output before retrying.",
                                toolNames, toolLoopProgressEntries.Count, grimoireTurn.SessionId ?? request.SessionId,
                                toolLoopProgressDetector.RepeatedSignature);
                        }
                        else
                        {
                            noProgressError = new(ErrorCodes.Hub.NoProgressDetected, $"{explanation} {nextStep}");
                            logger.LogWarning("Protected tool loop stopped for no progress. Narrow the request or inspect the tool output before retrying.");
                        }

                        inferenceTypedError = noProgressError;

                        inferenceError = noProgressError.Message;

                        streamAccountingStatus = InferenceRunStatus.Failed;

                        break;
                    }

                    if (metamagic is not null)
                    {
                        int round = streamToolRoundCount - 1;

                        bool mayReuse = !repeatedRound && !offeredGuidance && roundCompletedSuccessfully
                            && workAttempt is { WasSteered: false };

                        bool unprotected = !streamTurnContext.ProtectedContent
                            && covenantScope?.Protection is null && covenantScope?.DerivedSensitivity is null;

                        var page = mayReuse && unprotected && unplannedSequenceRead ? confirmedRead?.Evidence : null;

                        MetamagicReadPair? paging = metamagic.ObservePaging(unplannedSequenceRead, page);

                        bool readDiscovery = paging is not null
                            || (!readHintOffered && page is not null && page.EndLine > page.StartLine);

                        if (mayReuse && (readDiscovery || metamagic.IsSequenceDiscovery(streamChatOptions, toolCalls)))
                        {
                            MetamagicReadPair[] pairs = paging is not null ? [paging] : [];

                            if (unprotected && toolCalls[^1].Name == "search_workspace")
                                pairs = MetamagicAttempt.SearchPairs(chatMessages[^1]);

                            var named = MetamagicReadPair.Named(pairs, request.Prompt);

                            var candidate = named ?? pairs.FirstOrDefault();

                            if (sequenceMetrics is not null) sequenceMetrics.Opportunities += pairs.Length;

                            if (pairs.Length == 2 && named is null && metamagic.RanksDiscovery)
                            {
                                var budget = workAttempt!.Work.Metamagic!;

                                MetamagicSelectorResult? ranking = null;

                                try
                                {
                                    candidate = await metamagic.RankDiscoveryAsync(pairs,
                                        (first, second, token) => MetamagicSelector.SelectAsync(ModelCallExecutor,
                                            chatClientFactory, settings.Value, lease, first, second,
                                            budget.DisplacedTokens, budget.FallbackTokens, token,
                                            discoveryHits: (pairs[0].Hits, pairs[1].Hits)),
                                        result => ranking = result, inferenceToken).ConfigureAwait(false);
                                }
                                finally
                                {
                                    if (sequenceMetrics is not null) sequenceMetrics.Selections += ranking?.Sends ?? 0;

                                    if (ranking is not null && await RecordSelectionAsync(ranking, workAttempt.Id,
                                        round, streamAccountingLocal, lease.Provider.Name).ConfigureAwait(false) is { } charged)
                                        streamAccumulatedUsage = AccumulateUsage(streamAccumulatedUsage, charged);
                                }
                            }

                            discovery = (toolCalls[^1].CallId, chatMessages[^1], readDiscovery, candidate);
                        }

                        // The generic advice is shown once. A new paging pattern can yield one concrete pair.
                        readHintOffered = unplannedSequenceRead && (readHintOffered || discovery is { IsRead: true });

                        if (metamagic.SupportsSelection)
                        {
                            var selection = workAttempt!.Work.Metamagic!;

                            MetamagicSelectorResult? measurement = null;

                            try
                            {
                                scheduledAction = await metamagic.SettleSelectionAsync(round, confirmedRead, mayReuse,
                                    (first, second, token) => MetamagicSelector.SelectAsync(ModelCallExecutor,
                                        chatClientFactory, settings.Value, lease, first, second,
                                        selection.DisplacedTokens, selection.FallbackTokens, token),
                                    result => measurement = result, inferenceToken,
                                    () => logger.LogInformation("Metamagic boundary {Attempt} {Round} {Work} {Revision} {Author}",
                                        workAttempt.Id, round, workAttempt.Work.Id, metamagic.Revision, metamagicAuthor))
                                    .ConfigureAwait(false);
                            }
                            finally
                            {
                                if (measurement is not null && await RecordSelectionAsync(measurement, workAttempt.Id,
                                    round, streamAccountingLocal, lease.Provider.Name).ConfigureAwait(false) is { } charged)
                                    streamAccumulatedUsage = AccumulateUsage(streamAccumulatedUsage, charged);
                            }
                        }
                        else
                        {
                            scheduledAction = metamagic.Settle(round, confirmedRead, mayReuse, confirmedCheck);
                        }

                        if (sequenceMetrics is not null && metamagic.GuardMissed) sequenceMetrics.GuardMisses++;

                        metamagicMiss = metamagic.PlanOutcome
                            ?? (deferredAction is not null && scheduledAction is null ? "guardMiss" : null);

                        logger.LogInformation("Metamagic settlement {Attempt} {Round} {Eligible} {Outcome}",
                            workAttempt!.Id, round, metamagic.EligibleCount ?? -1,
                            scheduledAction is not null ? "reserved" : metamagicMiss ?? metamagic.FallbackReason);

                        if (metamagic.IsSearch)
                            logger.LogInformation("Metamagic guard {Attempt} {Round} {Outcome}", workAttempt!.Id, round,
                                scheduledAction is not null ? "passed" : metamagic.GuardMissed ? "missed" : "notRequested");
                    }
                }

                if (streamOuterRestart)
                {
                    continue;
                }

                break;
            }

            if (inferenceError is not null)
            {
                Error terminalInferenceError = inferenceTypedError ?? new Error(ErrorCodes.Hub.Error, inferenceError);

                if (CanSaveRecovery()
                    && terminalInferenceError.Code is ErrorCodes.Hub.ToolReconciliationRequired or ErrorCodes.Hub.NoProgressDetected)
                {
                    TurnFailureEvidence failureEvidence = terminalInferenceError.FailureEvidence
                        ?? new(TurnFailurePhase.ToolExecution, TurnEffectState.Unknown, TurnRecoveryAction.InspectSession);

                    var recovery = await ReadSessionRecoveryProgressAsync(grimoireTurn.ClaimLease!).ConfigureAwait(false);

                    if (recovery.IsSuccess)
                    {
                        Guid? pending = recovery.Value.OutstandingInvocationId ?? failureEvidence.InvocationId;

                        if (terminalInferenceError.Code != ErrorCodes.Hub.ToolReconciliationRequired || pending is not null)
                        {
                            var saved = await SaveSessionRecoveryAsync(recoveryStore!, grimoireTurn.ClaimLease!, lease,
                                invocationContext, recoveryWorkspace,
                                pending is null ? SessionRecoveryKind.Interrupted : SessionRecoveryKind.ReconciliationRequired,
                                null, null, 0, 0, pending, recovery.Value.LastVerifiedInvocationId).ConfigureAwait(false);

                            if (saved.IsSuccess)
                                terminalInferenceError = terminalInferenceError with
                                {
                                    FailureEvidence = failureEvidence with { RecoveryCheckpoint = saved.Value },
                                };
                        }
                    }
                }

                if (!streaming)
                {
                    if (classification.BufferedTerminal is null)
                    {
                        classification.BufferedTerminal = Result<PromptTurnResult>.Failure(terminalInferenceError);
                    }
                }

                // W3.5: cleanup must use CancellationToken.None, not the (often already-cancelled)
                // inferenceToken — otherwise ResolveInterruptedAssistantEntryAsync rethrows OCE here
                // and the terminal Error event below is never emitted to the client.
                if (!ShouldDeferTurnToNextCandidate(
                        seed,
                        canFallBack,
                        classification,
                        streamAccumulator.Length))
                {
                    await grimoireTurnWriter.ResolveInterruptedAndMarkFinalizedAsync(
                        grimoireTurn,
                        streamAccumulator.Length > 0 ? streamAccumulator.ToString() : null,
                        CancellationToken.None,
                        covenantScope?.DerivedSensitivity,
                        covenantScope?.StagedCommit(),
                        interruptionOutcome: RecordTerminal(terminalInferenceError)).ConfigureAwait(false);
                }

                yield return await FailureFrameAsync(terminalInferenceError);

                yield break;
            }

            string finalText = streamAccumulator.ToString();

            IReadOnlyList<string> streamWarnings = [];

            if (string.Equals(request.ResponseFormat?.Trim(), "json_schema", StringComparison.OrdinalIgnoreCase)
                && request.ResponseFormatJsonSchema is { } streamJsonSchemaWrapper
                && structuredOutput.Enabled)
            {
                JsonElement streamSchemaElement = streamJsonSchemaWrapper;

                if (streamJsonSchemaWrapper.ValueKind == JsonValueKind.Object
                    && streamJsonSchemaWrapper.TryGetProperty("schema", out JsonElement streamNestedSchema))
                {
                    streamSchemaElement = streamNestedSchema;
                }

                using JsonDocument streamSchema = JsonDocument.Parse(streamSchemaElement.GetRawText());
                bool useRetryValidator = !streaming
                    || structuredOutput.StrictMode;

                if (useRetryValidator)
                {
                    if (!streaming && bufferedFinalResponse is null)
                    {
                        classification.BufferedTerminal = Result<PromptTurnResult>.Failure(
                            new Error(ErrorCodes.Hub.Error, PublicInferenceFailureMessage));

                        yield break;
                    }

                    int schemaMaxDepth = ArcanumSettingClamps.JsonSchemaMaxDepth(
                        structuredOutput.SchemaMaxDepth);

                    int contextWindowLimit = ArcanumSettingClamps.ContextWindowLimit(lease.Provider.ContextWindowLimit);

                    Func<string, int> estimateTokenCount = text =>
                        ModelTokenEstimator
                            .EstimateText(lease.Provider, lease.ResolvedModel, text)
                            .TokenCount;

                    ChatResponse responseForValidation = bufferedFinalResponse
                        ?? new ChatResponse(new ChatMessage(ChatRole.Assistant, finalText))
                        {
                            FinishReason = streamFinishReason is { } originalFinishReason ? new ChatFinishReason(originalFinishReason) : null,
                            Usage = streamFinalUsage,
                        };

                    using CancellationTokenSource retryCancellation = CancellationTokenSource.CreateLinkedTokenSource(inferenceToken);

                    Channel<IntelligenceEvent> retryProgress = Channel.CreateBounded<IntelligenceEvent>(new BoundedChannelOptions(4)
                    {
                        SingleReader = true,
                        SingleWriter = true,
                        FullMode = BoundedChannelFullMode.Wait,
                    });

                    async Task<Result<StructuredOutputResult>> ValidateWithProgressAsync()
                    {
                        // A preceding iterator yield restores the caller's AsyncLocals. Reapply
                        // the captured turn set before this ordinary async producer starts.
                        streamTurnAmbients.Apply();

                        try
                        {
                            return await structuredOutputValidator
                                .ValidateAndRetryAsync(
                                responseForValidation,
                                streamSchema,
                                structuredOutput.StrictMode,
                                schemaMaxDepth,
                                contextWindowLimit,
                                estimateTokenCount,
                                async (errorMessage, ct) =>
                                {
                                    chatMessages.Add(new ChatMessage(ChatRole.Assistant, responseForValidation.Text));

                                    chatMessages.Add(new ChatMessage(ChatRole.System, errorMessage));

                                    ChatOptions retryOptions = lastInferenceChatOptions
                                        ?? CreateInferenceChatOptions(
                                            streamUsesTools,
                                            streamTurnContext.InferenceTools,
                                            request,
                                            lease);

                                    while (true)
                                    {
                                        await RefreshCacheLayoutAsync(retryOptions, ct).ConfigureAwait(false);

                                        Result retryContextGate = EnsureContextBudgetWithMaterializations(
                                            chatMessages,
                                            retryOptions,
                                            lease,
                                            request,
                                            streamMaterializationLedger,
                                            RemoveSemanticMaterialization,
                                            out ContextTokenBreakdown retryContextBreakdown,
                                            systemPromptAttribution: () => selectedSystemPromptBuild.Attribution,
                                            progress: toolLoopProgressDetector,
                                            discloseWorkspaceMutations: CanDiscloseWorkspaceMutations());

                                        InferenceNotice? retryNotice = CaptureToolEvidenceEviction(retryContextBreakdown);

                                        if (streaming)
                                        {
                                            if (retryNotice is not null)
                                                await retryProgress.Writer.WriteAsync(
                                                    new IntelligenceEvent(IntelligenceEventType.Status, retryNotice.Message) { Notices = [retryNotice] }, ct).ConfigureAwait(false);

                                            await retryProgress.Writer.WriteAsync(
                                                new IntelligenceEvent(IntelligenceEventType.Context, "Context token accounting", ContextBreakdown: retryContextBreakdown), ct).ConfigureAwait(false);
                                        }

                                        if (retryContextGate.IsFailure)
                                        {
                                            throw new ModelCallAdmissionException(retryContextGate.Error);
                                        }

                                        Result<CovenantDispatchAdmission?> retryAdmission = await AcknowledgeCovenantDispatchAsync(
                                            covenantScope, streamCovenantDispatch, lease, targetModel, false,
                                            streamSystemPromptDocument, chatMessages, retryOptions, retryContextBreakdown, ct, localReadContinuation)
                                            .ConfigureAwait(false);

                                        if (retryAdmission.IsFailure)
                                        {
                                            throw new ModelCallAdmissionException(retryAdmission.Error);
                                        }

                                        PromptCachePlan retryPromptCachePlan = BuildPromptCachePlan(
                                            lease,
                                            streamSystemPromptDocument,
                                            retryOptions,
                                            PromptCacheSemanticNamespace.Main,
                                            streamCachePrepared);
                                        MemoryDelegationProtection? retryProtection = BindProtectedUsage(covenantScope, streamAccountingLocal,
                                            lease.Provider.Name, targetModel, ModelCallPurpose.StructuredOutputRetry, out MemoryDelegationUsageCommit? retryUsageCommit);

                                        ModelCallOutcome retryCall = await ExecuteWizardAccountedBufferedAsync(
                                                chatClient,
                                                chatMessages,
                                                retryOptions,
                                                streamAccountingLocal.Budget,
                                                ModelCallPurpose.StructuredOutputRetry,
                                                ct,
                                                BuildModelCallContext(
                                                    lease,
                                                    request,
                                                    retryContextBreakdown,
                                                    retryPromptCachePlan,
                                                    ResolveCallSensitivity(),
                                                    streamCachePrepared?.Bind(chatMessages, retryOptions),
                                                    selectedSystemPromptBuild.Attribution,
                                                retryProtection,
                                                    CreateTapestryObservation(streamTapestrySelection, streamQueryEmbedding, streamRetrievedTapestry, streamTapestryContext)), retryUsageCommit)
                                            .ConfigureAwait(false);

                                        if (retryCall.IsFailure)
                                        {
                                            if (retryCall.Failure.HasUncertainProviderEffect)
                                                streamAccountingLocal.RecordUncertainProviderEffect();

                                            if (TrySelectOrdinaryCacheFallback(retryCall.Failure.RetryDirective))
                                            {
                                                continue;
                                            }

                                            throw retryCall.Failure.Cause
                                                ?? new ModelCallAdmissionException(retryCall.Error);
                                        }

                                        ModelCallResult retryResult = retryCall.Value;

                                        if (retryResult.ContextBreakdown is { } retryBreakdown)
                                        {
                                            contextBreakdownsByCall[retryResult.ModelCallId] = retryBreakdown;
                                        }

                                        ChatResponse retryResponse = retryResult.Response;

                                        ChatCompletionUsage? retryUsage = MapUsageDetails(retryResponse.Usage);

                                        await RecordProviderCallUsageAsync(
                                                streamAccountingLocal,
                                                retryUsage,
                                                lease.Provider.Name,
                                                targetModel,
                                                ModelCallPurpose.StructuredOutputRetry,
                                                CancellationToken.None, retryUsageCommit)
                                            .ConfigureAwait(false);

                                        if (ProviderAttemptCommitTracker.CommitsProviderAttempt(retryResult.Reasoning))
                                        {
                                            classification.ProviderCommitted = true;
                                        }

                                        ephemeralReasoningSegments.Clear();

                                        foreach (ModelCallReasoningSegment reasoning in retryResult.Reasoning.Segments)
                                        {
                                            ephemeralReasoningSegments.Append(reasoning);
                                        }

                                        responseForValidation = retryResponse;

                                        bufferedFinalResponse = retryResponse;

                                        if (streaming)
                                        {
                                            bufferedOutputFrames.Clear();
                                            AppendReplacementFramesInContentOrder(
                                                bufferedOutputFrames,
                                                retryResult,
                                                clientReasoningOutput);
                                            replacementOutputPreservesContentOrder = true;
                                        }

                                        streamAccumulatedUsage = AccumulateUsage(
                                            streamAccumulatedUsage,
                                            retryUsage);

                                        // A completed provider call is recorded before cancellable delivery.
                                        if (streaming && retryResult.ContextBreakdown is { } reconciledRetryBreakdown)
                                            await retryProgress.Writer.WriteAsync(
                                                new IntelligenceEvent(IntelligenceEventType.Context, "Context token accounting", ContextBreakdown: reconciledRetryBreakdown), ct).ConfigureAwait(false);

                                        return retryResponse;
                                    }
                                },
                                retryCancellation.Token)
                                .ConfigureAwait(false);
                        }
                        catch (ModelCallAdmissionException ex)
                        {
                            return Result<StructuredOutputResult>.Failure(ex.Error);
                        }
                        finally
                        {
                            retryProgress.Writer.TryComplete();
                        }
                    }

                    Task<Result<StructuredOutputResult>> validationTask = ValidateWithProgressAsync();

                    Result<StructuredOutputResult> validationResult;

                    try
                    {
                        await foreach (IntelligenceEvent frame in retryProgress.Reader.ReadAllAsync(inferenceToken).ConfigureAwait(false))
                        {
                            yield return frame;
                        }

                        validationResult = await validationTask.ConfigureAwait(false);
                    }
                    finally
                    {
                        // An abandoned consumer must release a producer blocked on either a full
                        // diagnostics channel or provider I/O before joining its paid-work owner.
                        retryProgress.Writer.TryComplete();

                        try
                        {
                            await retryCancellation.CancelAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            try
                            {
                                await validationTask.ConfigureAwait(false);
                            }
                            catch (Exception)
                            {
                                // The normal path above observes and propagates the producer failure.
                                // During abandonment, only observe it; never orphan provider accounting.
                            }
                        }
                    }

                    if (validationResult.IsFailure)
                    {
                        if (!streaming)
                        {
                            classification.BufferedTerminal = Result<PromptTurnResult>.Failure(validationResult.Error);
                        }
                        else
                        {
                            yield return await FailureFrameAsync(validationResult.Error);
                        }

                        yield break;
                    }

                    bufferedFinalResponse = validationResult.Value.Response;

                    finalText = bufferedFinalResponse.Text ?? finalText;

                    streamFinishReason = MapChatFinishReasonToOpenAi(bufferedFinalResponse.FinishReason);

                    streamFinalUsage = bufferedFinalResponse.Usage;

                    streamAccumulator.Clear();

                    _ = streamAccumulator.Append(finalText);

                    streamWarnings = validationResult.Value.Warnings;
                }
                else
                {
                    Result<JsonSchemaDefinition> streamParseResult = JsonSchemaHelper.Parse(
                        streamSchema,
                        ArcanumSettingClamps.JsonSchemaMaxDepth(
                            structuredOutput.SchemaMaxDepth));

                    if (streamParseResult.IsSuccess)
                    {
                        ValidationResult streamValidation = JsonSchemaHelper.Validate(
                            finalText,
                            streamParseResult.Value,
                            ArcanumSettingClamps.JsonSchemaMaxDepth(
                                structuredOutput.SchemaMaxDepth));

                        if (!streamValidation.IsValid)
                        {
                            if (structuredOutput.StrictMode)
                            {
                                yield return await FailureFrameAsync(new Error(
                                    ErrorCodes.StructuredOutput.ValidationFailed,
                                    "Streamed response failed JSON schema validation after generation: "
                                        + string.Join("; ", streamValidation.Errors)));

                                yield break;
                            }

                            streamWarnings = ["streamed response failed JSON schema validation: " + string.Join("; ", streamValidation.Errors)];
                        }
                    }
                    else
                    {
                        if (structuredOutput.StrictMode)
                        {
                            yield return await FailureFrameAsync(new Error(
                                ErrorCodes.StructuredOutput.SchemaInvalid,
                                "Invalid JSON schema for streamed structured output: " + streamParseResult.Error.Message));

                            yield break;
                        }

                        streamWarnings = ["invalid JSON schema for streamed structured output: " + streamParseResult.Error.Message];
                    }
                }
            }

            IReadOnlyList<ReasoningContentSegment> clientReasoningSegments =
                ProjectClientReasoningSegments(
                    ephemeralReasoningSegments.Materialize(),
                    clientReasoningOutput);

            string safetyInspectionText = replacementOutputPreservesContentOrder
                ? BuildSafetyInspectionText(bufferedOutputFrames.Materialize())
                : BuildSafetyInspectionText(finalText, clientReasoningSegments);

            Result guardrailsStreamOutput = await FilterGuardrailsOutputAsync(
                safetyInspectionText,
                grimoireTurn.SessionId,
                targetModel,
                inferenceToken).ConfigureAwait(false);

            if (guardrailsStreamOutput.IsFailure)
            {
                if (!streaming)
                {
                    classification.BufferedTerminal = Result<PromptTurnResult>.Failure(guardrailsStreamOutput.Error);
                }

                await grimoireTurnWriter
                    .ResolveInterruptedAndMarkFinalizedAsync(grimoireTurn, null, CancellationToken.None,
                        interruptionOutcome: RecordTerminal(guardrailsStreamOutput.Error))
                    .ConfigureAwait(false);

                yield return await FailureFrameAsync(guardrailsStreamOutput.Error);

                yield break;
            }

            if (streaming && bufferTokens)
            {
                foreach (IntelligenceEvent bufferedOutputFrame in bufferedOutputFrames.Materialize())
                {
                    yield return bufferedOutputFrame;
                }

                if (finalText.Length > 0
                    && !bufferedOutputFrames.HasToken)
                {
                    yield return new IntelligenceEvent(
                        IntelligenceEventType.Token,
                        string.Empty,
                        finalText);
                }
            }

            // The one arm that publishes a staged Covenant batch. It is the only place the answer this
            // turn actually produced and the profile change staged against it can be written together,
            // which is what the batch's atomicity contract means in practice.
            CovenantTurnCommitBinding? covenantCommit = covenantScope?.StagedCommit();

            if (settings.Value.Features.LongRest)
            {
                // Only the surviving branch may publish use: retrieval and ledger acceptance alone
                // are not success, and context pressure may have removed an initially injected memory.
                grimoireTurnWriter.SetSagaUses(grimoireTurn,
                [
                    .. (streamSagaMemories ?? [])
                    .Where(memory => memory.UseCoordinate is { } coordinate
                        && streamMaterializationLedger.Entries.Any(entry => entry.Injected
                            && entry.SourceKind is ContextMaterializationSourceKind.SagaMemory
                            && string.Equals(entry.Identity.SourceId, coordinate.MemoryId, StringComparison.Ordinal)
                            && string.Equals(entry.Identity.VersionOrContentHash, coordinate.VersionId, StringComparison.Ordinal)))
                    .Select(memory => memory.UseCoordinate!),
            ]);
            }

            Action? onReplySaved = workAttempt is null ? null : workAttempt.Work.MarkReplySaved;

            bool finalizeOk = streaming
                ? await grimoireTurnWriter
                    .TryFinalizeStreamedAssistantEntryAsync(
                        grimoireTurn,
                        finalText,
                        targetModel,
                        inferenceToken,
                        covenantScope?.DerivedSensitivity,
                        covenantCommit,
                        onReplySaved)
                    .ConfigureAwait(false)
                : await grimoireTurnWriter
                    .TryFinalizeBufferedAssistantEntryAsync(
                        grimoireTurn,
                        finalText,
                        targetModel,
                        inferenceToken,
                        covenantScope?.DerivedSensitivity,
                        covenantCommit,
                        onReplySaved)
                    .ConfigureAwait(false);

            if (!finalizeOk)
            {
                if (!streaming)
                {
                    classification.BufferedTerminal = Result<PromptTurnResult>.Failure(
                        new Error(ErrorCodes.Hub.Error, GrimoireTurnWriter.PublicFinalizeFailureMessage));
                }

                yield return await FailureFrameAsync(new Error(ErrorCodes.Hub.Error, GrimoireTurnWriter.PublicFinalizeFailureMessage));

                yield break;
            }

            // The answer is durable from here, so the run completed whatever happens to the caller
            // next. Finalize itself stays cancellable: it is one atomic write, and a cancellation that
            // lands before it commits leaves the row in flight for the stream-exit cleanup to resolve.
            streamAccountingStatus = InferenceRunStatus.Completed;

            IReadOnlyList<AttachmentMemoryProvenance> attachmentProvenance = [];

            try
            {
                // This handoff is the final part of the Session turn's ordering boundary. It must happen
                // before any ancillary cancellable await, while the same-Session gate is still held, or a
                // later turn could enqueue a wider frontier first and classify these entries under its
                // provenance.
                //
                // Read from the turn's captured attachment state: this segment runs after the turn's
                // yields, where the ambient no longer holds it.
                attachmentProvenance = streamTurnAmbients.AttachmentMemory?.Snapshot() ?? [];

                TryEnqueueSagaExtraction(
                    grimoireTurn.SessionId,
                    attachmentProvenance,
                    streamTurnAmbients.AttachmentMemory?.HasUnprovenancedAttachmentContent == true,
                    grimoireTurn.SagaExtractionAfterSequenceExclusive,
                    grimoireTurn.SagaExtractionThroughSequence);
            }
            finally
            {
                grimoireTurnWriter.CompleteSagaExtractionHandoff(grimoireTurn);
            }

            // Post-finalize bookkeeping for an answer that already exists: not the caller's to cancel.
            await TryIncrementSessionTokensAsync(
                    grimoireTurn.SessionId,
                    streamAccumulatedUsage,
                    targetModel,
                    streamAccountingLocal.RunId.HasValue
                        ? streamAccountingLocal.AccumulatedCostUsd
                        : null,
                    CancellationToken.None)
                .ConfigureAwait(false);

            await TryRecordAttachmentConsultationsAsync(
                grimoireTurn.AssistantEntryId,
                attachmentProvenance,
                CancellationToken.None).ConfigureAwait(false);

            string usageData = streamAccumulatedUsage?.TotalTokens.ToString(CultureInfo.InvariantCulture) ?? "0";

            RecordInferenceMetrics(lease.Provider, targetModel, inferenceStopwatch.Elapsed, streamAccumulatedUsage);

            if (auditContext is not null)
            {
                await TryLogInferenceAuditAsync(
                    auditContext,
                    grimoireTurn.SessionId,
                    lease.Provider.Name,
                    targetModel,
                    streamAccumulatedUsage,
                    streamFinishReason ?? "stop",
                    streamActiveSpell?.Name,
                    request.CampaignId,
                    inferenceStopwatch.Elapsed,
                    [.. contextBreakdownsByCall.Values],
                    CancellationToken.None).ConfigureAwait(false);
            }

            if (string.Equals(streamFinishReason, "length", StringComparison.Ordinal))
            {
                InferenceNoticeCode noticeCode = string.IsNullOrWhiteSpace(finalText)
                    ? InferenceNoticeCode.OutputLimitWithoutAnswer
                    : InferenceNoticeCode.OutputLimitWithPartialAnswer;

                if (FilledOllamaContextWindow(lease, request, streamFinalUsage))
                {
                    noticeCode = InferenceNoticeCode.OllamaContextWindowExhausted;
                }

                InferenceNotice notice = new(noticeCode);

                operationalNotices.Add(notice);

                if (streaming)
                    yield return new IntelligenceEvent(IntelligenceEventType.Status, notice.Message) { Notices = [notice] };
            }

            if (!streaming)
            {
                classification.BufferedTerminal = Result<PromptTurnResult>.Success(
                    new PromptTurnResult(
                        finalText,
                        streamAccumulatedUsage,
                        observedToolCalls?.ToList(),
                        streamFinishReason ?? "stop")
                    {
                        ModelUsed = targetModel,
                        Warnings = streamWarnings,
                        Notices = operationalNotices.ToArray(),
                        Reasoning = clientReasoningSegments,
                        Sensitivity = covenantScope?.DerivedSensitivity,
                    });

                yield break;
            }

            yield return new IntelligenceEvent(
                IntelligenceEventType.Result,
                "Complete",
                usageData,
                streamAccumulatedUsage,
                FinishReason: streamFinishReason ?? "stop")
            {
                Warnings = streamWarnings,
                Notices = operationalNotices.ToArray(),
            };
        }
        finally
        {
            streamTurnAmbients.EndCovenantStaging();

            liveHumanPromptChannel?.Writer.TryComplete();

            SessionAttachmentTurnBudget.EndTurn();

            // The captured turn, not an ambient read: disposing it is what removes the turn's
            // per-Session attachment state, which would otherwise outlive the turn.
            ContextMaterializationLedgerAmbient.End(streamTurnAmbients.MaterializationTurn);

            if (publishedStreamAmbient)
            {
                TurnAccountingAmbient.Clear();
            }

            if (streamAccounting is not null && streamAccounting.OwnsLifecycle)
            {
                // Abandoned only for a turn the cancellation ended: one that neither completed nor
                // reported a failure (a buffered exit can report one through its terminal result
                // alone) and whose caller's token is cancelled.
                bool failureReported = streamFailureReported
                    || classification.BufferedTerminal is { IsFailure: true };

                InferenceRunStatus completionStatus =
                    streamAccountingStatus != InferenceRunStatus.Completed
                    && !failureReported
                    && (InferenceWorkAttempt.IsCancellationRequested(callerToken) || inferenceToken.IsCancellationRequested)
                        ? InferenceRunStatus.Abandoned
                        : streamAccountingStatus;

                try
                {
                    await streamAccounting.CompleteAsync(
                            turnRunWriter,
                            completionStatus,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        "Failed to complete turn accounting for streamed inference; exception type {ExceptionType}, session {SessionId}.",
                        ex.GetType().FullName,
                        grimoireTurn.SessionId);
                }
            }
        }
    }

    private async Task<ToolExecutionPipeline.TurnContext> BuildTurnContextAsync(
        PingRequest request,
        IReadOnlyList<AITool> toolSet,
        bool humanInteractionAvailable,
        GrimoireTurnWriter.TurnHandle grimoireTurn,
        string targetModel,
        IReadOnlySet<Guid>? visibleAttachmentIds,
        ArcanumInvocationContext? invocation,
        CancellationToken cancellationToken,
        GuildOperatorWorkspaceWrite? workspaceWrite = null)
    {
        // The Sanctum is the bound Campaign's: its policy, its mode and its disabled tools come from that Campaign, not from whether the
        // working directory string equals its registered path (SanctumCampaignResolution).
        BoundSanctum sanctum = await BindSanctumAsync(request, invocation, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<AITool> inferenceTools = ApplyInferenceToolFilters(
            request,
            toolSet,
            humanInteractionAvailable);

        // The spell-script tool looks the Campaign's limits and boundary up for each script it runs. It was built before the turn was
        // bound, from the working directory alone, and a Session-bound turn has none: tell it which Campaign governs the turn.
        foreach (ArcanumSpellScriptTool spellScriptTool in toolSet.OfType<ArcanumSpellScriptTool>())
        {
            spellScriptTool.BindGoverningCampaignRoot(sanctum.Campaign?.Path);
        }

        // W3.5: capture every spell-script root (active spell + resonant dependencies) so the Sanctum
        // preflight validates each candidate path the tool may resolve, not just the active spell's.
        IReadOnlyList<string> spellScriptRoots = toolSet
            .OfType<ArcanumSpellScriptTool>()
            .FirstOrDefault()?.ScriptRoots ?? [];

        return new ToolExecutionPipeline.TurnContext
        {
            Campaign = sanctum.Campaign,
            CampaignId = sanctum.CampaignId?.ToString(),
            WorkspaceRoot = workspaceWrite?.WorkingDirectory ?? ResolveSanctumWorkspaceRoot(request, sanctum.Campaign),
            WorkspaceWrite = workspaceWrite,
            PersistedSessionId = grimoireTurn.SessionId,
            AssistantEntryId = grimoireTurn.AssistantEntryId,
            ClaimLease = grimoireTurn.ClaimLease,
            InvocationId = grimoireTurn.AssistantEntryId?.ToString("D"),
            ModelUsed = targetModel,
            Invocation = invocation,
            SanctumEnabled = sanctum.Enabled,
            SanctumMode = sanctum.Mode,
            SanctumPolicyUnreadable = sanctum.PolicyUnreadable,
            InferenceTools = inferenceTools,
            VisibleAttachmentIds = visibleAttachmentIds,
            SpellScriptRoots = spellScriptRoots,
        };
    }

    /// <summary>
    /// The Sanctum the turn runs under. <see cref="PolicyUnreadable"/> is set when the turn is bound to a Campaign whose Sanctum could not be
    /// read; the turn then runs as an enabled Strict Sanctum that refuses every tool call, because an unreadable policy is not an absent one.
    /// </summary>
    private readonly record struct BoundSanctum(
        Campaign? Campaign,
        Guid? CampaignId,
        bool Enabled,
        SanctumMode Mode,
        bool PolicyUnreadable);

    private async Task<BoundSanctum> BindSanctumAsync(
        PingRequest request,
        ArcanumInvocationContext? invocation,
        CancellationToken cancellationToken)
    {
        SanctumCampaignResolution.Resolved resolved = await SanctumCampaignResolution
            .ResolveAsync(
                request.SessionId,
                request.CampaignId,
                request.WorkingDirectory,
                invocation?.Campaign,
                _campaignResolver,
                campaignRepository,
                cancellationToken)
            .ConfigureAwait(false);

        if (resolved.PolicyUnreadable || (resolved.CampaignId is not null && resolved.Loaded is null))
        {
            logger.LogWarning(
                "The Sanctum policy of the Campaign {CampaignId} this turn is bound to could not be read; the turn's tool calls are refused.",
                resolved.CampaignId);

            return new BoundSanctum(null, resolved.CampaignId, Enabled: true, SanctumMode.Strict, PolicyUnreadable: true);
        }

        if (resolved.CampaignId is not { } campaignId || resolved.Loaded is not { } campaign)
        {
            return default;
        }

        try
        {
            SanctumConfig config = CampaignRepository.GetSanctumConfig(campaign);

            return new BoundSanctum(campaign, campaignId, config.Enabled, config.Mode, PolicyUnreadable: false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                "The Sanctum policy of Campaign {CampaignId} could not be read ({ExceptionType}); the turn's tool calls are refused.",
                campaignId,
                exception.GetType().Name);

            return new BoundSanctum(null, campaignId, Enabled: true, SanctumMode.Strict, PolicyUnreadable: true);
        }
    }

    /// <summary>
    /// The directory the Sanctum preflight resolves a tool's relative paths against: the one the tools themselves resolve against, which is
    /// the request's working directory, or the Campaign's root when the turn has none. The guard judges each resolved path against the
    /// Campaign's own root, so a working directory below that root narrows where a relative path lands without widening what is allowed.
    /// </summary>
    private static string? ResolveSanctumWorkspaceRoot(PingRequest request, Campaign? campaign)
    {
        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.WorkingDirectory.Trim()));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // A spelling that cannot be normalised cannot anchor anything; the Campaign's own root is the only root left.
            }
        }

        return campaign?.Path;
    }

    private IReadOnlyList<AITool> ApplyInferenceToolFilters(
        PingRequest request,
        IReadOnlyList<AITool> tools,
        bool humanInteractionAvailable)
    {
        IReadOnlyList<AITool> filtered = ApplyToolPolicyFilters(request, tools);

        filtered = request.UnattendedMode
            ? FilterToolsForUnattended(filtered)
            : filtered;

        return FilterAskHumanUnlessAvailable(filtered, humanInteractionAvailable);
    }

    private static IReadOnlyList<AITool> FilterAskHumanUnlessAvailable(
        IReadOnlyList<AITool> tools,
        bool humanInteractionAvailable)
    {
        if (humanInteractionAvailable)
        {
            return tools;
        }

        var filtered = new List<AITool>(tools.Count);

        foreach (AITool tool in tools)
        {
            if (tool is AIFunction function && string.Equals(function.Name, "ask_human", StringComparison.Ordinal))
            {
                continue;
            }

            filtered.Add(tool);
        }

        return filtered;
    }

    private static IReadOnlyList<AITool> FilterToolsForUnattended(IReadOnlyList<AITool> tools)
    {
        var filtered = new List<AITool>(tools.Count);

        foreach (AITool tool in tools)
        {
            if (tool is AIFunction function && string.Equals(function.Name, "ask_human", StringComparison.Ordinal))
            {
                continue;
            }

            filtered.Add(tool);
        }

        return filtered;
    }

    private static IReadOnlyList<TextReasoningContent> CollectRawReasoningContent(ChatResponse response)
    {
        List<TextReasoningContent> reasoningContents = [];

        foreach (ChatMessage message in response.Messages)
        {
            foreach (AIContent content in message.Contents)
            {
                if (content is TextReasoningContent reasoning)
                {
                    reasoningContents.Add(reasoning);
                }
            }
        }

        return reasoningContents;
    }

    private static bool IsAskHumanTool(FunctionCallContent fcc) =>
        string.Equals(fcc.Name, "ask_human", StringComparison.Ordinal);

    private sealed class ChannelHumanPromptLiveEmitter(Channel<IntelligenceEvent> channel, InferenceWorkAttempt? attempt) : IHumanPromptLiveEmitter
    {
        public CancellationToken PromptRetirementToken { get; } = attempt?.PromptRetirementToken ?? CancellationToken.None;

        public async Task<IHumanPromptReservation> ReservePromptAsync(
            IHumanPromptRegistry registry, CancellationToken cancellationToken)
        {
            // The MCP receive loop does not inherit the tool call's work scope.
            using IDisposable? active = attempt?.Enter();

            return await registry.CreateReservationAsync(cancellationToken).ConfigureAwait(false);
        }

        public ValueTask EmitAsync(IntelligenceEvent evt, CancellationToken cancellationToken) =>
            channel.Writer.WriteAsync(evt, cancellationToken);
    }

    internal static async Task WaitForAbandonedToolAsync(
        Task pendingToolTask,
        AIFunction? function,
        bool ownsWorkspaceCheck,
        TimeProvider timeProvider)
    {
        // Allow the owned native check to record its cleanup result before releasing the turn.
        TimeSpan grace = ownsWorkspaceCheck
            && function is McpBridgeTool { OwnsWorkspaceCheckResult: true, Name: ToolRiskClassifier.WorkspaceCheckToolName }
            ? WorkspaceCheckAppleContainerRunner.MaximumCancellationSettlement + ToolTaskAbandonmentGrace
            : ToolTaskAbandonmentGrace;

        using CancellationTokenSource graceCts = new();

        try
        {
            await Task.WhenAny(pendingToolTask, Task.Delay(grace, timeProvider, graceCts.Token))
                .ConfigureAwait(false);
        }
        finally
        {
            await graceCts.CancelAsync().ConfigureAwait(false);
        }

        if (!pendingToolTask.IsCompleted)
        {
            _ = pendingToolTask.ContinueWith(
                static observed => _ = observed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        else if (pendingToolTask.IsFaulted)
        {
            _ = pendingToolTask.Exception;
        }
    }

    /// <summary>
    /// Yields ward + human-prompt frames until <paramref name="processTask"/> completes and the
    /// ward channel is finished. The human channel is per-turn and is not completed here.
    /// </summary>
    private static async IAsyncEnumerable<IntelligenceEvent> PumpWardAndHumanEventsAsync(
        ChannelReader<IntelligenceEvent> wards,
        ChannelReader<IntelligenceEvent>? humans,
        Task processTask,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The human-prompt channel is per-turn, not per-call — it is created once and
        // completed only when the whole streaming turn ends, so a fresh WaitToReadAsync abandoned
        // on every pump iteration (as `wards`'s call-scoped one below still is) parks one more
        // queued reader and one more cancellationToken registration for the remaining life of the
        // turn. Hold a single wait and only re-create it once it actually resolves.
        Task<bool>? humanWait = humans?.WaitToReadAsync(cancellationToken).AsTask();

        while (true)
        {
            // Checked first on every iteration while the tool runs: once the caller's token is
            // cancelled, a WaitToReadAsync built from it below resolves instantly
            // (already-cancelled), so without this the loop would busy-spin allocating a List and
            // 2-3 Tasks per pass for the rest of the tool call instead of unwinding through the
            // per-call finally. A tool that has already returned is past that point: its effect
            // happened, the drain below cannot spin (the ward writer completes before the tool
            // task does), and throwing here would skip recording the call.
            if (!processTask.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            while (wards.TryRead(out IntelligenceEvent? ward) && ward is not null)
            {
                yield return ward;
            }

            if (humans is not null)
            {
                while (humans.TryRead(out IntelligenceEvent? human) && human is not null)
                {
                    yield return human;
                }
            }

            if (processTask.IsCompleted && wards.Completion.IsCompleted)
            {
                while (wards.TryRead(out IntelligenceEvent? ward) && ward is not null)
                {
                    yield return ward;
                }

                if (humans is not null)
                {
                    while (humans.TryRead(out IntelligenceEvent? human) && human is not null)
                    {
                        yield return human;
                    }
                }

                yield break;
            }

            // Re-arm only once the held wait actually resolved, and only when it resolved with
            // Result: true (a write is available to read). A completed-but-unread wait can also
            // resolve successfully with Result: false — the channel itself completed, meaning no
            // write is coming, ever — and a wait that completed unsuccessfully (the token was
            // cancelled, or the channel completed with an exception) must likewise not be handed
            // to Task.WhenAny again below: either one is an already-completed task, so WhenAny
            // would resolve instantly on it forever, busy-spinning this loop exactly as the
            // un-hoisted per-iteration wait did before this fix.
            if (humanWait is { IsCompleted: true })
            {
                humanWait = humanWait is { IsCompletedSuccessfully: true, Result: true }
                    ? humans!.WaitToReadAsync(cancellationToken).AsTask()
                    : null;
            }

            List<Task> waits = [processTask, wards.WaitToReadAsync(cancellationToken).AsTask()];
            if (humanWait is not null)
            {
                waits.Add(humanWait);
            }

            _ = await Task.WhenAny(waits).ConfigureAwait(false);

            if (processTask.IsCompleted)
            {
                // Surface tool failures later via await processTask; ignore here.
                try
                {
                    await processTask.ConfigureAwait(false);
                }
                catch
                {
                    // ignored — caller awaits processTask after the pump
                }
            }
        }
    }

    private static FunctionCallContent PrepareAskHumanFunctionCall(FunctionCallContent fcc, string hostPromptId)
    {
        string question = ExtractAskHumanQuestion(fcc);

        Dictionary<string, object?> preparedArgs = new(StringComparer.Ordinal)
        {
            ["question"] = question,
            ["promptId"] = hostPromptId,
        };

        // Preserve provider CallId; only promptId is host-owned.
        return new FunctionCallContent(fcc.CallId ?? string.Empty, fcc.Name, preparedArgs);
    }

    private static string ExtractAskHumanQuestion(FunctionCallContent fcc)
    {
        if (fcc.Arguments is null || fcc.Arguments.Count == 0)
        {
            return string.Empty;
        }

        if (!fcc.Arguments.TryGetValue("question", out object? raw)
            && !fcc.Arguments.TryGetValue("Question", out raw))
        {
            return string.Empty;
        }

        return raw switch
        {
            null => string.Empty,
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } je => je.GetString() ?? string.Empty,
            JsonElement je => je.ToString(),
            _ => raw.ToString() ?? string.Empty,
        };
    }

    private ToolExecutionPipeline.ProcessedToolCall CreateSyntheticAskHumanDenial(
        FunctionCallContent fcc,
        string message)
    {
        string callId = toolExecutionPipeline.ResolveCallId(fcc);

        string argsSnapshot = ToolExecutionPipeline.SerializeToolArgumentsForGrimoire(fcc);

        return new ToolExecutionPipeline.ProcessedToolCall(
            callId,
            fcc.Name ?? "ask_human",
            argsSnapshot,
            message,
            [],
            Failed: true);
    }

    private async Task PersistToolInteractionAsync(CovenantTurnScope? scope, GrimoireTurnWriter.TurnHandle handle,
        string name, string arguments, string text, string model, CancellationToken ct,
        ToolInvocationCompletion? invocationCompletion = null)
    {
        RetroDownfall.Arcanum.Core.Intelligence.MemoryDelegation.MemoryDelegationEffect? effect = null;

        try
        {
            if (scope?.Protection is { } protection)
            {
                var admitted = await protection.AdmitAsync(ct).ConfigureAwait(false);

                if (admitted.IsFailure) throw new ModelCallAdmissionException(admitted.Error);

                effect = admitted.Value;
            }

            using var cancellation = effect is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct, effect.Revocation);

            var token = cancellation?.Token ?? ct;

            await grimoireTurnWriter.TryAppendToolInteractionAsync(handle.SessionId, name, arguments, text, model,
                token, scope?.DerivedSensitivity, handle, invocationCompletion).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
        }
        finally
        {
            if (effect is not null) await effect.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async IAsyncEnumerable<IntelligenceEvent> EmitSyntheticAskHumanDenialAsync(
        FunctionCallContent fcc,
        string message,
        int toolCallIndex,
        List<MeAiChatMessage> chatMessages,
        GrimoireTurnWriter.TurnHandle grimoireTurn,
        string targetModel,
        InferenceAuditContext? auditContext,
        IReadOnlyList<TextReasoningContent>? reasoningContents,
        string? assistantText,
        [EnumeratorCancellation] CancellationToken cancellationToken, CovenantTurnScope? covenantScope = null)
    {
        ToolExecutionPipeline.ProcessedToolCall denied = CreateSyntheticAskHumanDenial(fcc, message);

        auditContext?.ToolNames.Add(denied.ToolName);

        auditContext?.ToolArgumentsJson.Add(covenantScope?.Protection is null ? denied.ArgsSnapshot : string.Empty);

        ToolExecutionPipeline.AppendToolExchangeToMessages(
            chatMessages,
            fcc,
            denied.CallId,
            denied.ResultText,
            reasoningContents,
            assistantText);

        // Bookkeeping for a denial the model has already been handed: not the caller's to cancel.
        await PersistToolInteractionAsync(covenantScope, grimoireTurn,
            denied.ToolName,
            denied.ArgsSnapshot,
            denied.ResultText,
            targetModel,
            CancellationToken.None)
            .ConfigureAwait(false);

        // Do not emit ToolCall — no waiter was registered, so clients must not try to answer.
        // toolCall.argumentsJson carries the serialized call arguments on every frame; the denial
        // text is the human-readable failure and rides on Data, exactly as a tolerated tool failure
        // does.
        yield return new IntelligenceEvent(
            IntelligenceEventType.ToolError,
            denied.ToolName,
            message,
            null,
            new IntelligenceToolCallEvent(denied.CallId, denied.ToolName, denied.ArgsSnapshot, toolCallIndex));

        yield return new IntelligenceEvent(
            IntelligenceEventType.ToolResult,
            denied.ToolName,
            denied.ResultText,
            null,
            new IntelligenceToolCallEvent(denied.CallId, denied.ToolName, denied.ArgsSnapshot, toolCallIndex));
    }

    private sealed record RoutedSpellResolution(ResolvedSpell? Spell, SemanticSpellRouter.QueryEmbeddingHandoff? QueryEmbedding);

    private async Task<Result<RoutedSpellResolution>> ResolveRoutedSpellAsync(
        PingRequest request,
        IChatClient chatClient,
        ProviderSettings mainProvider,
        string mainModel,
        string? spellWorkspaceRoot,
        CancellationToken cancellationToken,
        Action<string, int>? observeEmbedding = null)
    {
        SemanticSpellRouter.QueryEmbeddingHandoff? queryEmbedding = null;

        Result<RoutedSpellResolution> Complete(ResolvedSpell? spell) =>
            Result<RoutedSpellResolution>.Success(new(spell, queryEmbedding));

        long maxSpellFileSizeBytes = ArcanumSettingClamps.EffectiveSpellMaxFileSizeBytes();

        if (!string.IsNullOrWhiteSpace(request.OverrideSpellPath))
        {
            Result<string> validated = SpellPathPolicy.ValidateOverrideSpellPath(
                request.OverrideSpellPath,
                spellWorkspaceRoot);

            if (validated.IsFailure)
            {
                return Result<RoutedSpellResolution>.Failure(validated.Error);
            }

            ParsedSpell? overrideSpell = await SpellScanner
                .LoadFullAsync(validated.Value, spellWorkspaceRoot, cancellationToken, maxSpellFileSizeBytes)
                .ConfigureAwait(false);

            if (overrideSpell is null)
            {
                return Result<RoutedSpellResolution>.Failure(new Error(
                    ErrorCodes.Validation.SpellOverride,
                    "The explicitly selected Spell version could not be loaded. Check that the requested version is available, within the Spell file size limit, and has valid frontmatter."));
            }

            ResolvedSpell resolvedOverride = await SpellDependencyResolver
                .ResolveAsync(
                    overrideSpell,
                    spellWorkspaceRoot,
                    maxSpellFileSizeBytes,
                    cancellationToken,
                    logger)
                .ConfigureAwait(false);

            return Complete(resolvedOverride);
        }

        IReadOnlyList<SpellMetadata> spellMetadata = await SpellScanner
            .ScanMetadataAsync(
                spellWorkspaceRoot,
                cancellationToken,
                maxSpellFileSizeBytes,
                ArcanumSettingClamps.MetadataScanCacheTtlSeconds(
                    ArcanumRuntimeDefaults.Spells.MetadataScanCacheTtlSeconds))
            .ConfigureAwait(false);

        SpellMetadata? matchedMetadata;

        IReadOnlyList<string> routerEntities = Array.Empty<string>();

        if (!string.IsNullOrWhiteSpace(request.OverrideSpellName))
        {
            if (!TryResolveOverrideSpellMetadata(request.OverrideSpellName, spellMetadata, out SpellMetadata? overridePick))
            {
                return Result<RoutedSpellResolution>.Failure(
                    new Error(
                        ErrorCodes.Validation.SpellOverride,
                        $"No spell matches OverrideSpellName '{request.OverrideSpellName.Trim()}'. Expected a SPELL.md frontmatter name or parent folder name."));
            }

            matchedMetadata = overridePick;
        }
        else
        {
            string semanticProbe = GetSemanticRouterUserProbe(request);

            SemanticSpellRouter.RoutingResolution routing = await semanticSpellRouter
                .ResolveWithQueryAsync(spellMetadata, semanticProbe, cancellationToken, observeEmbedding)
                .ConfigureAwait(false);

            SpellRoutingDecision routingDecision = routing.Decision;

            queryEmbedding = routing.QueryEmbedding;

            if (routingDecision.Mode == SpellRoutingDecisionMode.DirectResonance)
            {
                // RAG Phase 5 — pure embedding mode already resolved (or ruled out) an active spell by
                // vector similarity alone; no LLM call is made, so no router-extracted entities.
                matchedMetadata = routingDecision.ResolvedSpell;
            }
            else
            {
                TimeSpan spellPreflight = TimeSpan.FromSeconds(
                    ArcanumSettingClamps.SemanticRouterPreflightTimeoutSeconds(
                        settings.Value.ResolveIntelligence().SemanticRouterPreflightTimeoutSeconds));

                float routerTemperature = ArcanumSettingClamps.SemanticRouterTemperature(
                    settings.Value.ResolveIntelligence().SemanticRouterTemperature);

                IChatClient routerClient = chatClient;

                ChatClientLease? routerLease = null;

                // RAG Phase 5 — FilteredDivination carries a pre-filtered top-K candidate list (hybrid
                // mode); FullGrimoire (disabled, or any Phase 5 fallback) passes null, which is
                // SemanticRouter's unchanged "use the full catalog" behavior.
                IReadOnlyList<SpellMetadata>? candidates = routingDecision.Mode == SpellRoutingDecisionMode.FilteredDivination
                    ? routingDecision.Candidates
                    : null;

                try
                {
                    if (settings.Value.ResolveIntelligence().UseFastModelForSpellRouting
                        && !string.IsNullOrWhiteSpace(settings.Value.FastModel))
                    {
                        routerLease = await chatClientFactory
                            .ResolveClientAsync(settings.Value.FastModel.Trim(), cancellationToken)
                            .ConfigureAwait(false);

                        routerClient = routerLease.ChatClient;
                    }

                    SemanticSpellRoutingResult? routingResult = await SemanticRouter
                        .DetermineActiveSpellAsync(
                            routerClient,
                            semanticProbe,
                            spellMetadata,
                            spellPreflight,
                            routerTemperature,
                            cancellationToken,
                            logger,
                            candidates,
                            ModelCallExecutor,
                            new ModelCallContext(
                                routerLease?.Provider ?? mainProvider,
                                routerLease?.ResolvedModel ?? mainModel,
                                ReservedAnswerTokens: SemanticRouter.ReservedAnswerTokens,
                                ReservedReasoningTokens: 0,
                                PromptCachePlan: PromptCachePlan.NonCacheable(
                                    (routerLease?.Provider ?? mainProvider).Name,
                                    routerLease?.ResolvedModel ?? mainModel,
                                    PromptCacheSemanticNamespace.SpellRouting,
                                    PromptCacheEligibility.NonCacheable,
                                    PromptCacheNonEligibilityReason.AuxiliaryPurpose)))
                        .ConfigureAwait(false);

                    matchedMetadata = routingResult?.Spell;

                    routerEntities = routingResult?.Entities ?? Array.Empty<string>();

                    (string routingProvider, string routingModel) = ResolveAuxiliaryAccountingIdentity(
                        routerLease?.Provider.Name,
                        routerLease?.ResolvedModel,
                        mainProvider.Name,
                        mainModel);

                    await TryRecordAuxiliaryUsageAsync(
                            routingResult?.Usage,
                            BillableOperationType.Routing,
                            purpose: "routing",
                            provider: routingProvider,
                            model: routingModel)
                        .ConfigureAwait(false);
                }
                finally
                {
                    routerLease?.Dispose();
                }
            }
        }

        if (matchedMetadata is null)
        {
            return Complete(
                routerEntities.Count == 0
                    ? null
                    : ResolvedSpell.EntitiesOnly(routerEntities));
        }

        ParsedSpell? activeSpell = await SpellScanner
            .LoadFullAsync(matchedMetadata, spellWorkspaceRoot, cancellationToken, maxSpellFileSizeBytes)
            .ConfigureAwait(false);

        if (activeSpell is null)
        {
            return Complete(
                routerEntities.Count == 0
                    ? null
                    : ResolvedSpell.EntitiesOnly(routerEntities));
        }

        ResolvedSpell resolved = await SpellDependencyResolver
            .ResolveAsync(
                activeSpell,
                spellWorkspaceRoot,
                maxSpellFileSizeBytes,
                cancellationToken,
                logger,
                spellMetadata)
            .ConfigureAwait(false);

        return Complete(resolved with { Entities = routerEntities });
    }

    /// <summary>
    /// Lexicon retrieval gate. Skips only true internal headless tasks (Campaign Logger
    /// summarization, Saga extraction) that set all three of <c>SkipSpellRouting</c>,
    /// <c>DisableMcpTools</c>, and <c>UnattendedMode</c>. User-facing turns — including
    /// <c>OverrideSpellName</c>, pure embedding spell routing, and no-spell paths — still retrieve
    /// Lexicon context via the fallback extractor when the router supplied no entities.
    /// </summary>
    private static bool ShouldUseLexiconForTurn(PingRequest request)
    {
        if (request.SkipSpellRouting && request.DisableMcpTools && request.UnattendedMode)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Best-effort Lexicon retrieval for the current inference turn. Uses router-extracted entities
    /// when present; otherwise probes the active scope before running <see cref="LexiconEntityExtractor"/>
    /// on the fast model (when configured). Operational failures are logged and contained;
    /// caller cancellation propagates. Returns null when disabled, gated out, empty, or no matches.
    /// </summary>
    private async Task<IReadOnlyList<LexiconEntryDto>?> RetrieveLexiconEntriesAsync(
        PingRequest request,
        IReadOnlyList<string> routerEntities,
        IChatClient chatClient,
        ProviderSettings mainProvider,
        string mainModel,
        ArcanumInvocationContext invocationContext,
        CancellationToken cancellationToken,
        RetrievalDiagnostics? diagnostics = null)
    {
        if (!settings.Value.ResolveIntelligence().EnableLexiconSystem)
        {
            diagnostics?.Set(RetrievalSource.Lexicon, RetrievalReason.Disabled);

            return null;
        }

        if (!ShouldUseLexiconForTurn(request))
        {
            diagnostics?.Set(RetrievalSource.Lexicon, RetrievalReason.NotRequested);

            return null;
        }

        // The tier resolved first is the turn's own Campaign, then the global one. With the gate off
        // this is the global tier alone, which is every match this surface has ever made.
        LexiconScope lexiconScope = MemoryScope
            .Resolve(
                settings.Value.Features.CampaignScopedMemory,
                invocationContext.Campaign?.CampaignId)
            .ToLexiconScope();

        IReadOnlyList<string> entities = routerEntities;

        if (entities.Count == 0)
        {
            // Unseen Servant injects Previous State into the kickoff user prompt and bypasses the
            // SemanticRouter via OverrideSpellName — skip a redundant LexiconEntityExtractor LLM call.
            if (request.UnattendedMode && !string.IsNullOrWhiteSpace(request.OverrideSpellName))
            {
                diagnostics?.Set(RetrievalSource.Lexicon, RetrievalReason.NotRequested);

                return null;
            }

            IChatClient extractorClient = chatClient;

            ChatClientLease? extractorLease = null;

            try
            {
                Result<bool> eligible = await lexiconService.HasEligibleEntriesAsync(lexiconScope, cancellationToken)
                    .ConfigureAwait(false);

                if (eligible.IsFailure)
                {
                    ReportRetrievalFailure(diagnostics, RetrievalSource.Lexicon, RetrievalStage.Eligibility);

                    return null;
                }

                if (!eligible.Value)
                {
                    diagnostics?.Set(RetrievalSource.Lexicon, RetrievalReason.NoEligibleEntries);

                    return null;
                }

                if (settings.Value.ResolveIntelligence().UseFastModelForSpellRouting
                    && !string.IsNullOrWhiteSpace(settings.Value.FastModel))
                {
                    extractorLease = await chatClientFactory
                        .ResolveClientAsync(settings.Value.FastModel.Trim(), cancellationToken)
                        .ConfigureAwait(false);

                    extractorClient = extractorLease.ChatClient;
                }

                TimeSpan preflight = TimeSpan.FromSeconds(
                    ArcanumSettingClamps.SemanticRouterPreflightTimeoutSeconds(
                        settings.Value.ResolveIntelligence().SemanticRouterPreflightTimeoutSeconds));

                (IReadOnlyList<string> extracted, UsageDetails? extractionUsage) = await LexiconEntityExtractor
                    .ExtractAsync(
                        extractorClient,
                        GetSemanticRouterUserProbe(request),
                        preflight,
                        cancellationToken,
                        logger,
                        ModelCallExecutor,
                        new ModelCallContext(
                            extractorLease?.Provider ?? mainProvider,
                            extractorLease?.ResolvedModel ?? mainModel,
                            ReservedAnswerTokens: LexiconEntityExtractor.ReservedAnswerTokens,
                            ReservedReasoningTokens: 0,
                            PromptCachePlan: PromptCachePlan.NonCacheable(
                                (extractorLease?.Provider ?? mainProvider).Name,
                                extractorLease?.ResolvedModel ?? mainModel,
                                PromptCacheSemanticNamespace.Main,
                                PromptCacheEligibility.NonCacheable,
                                PromptCacheNonEligibilityReason.AuxiliaryPurpose)))
                    .ConfigureAwait(false);

                entities = extracted;

                (string extractionProvider, string extractionModel) = ResolveAuxiliaryAccountingIdentity(
                    extractorLease?.Provider.Name,
                    extractorLease?.ResolvedModel,
                    mainProvider.Name,
                    mainModel);

                await TryRecordAuxiliaryUsageAsync(
                        extractionUsage,
                        BillableOperationType.Extraction,
                        purpose: "lexicon",
                        provider: extractionProvider,
                        model: extractionModel)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (
                ex is not OperationCanceledException
                && TurnAccountingAmbient.Current?.AccountingFailed != true)
            {
                ReportRetrievalFailure(diagnostics, RetrievalSource.Lexicon, RetrievalStage.EntityExtraction, ex);

                return null;
            }
            finally
            {
                extractorLease?.Dispose();
            }
        }

        if (entities.Count == 0)
        {
            diagnostics?.Set(RetrievalSource.Lexicon, RetrievalReason.NoEntities);

            return null;
        }

        int limit = ArcanumSettingClamps.LexiconMaxMatchedEntries(
            settings.Value.ResolveIntelligence().LexiconMaxMatchedEntries);

        Result<IReadOnlyList<LexiconEntryDto>> match = await lexiconService
            .MatchEntitiesAsync(entities, limit, lexiconScope, cancellationToken)
            .ConfigureAwait(false);

        if (match.IsFailure)
        {
            ReportRetrievalFailure(diagnostics, RetrievalSource.Lexicon, RetrievalStage.Matching);

            return null;
        }

        diagnostics?.Set(RetrievalSource.Lexicon, match.Value.Count == 0 ? RetrievalReason.NoHits : RetrievalReason.Retrieved);

        return match.Value.Count == 0 ? null : match.Value;
    }

    private static string GetSemanticRouterUserProbe(PingRequest request)
    {
        if (!InferenceContextBuilder.HasStatelessMessages(request))
        {
            return request.Prompt;
        }

        IReadOnlyList<CoreChatMessage> msgs = request.StatelessMessages!;

        for (int i = msgs.Count - 1; i >= 0; i--)
        {
            CoreChatMessage m = msgs[i];

            if (string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(m.Content))
            {
                return m.Content;
            }
        }

        for (int i = msgs.Count - 1; i >= 0; i--)
        {
            if (!string.IsNullOrEmpty(msgs[i].Content))
            {
                return msgs[i].Content;
            }
        }

        return "\u200b";
    }

    /// <summary>
    /// RAG Phases 3-4 — embeds the current turn's probe prompt at most once, shared between
    /// <see cref="RetrieveSemanticContextAsync"/> (Phase 3) and <see cref="RetrieveSagaMemoriesAsync"/>
    /// (Phase 4) so a single turn never pays for the same embedding twice. Returns <c>null</c> when
    /// neither feature needs an embedding this turn (both disabled), or when embedding fails for any
    /// reason — callers treat <c>null</c> as "skip RAG retrieval for this turn", never as an error.
    /// </summary>
    private async Task<Embedding<float>?> ResolveRagQueryEmbeddingAsync(PingRequest request, bool tapestryEligible, CancellationToken cancellationToken, RetrievalDiagnostics? diagnostics = null,
        SemanticSpellRouter.QueryEmbeddingHandoff? routingQuery = null)
    {
        if (SubagentExecutionAmbient.IsIsolated)
        {
            if (diagnostics is not null) diagnostics.QueryUnavailableReason = RetrievalReason.NoAuthority;

            return null;
        }

        EmbeddingSettings embeddings = settings.Value.ResolveEmbeddings();

        bool needsCodebaseEmbedding = embeddings.Enabled
            && embeddings.CodebaseRetrievalEnabled
            && !string.IsNullOrWhiteSpace(request.WorkingDirectory);

        bool needsSagaEmbedding = embeddings.Enabled && embeddings.SagaEnabled;

        bool needsAttachmentEmbedding = embeddings.Enabled
            && embeddings.AttachmentRetrievalEnabled
            && request.SessionId is not null;

        bool needsTapestryEmbedding = tapestryEligible && embeddings.Enabled
            && embeddings.TapestryEnabled
            && (!string.IsNullOrWhiteSpace(request.WorkingDirectory) || request.SessionId is not null);

        if (!needsCodebaseEmbedding
            && !needsSagaEmbedding
            && !needsAttachmentEmbedding
            && !needsTapestryEmbedding)
        {
            return null;
        }

        return await EmbedQueryAsync(GetSemanticRouterUserProbe(request), cancellationToken, diagnostics, routingQuery).ConfigureAwait(false);
    }

    /// <summary>
    /// Embeds <paramref name="prompt"/> via The Weave. Never throws for expected failure modes (provider
    /// unavailable, embedding call failure) — returns <c>null</c> instead. Actual failures produce one
    /// content-free Warning per logical turn; expected skips do not report an outage.
    /// </summary>
    private async Task<Embedding<float>?> EmbedQueryAsync(string prompt, CancellationToken cancellationToken, RetrievalDiagnostics? diagnostics,
        SemanticSpellRouter.QueryEmbeddingHandoff? routingQuery)
    {
        bool invoked = false;

        EmbeddingProvenance? provenance = null;

        string outcome = "The shared retrieval embedding is unavailable; it was not invoked.";

        try
        {
            if (!weaveService.IsAvailable) return null;

            if (routingQuery is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (semanticSpellRouter.TryReuseQueryEmbedding(routingQuery, prompt, settings.Value.ResolveEmbeddings(), out Embedding<float>? reused))
                {
                    provenance = routingQuery.Provenance;

                    outcome = "The shared retrieval embedding reuses the successful routing query; no additional provider invocation or token usage was recorded.";

                    return reused;
                }
            }

            invoked = true;

            Result<Embedding<float>> embedResult = await weaveService.EmbedAsync(prompt, cancellationToken).ConfigureAwait(false);

            if (embedResult.IsFailure)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (weaveService is WeaveService owner && owner.OwnsDisabledBeforeGenerationResult(embedResult))
                {
                    if (diagnostics is not null) diagnostics.QueryUnavailableReason = RetrievalReason.EmbeddingUnavailable;

                    outcome = "The shared retrieval embedding call was disabled or incomplete before generation; token usage is unknown.";

                    return null;
                }

                if (diagnostics is not null) diagnostics.QueryUnavailableReason = RetrievalReason.EmbeddingFailed;

                outcome = "The shared retrieval embedding was invoked and failed; token usage is unknown.";

                ReportRetrievalFailure(diagnostics, RetrievalSource.QueryEmbedding, RetrievalStage.Embedding);

                return null;
            }

            if (embedResult.Value.AdditionalProperties?.TryGetValue(EmbeddingProvenance.MetadataKey, out object? value) == true)
            {
                provenance = value as EmbeddingProvenance;
            }

            outcome = "The shared retrieval embedding succeeded; this provider does not report token usage.";

            return embedResult.Value;
        }
        catch (ProviderWorkDeferredException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "The shared retrieval embedding was cancelled; token usage is unknown.";

            throw;
        }
        catch (Exception ex)
        {
            if (diagnostics is not null) diagnostics.QueryUnavailableReason = RetrievalReason.EmbeddingFailed;

            outcome = invoked
                ? "The shared retrieval embedding was invoked and failed; token usage is unknown."
                : "The shared retrieval embedding availability check failed; it was not invoked.";

            ReportRetrievalFailure(diagnostics, RetrievalSource.QueryEmbedding,
                invoked ? RetrievalStage.Embedding : RetrievalStage.Availability, ex);

            return null;
        }
        finally
        {
            PreviewAuxiliaryObserver.Value?.Invoke(new ContextPreviewAuxiliaryCall(
                "retrieval-embedding", invoked, provenance?.Provider, provenance?.Model, null,
                TokenEstimateClassification.Unknown, outcome));
        }
    }

    /// <summary>
    /// Retrieves semantically relevant workspace file chunks for the current turn's
    /// prompt, for injection into the system prompt (see <c>SystemPromptBuilder.Build</c>'s
    /// <c>semanticContext</c> parameter). Called from <see cref="RunInferenceAttemptAsync"/>
    /// before the system prompt is built.
    /// <paramref name="queryEmbedding"/> with <see cref="RetrieveSagaMemoriesAsync"/> (see
    /// <see cref="ResolveRagQueryEmbeddingAsync"/>) to avoid embedding the same prompt twice.
    ///
    /// Graceful degradation: returns <c>null</c> (never throws for expected failure modes) when the
    /// feature is disabled, <see cref="PingRequest.WorkingDirectory"/> is empty, the query embedding is
    /// unavailable, Divination fails, or no chunks are found above the similarity threshold — in every
    /// case the inference turn proceeds with an unchanged system prompt
    /// (<c>docs/Arcanum.DESIGN.md</c> §21.4).
    /// </summary>
    private async Task<SemanticContextChunk[]?> RetrieveSemanticContextAsync(
        PingRequest request,
        Embedding<float>? queryEmbedding,
        CancellationToken cancellationToken,
        RetrievalDiagnostics? diagnostics = null)
    {
        EmbeddingSettings embeddings = settings.Value.ResolveEmbeddings();

        if (!embeddings.Enabled || !embeddings.CodebaseRetrievalEnabled || string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            diagnostics?.Set(RetrievalSource.Workspace, !embeddings.Enabled || !embeddings.CodebaseRetrievalEnabled ? RetrievalReason.Disabled : RetrievalReason.NoWorkspace);

            return null;
        }

        // Resolve once through the indexing boundary: scheduler aliases share the first persisted
        // spelling, and both scoped ranking and every metadata join must use that exact key.
        string normalizedWorkingDirectory = request.WorkingDirectory;

        try
        {
            normalizedWorkingDirectory = Path.GetFullPath(request.WorkingDirectory.Trim());

            workspaceIndexingService.RegisterWorkspace(normalizedWorkingDirectory);

            normalizedWorkingDirectory = workspaceIndexingService.ResolveIndexedWorkspacePath(normalizedWorkingDirectory);
        }
        catch (ProviderWorkDeferredException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ReportRetrievalFailure(diagnostics, RetrievalSource.Workspace, RetrievalStage.Registration, ex);
        }

        if (queryEmbedding is not { } embedding)
        {
            diagnostics?.Set(RetrievalSource.Workspace, diagnostics.QueryUnavailableReason);

            return null;
        }

        RetrievalStage stage = RetrievalStage.Search;

        try
        {
            CodebaseEmbeddingSettings codebase = embeddings.Codebase ?? new CodebaseEmbeddingSettings();

            int maxChunks = ArcanumSettingClamps.EmbeddingsCodebaseMaxRetrievedChunks(codebase.MaxRetrievedChunks);

            float similarityThreshold = ArcanumSettingClamps.EmbeddingsSimilarityThreshold(embeddings.SimilarityThreshold);

            // Scoped to this workspace's chunks before ranking: an unscoped global KNN capped at
            // maxChunks could be dominated by another registered workspace's chunks, starving out
            // this workspace's genuinely-closest matches before the join below ever sees them.
            Result<DivinationResult[]> searchResult = await divinationService
                .SearchScopedAsync(
                    "workspace_file_embeddings",
                    "ChunkId",
                    "Embedding",
                    "workspace_file_chunks",
                    "ChunkId",
                    "WorkspacePath",
                    normalizedWorkingDirectory,
                    embedding,
                    maxChunks,
                    similarityThreshold,
                    cancellationToken)
                .ConfigureAwait(false);

            if (searchResult.IsFailure)
            {
                ReportRetrievalFailure(diagnostics, RetrievalSource.Workspace, RetrievalStage.Search);

                return null;
            }

            if (searchResult.Value.Length == 0)
            {
                diagnostics?.Set(RetrievalSource.Workspace, RetrievalReason.NoHits);

                return null;
            }

            stage = RetrievalStage.Materialization;

            SemanticContextChunk[] chunks = await JoinWorkspaceChunkMetadataAsync(
                db,
                searchResult.Value,
                normalizedWorkingDirectory,
                maxChunks,
                cancellationToken).ConfigureAwait(false);

            diagnostics?.Set(RetrievalSource.Workspace, chunks.Length == 0 ? RetrievalReason.NotMaterialized : RetrievalReason.Retrieved);

            return chunks.Length == 0 ? null : chunks;
        }
        catch (ProviderWorkDeferredException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ReportRetrievalFailure(diagnostics, RetrievalSource.Workspace, stage, ex);

            return null;
        }
    }

    /// <summary>
    /// Retrieves Saga memories relevant to the current turn's prompt, for injection into
    /// the system prompt (see <c>SystemPromptBuilder.Build</c>'s <c>sagaMemories</c> parameter). Called
    /// from <see cref="RunInferenceAttemptAsync"/>
    /// alongside <see cref="RetrieveSemanticContextAsync"/>, sharing the same
    /// <paramref name="queryEmbedding"/> (see <see cref="ResolveRagQueryEmbeddingAsync"/>).
    ///
    /// Graceful degradation: returns <c>null</c> (never throws for expected failure modes) when the
    /// feature is disabled, the query embedding is unavailable, Divination fails, or no memories are
    /// found above the similarity threshold — in every case the inference turn proceeds with an
    /// unchanged system prompt (<c>docs/Arcanum.DESIGN.md</c> §21.4).
    /// </summary>
    private async Task<SagaMemory[]?> RetrieveSagaMemoriesAsync(
        Embedding<float>? queryEmbedding,
        ArcanumInvocationContext invocationContext,
        CancellationToken cancellationToken,
        RetrievalDiagnostics? diagnostics = null)
    {
        EmbeddingSettings embeddings = settings.Value.ResolveEmbeddings();

        if (!embeddings.Enabled || !embeddings.SagaEnabled)
        {
            diagnostics?.Set(RetrievalSource.Saga, RetrievalReason.Disabled);

            return null;
        }

        if (queryEmbedding is not { } embedding)
        {
            diagnostics?.Set(RetrievalSource.Saga, diagnostics.QueryUnavailableReason);

            return null;
        }

        RetrievalStage stage = RetrievalStage.Search;

        try
        {
            int maxResults = ArcanumSettingClamps.EmbeddingsMaxResults(embeddings.MaxResults);

            float similarityThreshold = ArcanumSettingClamps.EmbeddingsSimilarityThreshold(embeddings.SimilarityThreshold);

            // The Campaign comes from the context the turn already resolved canonically, never from
            // anything the request carried: a caller that could name its own Campaign could read another
            // Campaign's memory by asking for it.
            Result<DivinationResult[]> searchResult = settings.Value.Features.CampaignScopedMemory
                ? await divinationService
                    .SearchCampaignScopedAsync(
                        SagaStorageKeys.EmbeddingTable,
                        SagaStorageKeys.EmbeddingKeyColumn,
                        SagaStorageKeys.EmbeddingColumn,
                        SagaStorageKeys.CampaignScope(invocationContext.Campaign?.CampaignId),
                        embedding,
                        maxResults,
                        similarityThreshold,
                        cancellationToken)
                    .ConfigureAwait(false)
                : await divinationService
                    .SearchAsync(
                        SagaStorageKeys.EmbeddingTable,
                        SagaStorageKeys.EmbeddingKeyColumn,
                        SagaStorageKeys.EmbeddingColumn,
                        embedding,
                        maxResults,
                        similarityThreshold,
                        cancellationToken)
                    .ConfigureAwait(false);

            if (searchResult.IsFailure)
            {
                ReportRetrievalFailure(diagnostics, RetrievalSource.Saga, RetrievalStage.Search);

                return null;
            }

            if (searchResult.Value.Length == 0)
            {
                diagnostics?.Set(RetrievalSource.Saga, RetrievalReason.NoHits);

                return null;
            }

            stage = RetrievalStage.Materialization;

            IReadOnlyDictionary<string, SagaMemoryDto> byId = await sagaMemoryStore
                .GetByIdsAsync(
                    [.. searchResult.Value.Select(static hit => hit.Id)],
                    cancellationToken)
                .ConfigureAwait(false);

            List<SagaMemory> memories = new(searchResult.Value.Length);

            foreach (DivinationResult hit in searchResult.Value)
            {
                if (byId.TryGetValue(hit.Id, out SagaMemoryDto? memory))
                {
                    memories.Add(
                        new SagaMemory(
                            memory.Content,
                            hit.Similarity,
                            memory.CreatedAt,
                            memory.AttachmentProvenance,
                            memory.UseCoordinate));
                }
            }

            diagnostics?.Set(RetrievalSource.Saga, memories.Count == 0 ? RetrievalReason.NotMaterialized : RetrievalReason.Retrieved);

            return memories.Count == 0 ? null : [.. memories];
        }
        catch (ProviderWorkDeferredException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ReportRetrievalFailure(diagnostics, RetrievalSource.Saga, stage, ex);

            return null;
        }
    }

    private SessionAttachmentRetrievedChunk[]? AcceptAttachmentRagMaterializations(
        ContextMaterializationLedger ledger,
        SessionAttachmentRetrievedChunk[]? chunks,
        ProviderSettings provider,
        string model)
    {
        if (chunks is not { Length: > 0 })
        {
            return null;
        }

        List<SessionAttachmentRetrievedChunk> accepted = [];

        foreach (SessionAttachmentRetrievedChunk chunk in chunks)
        {
            int bytes = Encoding.UTF8.GetByteCount(chunk.Content);

            ContextMaterializationEntry entry = ledger.Accept(
                new ContextMaterializationCandidate(
                    chunk.SessionId,
                    ContextMaterializationSourceKind.AttachmentRag,
                    chunk.AttachmentId.ToString("N"),
                    chunk.Version.ToString(CultureInfo.InvariantCulture),
                    chunk.Version,
                    new ContextMaterializationRange(chunk.CharacterStart, chunk.CharacterEnd),
                    ContextMaterializationOrigin.Semantic,
                    chunk.OriginalFileName,
                    chunk.ContentSha256,
                    ModelTokenEstimator.EstimateText(provider, model, chunk.Content).TokenCount,
                    bytes,
                    ContextMaterializationTrust.UntrustedData)
                {
                    AttachmentProvenance = new AttachmentMemoryProvenance(
                        chunk.SessionId,
                        chunk.AttachmentId,
                        chunk.LogicalKey,
                        chunk.Version,
                        chunk.ContentSha256,
                        DateTimeOffset.UtcNow,
                        "SessionAttachmentRag",
                        AttachmentSourceAvailability.Available),
                },
                materialized: true);

            if (entry.Accepted)
            {
                _ = ledger.TryMarkInjected(entry.Identity, providerRound: 0);

                accepted.Add(chunk);
            }
        }

        return accepted.Count == 0 ? null : [.. accepted];
    }

    private static AttachmentMemoryProvenance BuildAttachmentMemoryProvenance(
        SessionAttachmentRecord record) =>
        new(
            record.SessionId ?? Guid.Empty,
            record.Id,
            record.LogicalKey,
            record.Version,
            record.ContentSha256,
            DateTimeOffset.UtcNow,
            record.Source?.Kind.ToString() ?? AttachmentSourceKind.SnapshotOnly.ToString(),
            AttachmentSourceAvailability.Available);

    /// <summary>
    /// The scopes a turn's Tapestry retrieval reads: the working directory's workspace tree and the
    /// session's attachment and history trees, each subject to its participation flag.
    /// </summary>
    internal static List<TapestryScope> BuildTapestryScopes(
        PingRequest request,
        TapestryEmbeddingSettings tapestry,
        IWorkspaceIndexingService workspaceIndexing)
    {
        List<TapestryScope> scopes = [];

        if (tapestry.WorkspaceTreesEnabled && !string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            // Resolve through the indexing boundary, as codebase retrieval does: scheduler aliases share
            // the first persisted spelling, and the Tapestry is keyed by that exact spelling.
            scopes.Add(new TapestryScope(
                TapestryScopeKind.Workspace,
                workspaceIndexing.ResolveIndexedWorkspacePath(
                    Path.GetFullPath(request.WorkingDirectory.Trim()))));
        }

        if (request.SessionId is { } sessionId)
        {
            // Each kind is keyed by the spelling of the corpus it was woven from, and the two corpora
            // disagree about how one Session is spelled, so the spelling lives with the scope rather
            // than being rendered here.
            if (tapestry.SessionAttachmentTreesEnabled)
            {
                scopes.Add(TapestryScope.ForSessionAttachment(sessionId));
            }

            if (tapestry.SessionTreesEnabled)
            {
                scopes.Add(TapestryScope.ForSession(sessionId));
            }
        }

        return scopes;
    }

    /// <summary>
    /// Retrieves hierarchical context from The Tapestry (DESIGN §21.11) for injection under
    /// <c>### Hierarchical Context (The Tapestry)</c>. Reuses the turn's single query embedding
    /// (see <see cref="ResolveRagQueryEmbeddingAsync"/>) and reads <b>only</b> each scope's current
    /// complete generation — nodes from an incomplete or superseded generation are never mixed in.
    ///
    /// Every scope the turn can see is queried: the working directory's workspace tree, and the
    /// session's attachment and history trees. Results are ranked together, redundant
    /// ancestor/descendant coverage is suppressed, and the remainder is bounded by the Tapestry's own
    /// node/byte/token limits.
    ///
    /// Graceful degradation: returns <c>null</c> (never throws for expected failure modes) when the
    /// feature is disabled, no generation is published, the query embedding is unavailable, or
    /// typed retrieval refuses — the turn proceeds with an unchanged system prompt (§21.4).
    /// </summary>
    internal async Task<TapestryRetrievedNode[]?> RetrieveTapestryContextAsync(
        PingRequest request, ArcanumInvocationContext invocation, Embedding<float>? queryEmbedding,
        ProviderSettings provider, string model, CancellationToken cancellationToken) =>
        await RetrieveAuthorizedTapestryAsync(
            await tapestryInvocationValidator.AuthorizeAsync(request, invocation, cancellationToken).ConfigureAwait(false),
            queryEmbedding, provider, model, cancellationToken).ConfigureAwait(false);

    private async Task<TapestryRetrievedNode[]?> RetrieveAuthorizedTapestryAsync(
        TapestryInvocationSelection? selection, Embedding<float>? queryEmbedding,
        ProviderSettings provider, string model, CancellationToken cancellationToken, RetrievalDiagnostics? diagnostics = null)
    {
        if (selection is null)
        {
            diagnostics?.Set(RetrievalSource.Tapestry, settings.Value.ResolveEmbeddings() is { Enabled: true, TapestryEnabled: true } ? RetrievalReason.NoAuthority : RetrievalReason.Disabled);

            return null;
        }

        if (queryEmbedding is not { } embedding)
        {
            diagnostics?.Set(RetrievalSource.Tapestry, diagnostics.QueryUnavailableReason);

            return null;
        }

        if (embedding.AdditionalProperties is null
            || !embedding.AdditionalProperties.TryGetValue(EmbeddingProvenance.MetadataKey, out object? value)
            || value is not EmbeddingProvenance provenance)
        {
            diagnostics?.Set(RetrievalSource.Tapestry, RetrievalReason.MissingProvenance);

            return null;
        }

        EmbeddingSettings embeddings = settings.Value.ResolveEmbeddings();

        TapestryEmbeddingSettings tapestry = embeddings.Tapestry;

        int target = ArcanumSettingClamps.EmbeddingsTapestryTargetChildrenPerSummary(tapestry.TargetChildrenPerSummary);

        TapestryRetrievalIdentity identity = new(provenance.Identity, embedding.Vector.Length,
            new(ArcanumSettingClamps.EmbeddingsTapestryMaxTreeDepth(tapestry.MaxTreeDepth), target,
                Math.Max(target, ArcanumSettingClamps.EmbeddingsTapestryMaxChildrenPerSummary(tapestry.MaxChildrenPerSummary)),
                ArcanumSettingClamps.EmbeddingsTapestryMaxClustersPerLayer(tapestry.MaxClustersPerLayer),
                ArcanumSettingClamps.EmbeddingsTapestryMaxSummaryTokens(tapestry.MaxSummaryTokens)));

        try
        {
            var result = await tapestryRetriever.RetrieveAsync(new(selection.Scopes, embedding.Vector.ToArray(), identity,
                tapestry.RetrievalMode, ArcanumSettingClamps.EmbeddingsTapestryMaxRetrievedNodes(tapestry.MaxRetrievedNodes),
                ArcanumSettingClamps.EmbeddingsTapestryMaxRetrievedBytes(tapestry.MaxRetrievedBytes),
                ArcanumSettingClamps.EmbeddingsTapestryMaxRetrievedTokens(tapestry.MaxRetrievedTokens),
                ArcanumSettingClamps.EmbeddingsSimilarityThreshold(embeddings.SimilarityThreshold), provider, model),
                cancellationToken).ConfigureAwait(false);

            if (result.IsFailure)
            {
                ReportRetrievalFailure(diagnostics, RetrievalSource.Tapestry, RetrievalStage.Search);

                return null;
            }

            diagnostics?.Set(RetrievalSource.Tapestry, result.Value.Count == 0 ? RetrievalReason.NoHits : RetrievalReason.Retrieved);

            return result.Value.Count > 0 ? [.. result.Value] : null;
        }
        catch (ProviderWorkDeferredException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            ReportRetrievalFailure(diagnostics, RetrievalSource.Tapestry, RetrievalStage.Search, ex);

            return null;
        }
    }

    /// <summary>
    /// Admits retrieved Tapestry nodes through the per-turn ledger as a distinct source kind, so they
    /// share dedupe, inject-once, and the documented eviction priority with every other context
    /// source. Identity is generation-scoped node identity plus content hash, so the same node can
    /// never be injected twice and an exact-content match with a raw leaf already in the ledger is
    /// rejected as a duplicate.
    /// </summary>
    private TapestryContextNode[]? AcceptTapestryMaterializations(
        ContextMaterializationLedger ledger,
        TapestryRetrievedNode[]? nodes,
        ProviderSettings provider,
        string model,
        Guid? sessionId)
    {
        if (nodes is not { Length: > 0 })
        {
            return null;
        }

        List<TapestryContextNode> accepted = [];

        foreach (TapestryRetrievedNode node in nodes)
        {
            ContextMaterializationEntry entry = ledger.Accept(
                new ContextMaterializationCandidate(
                    // A workspace tree is installation-scoped rather than session-scoped, so only
                    // session-scoped trees carry a session id into the ledger's session gate.
                    node.ScopeKind == TapestryScopeKind.Workspace ? null : sessionId,
                    ContextMaterializationSourceKind.TapestryMemory,
                    $"{node.GenerationId}\u001f{node.NodeId}",
                    node.ContentHash,
                    VersionOrdinal: null,
                    ContextMaterializationRange.Whole,
                    ContextMaterializationOrigin.Semantic,
                    node.SourceLabel,
                    node.ContentHash,
                    ModelTokenEstimator.EstimateText(provider, model, node.Content).TokenCount,
                    Encoding.UTF8.GetByteCount(node.Content),
                    ContextMaterializationTrust.UntrustedData),
                materialized: true);

            if (entry.Accepted)
            {
                _ = ledger.TryMarkInjected(entry.Identity, providerRound: 0);

                accepted.Add(new TapestryContextNode(
                    DescribeTapestryScope(node),
                    node.SourceLabel,
                    node.Layer,
                    node.NodeKind == TapestryNodeKind.Summary,
                    node.DescendantLeafCount,
                    node.ContentHash,
                    node.Similarity,
                    node.Content));
            }
        }

        return accepted.Count == 0 ? null : [.. accepted];
    }

    /// <summary>
    /// A short, non-sensitive scope label for the prompt. A workspace tree reports only its leaf
    /// directory name, and session-scoped trees report their kind — neither leaks a host path or a
    /// session identifier into the model's context.
    /// </summary>
    private static string DescribeTapestryScope(TapestryRetrievedNode node) =>
        TapestryScope.DescribeForModel(node.ScopeKind, node.ScopeId);

    private SemanticContextChunk[]? AcceptWorkspaceRagMaterializations(
        ContextMaterializationLedger ledger,
        SemanticContextChunk[]? chunks,
        ProviderSettings provider,
        string model,
        Guid? sessionId)
    {
        if (chunks is not { Length: > 0 })
        {
            return null;
        }

        List<SemanticContextChunk> accepted = [];

        foreach (SemanticContextChunk chunk in chunks)
        {
            string hash = ComputeContentHash(chunk.Content);

            ContextMaterializationEntry entry = ledger.Accept(
                new ContextMaterializationCandidate(
                    sessionId,
                    ContextMaterializationSourceKind.WorkspaceRag,
                    $"{chunk.RelativePath}\u001f{chunk.ChunkIndex.ToString(CultureInfo.InvariantCulture)}",
                    hash,
                    VersionOrdinal: null,
                    new ContextMaterializationRange(chunk.ChunkIndex, chunk.ChunkIndex),
                    ContextMaterializationOrigin.Semantic,
                    chunk.RelativePath,
                    hash,
                    ModelTokenEstimator.EstimateText(provider, model, chunk.Content).TokenCount,
                    Encoding.UTF8.GetByteCount(chunk.Content),
                    ContextMaterializationTrust.UntrustedData),
                materialized: true);

            if (entry.Accepted)
            {
                _ = ledger.TryMarkInjected(entry.Identity, providerRound: 0);

                accepted.Add(chunk);
            }
        }

        return accepted.Count == 0 ? null : [.. accepted];
    }

    private SagaMemory[]? AcceptSagaMaterializations(
        ContextMaterializationLedger ledger,
        SagaMemory[]? memories,
        ProviderSettings provider,
        string model,
        Guid? sessionId)
    {
        if (memories is not { Length: > 0 })
        {
            return null;
        }

        List<SagaMemory> accepted = [];

        foreach (SagaMemory memory in memories)
        {
            string hash = ComputeContentHash(memory.Content);

            SagaUseCoordinate? coordinate = settings.Value.Features.LongRest ? memory.UseCoordinate : null;

            ContextMaterializationEntry entry = ledger.Accept(
                new ContextMaterializationCandidate(
                    sessionId,
                    ContextMaterializationSourceKind.SagaMemory,
                    coordinate?.MemoryId ?? hash,
                    coordinate?.VersionId ?? hash,
                    VersionOrdinal: null,
                    ContextMaterializationRange.Whole,
                    ContextMaterializationOrigin.Semantic,
                    "Saga memory",
                    hash,
                    ModelTokenEstimator.EstimateText(provider, model, memory.Content).TokenCount,
                    Encoding.UTF8.GetByteCount(memory.Content),
                    ContextMaterializationTrust.UntrustedData),
                materialized: true);

            if (entry.Accepted)
            {
                _ = ledger.TryMarkInjected(entry.Identity, providerRound: 0);

                accepted.Add(memory);
            }
        }

        return accepted.Count == 0 ? null : [.. accepted];
    }

    private static string ComputeContentHash(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private static bool RemoveAttachmentRagChunk(
        ref SessionAttachmentRetrievedChunk[]? chunks,
        ContextMaterializationEntry removed)
    {
        if (chunks is not { Length: > 0 })
        {
            return false;
        }

        int originalCount = chunks.Length;

        chunks = chunks
            .Where(
                chunk => !string.Equals(
                        chunk.AttachmentId.ToString("N"),
                        removed.Identity.SourceId,
                        StringComparison.Ordinal)
                    || !string.Equals(
                        chunk.Version.ToString(CultureInfo.InvariantCulture),
                        removed.Identity.VersionOrContentHash,
                        StringComparison.Ordinal)
                    || new ContextMaterializationRange(
                        chunk.CharacterStart,
                        chunk.CharacterEnd) != removed.Identity.Range)
            .ToArray();

        if (chunks.Length == 0)
        {
            chunks = null;
        }

        return chunks?.Length != originalCount;
    }

    private static bool PruneSuppressedAttachmentRag(
        ref SessionAttachmentRetrievedChunk[]? chunks,
        ContextMaterializationLedger ledger)
    {
        if (chunks is not { Length: > 0 })
        {
            return false;
        }

        int originalCount = chunks.Length;

        chunks = chunks
            .Where(
                chunk => ledger.Contains(
                    new ContextMaterializationIdentity(
                        ContextMaterializationSourceKind.AttachmentRag,
                        chunk.AttachmentId.ToString("N"),
                        chunk.Version.ToString(CultureInfo.InvariantCulture),
                        new ContextMaterializationRange(
                            chunk.CharacterStart,
                            chunk.CharacterEnd))))
            .ToArray();

        if (chunks.Length == 0)
        {
            chunks = null;
        }

        return chunks?.Length != originalCount;
    }

    private static bool PruneSuppressedWorkspaceRag(
        ref SemanticContextChunk[]? chunks,
        ContextMaterializationLedger ledger)
    {
        if (chunks is not { Length: > 0 })
        {
            return false;
        }

        int originalCount = chunks.Length;

        chunks = chunks
            .Where(
                chunk =>
                {
                    string hash = ComputeContentHash(chunk.Content);

                    return ledger.Contains(
                        new ContextMaterializationIdentity(
                            ContextMaterializationSourceKind.WorkspaceRag,
                            $"{chunk.RelativePath}\u001f{chunk.ChunkIndex.ToString(CultureInfo.InvariantCulture)}",
                            hash,
                            new ContextMaterializationRange(
                                chunk.ChunkIndex,
                                chunk.ChunkIndex)));
                })
            .ToArray();

        if (chunks.Length == 0)
        {
            chunks = null;
        }

        return chunks?.Length != originalCount;
    }

    private static bool RemoveWorkspaceRagChunk(
        ref SemanticContextChunk[]? chunks,
        ContextMaterializationEntry removed)
    {
        if (chunks is not { Length: > 0 })
        {
            return false;
        }

        int originalCount = chunks.Length;

        chunks = chunks
            .Where(chunk => !string.Equals(
                ComputeContentHash(chunk.Content),
                removed.ContentHash,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (chunks.Length == 0)
        {
            chunks = null;
        }

        return chunks?.Length != originalCount;
    }

    /// <summary>
    /// Drops an evicted Tapestry node from the rendered prompt. Matching is by content hash, which is
    /// exactly the ledger identity's hash component, so an eviction can never leave the node visible
    /// in the prompt while the ledger believes it was removed.
    /// </summary>
    private static bool RemoveTapestryNode(
        ref TapestryContextNode[]? nodes,
        ContextMaterializationEntry removed)
    {
        if (nodes is not { Length: > 0 })
        {
            return false;
        }

        int originalCount = nodes.Length;

        nodes = [.. nodes.Where(node => !string.Equals(
            node.ContentHash,
            removed.ContentHash,
            StringComparison.OrdinalIgnoreCase))];

        if (nodes.Length == 0)
        {
            nodes = null;
        }

        return nodes?.Length != originalCount;
    }

    private static bool RemoveSagaMemory(
        ref SagaMemory[]? memories,
        ContextMaterializationEntry removed)
    {
        if (memories is not { Length: > 0 })
        {
            return false;
        }

        int originalCount = memories.Length;

        memories = memories
            .Where(memory => !string.Equals(
                ComputeContentHash(memory.Content),
                removed.ContentHash,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (memories.Length == 0)
        {
            memories = null;
        }

        return memories?.Length != originalCount;
    }

    private async Task<SessionAttachmentRetrievedChunk[]?> RetrieveSessionAttachmentContextAsync(
        PingRequest request,
        Embedding<float>? queryEmbedding,
        CancellationToken cancellationToken,
        RetrievalDiagnostics? diagnostics = null)
    {
        EmbeddingSettings embeddings = settings.Value.ResolveEmbeddings();

        if (!embeddings.Enabled || !embeddings.AttachmentRetrievalEnabled)
        {
            diagnostics?.Set(RetrievalSource.Attachment, RetrievalReason.Disabled);

            return null;
        }

        if (request.SessionId is not { } sessionId)
        {
            diagnostics?.Set(RetrievalSource.Attachment, RetrievalReason.NoSession);

            return null;
        }

        if (queryEmbedding is null || sessionAttachmentRetrieval is null)
        {
            diagnostics?.Set(RetrievalSource.Attachment, sessionAttachmentRetrieval is null ? RetrievalReason.NoService : diagnostics.QueryUnavailableReason);

            return null;
        }

        try
        {
            SessionAttachmentRetrievedChunk[] chunks = await sessionAttachmentRetrieval.SearchAsync(
                sessionId,
                queryEmbedding,
                includeHistorical: false,
                cancellationToken).ConfigureAwait(false);

            diagnostics?.Set(RetrievalSource.Attachment, chunks.Length == 0 ? RetrievalReason.NoHits : RetrievalReason.Retrieved);

            return chunks.Length == 0 ? null : chunks;
        }
        catch (ProviderWorkDeferredException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ReportRetrievalFailure(diagnostics, RetrievalSource.Attachment, RetrievalStage.Search, ex);

            return null;
        }
    }

    /// <summary>
    /// Joins Divination hits (ChunkId + similarity) against <c>workspace_file_chunks</c>, scoped to
    /// <paramref name="workspacePath"/>, to populate the retrieved chunk's file path/index/content, and
    /// computes <see cref="SemanticContextChunk.TotalChunks"/> per file.
    /// </summary>
    private async Task<SemanticContextChunk[]> JoinWorkspaceChunkMetadataAsync(
        ArcanumDbContext db,
        DivinationResult[] hits,
        string workspacePath,
        int maxChunks,
        CancellationToken cancellationToken)
    {
        Dictionary<string, float> similarityByChunkId = new(StringComparer.Ordinal);

        foreach (DivinationResult hit in hits)
        {
            similarityByChunkId[hit.Id] = hit.Similarity;
        }

        if (db.Database.GetDbConnection() is not SqliteConnection scopedConnection)
        {
            throw new InvalidOperationException("The Grimoire requires a SQLCipher connection.");
        }

        IGrimoireOrdinaryConnectionFactory connections = _ordinaryConnections
            ?? throw new InvalidOperationException("Ordinary Grimoire connection admission is not configured.");

        Result<IGrimoireOrdinaryConnectionLease> acquired = await connections
            .AcquireScopedAsync(
                scopedConnection,
                CovenantSqliteConnectionMode.ReadOnly,
                cancellationToken)
            .ConfigureAwait(false);

        if (acquired.IsFailure)
        {
            throw GrimoireConnectionUnavailableException.FromError(acquired.Error);
        }

        await using IGrimoireOrdinaryConnectionLease lease = acquired.Value;

        DbConnection connection = lease.Connection;

        List<(string ChunkId, string RelativePath, int ChunkIndex, string Content)> rows = [];

        await using (DbCommand cmd = connection.CreateCommand())
        {
            StringBuilder sql = new(
                """
                SELECT "ChunkId", "RelativePath", "ChunkIndex", "Content"
                FROM "workspace_file_chunks"
                WHERE "WorkspacePath" = @workspacePath AND "ChunkId" IN (
                """);

            AddParameter(cmd, "@workspacePath", workspacePath);

            for (int i = 0; i < hits.Length; i++)
            {
                if (i > 0)
                {
                    sql.Append(", ");
                }

                string paramName = $"@id{i.ToString(CultureInfo.InvariantCulture)}";

                sql.Append(paramName);

                AddParameter(cmd, paramName, hits[i].Id);
            }

            sql.Append(')');

            cmd.CommandText = sql.ToString();

            await using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3)));
            }
        }

        if (rows.Count == 0)
        {
            return [];
        }

        Dictionary<string, int> totalChunksByPath = await GetTotalChunksByPathAsync(
            connection,
            workspacePath,
            rows.Select(static r => r.RelativePath).Distinct(StringComparer.Ordinal),
            cancellationToken).ConfigureAwait(false);

        return rows
            .Select(r => new SemanticContextChunk(
                r.RelativePath,
                r.ChunkIndex,
                totalChunksByPath.GetValueOrDefault(r.RelativePath, 1),
                similarityByChunkId.GetValueOrDefault(r.ChunkId, 0f),
                r.Content))
            .OrderByDescending(static c => c.Similarity)
            .Take(maxChunks)
            .ToArray();
    }

    private static async Task<Dictionary<string, int>> GetTotalChunksByPathAsync(
        DbConnection connection,
        string workspacePath,
        IEnumerable<string> relativePaths,
        CancellationToken cancellationToken)
    {
        List<string> paths = [.. relativePaths];

        Dictionary<string, int> result = new(StringComparer.Ordinal);

        if (paths.Count == 0)
        {
            return result;
        }

        await using DbCommand cmd = connection.CreateCommand();

        StringBuilder sql = new(
            """
            SELECT "RelativePath", COUNT(*)
            FROM "workspace_file_chunks"
            WHERE "WorkspacePath" = @workspacePath AND "RelativePath" IN (
            """);

        AddParameter(cmd, "@workspacePath", workspacePath);

        for (int i = 0; i < paths.Count; i++)
        {
            if (i > 0)
            {
                sql.Append(", ");
            }

            string paramName = $"@path{i.ToString(CultureInfo.InvariantCulture)}";

            sql.Append(paramName);

            AddParameter(cmd, paramName, paths[i]);
        }

        sql.Append(") GROUP BY \"RelativePath\"");

        cmd.CommandText = sql.ToString();

        await using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result[reader.GetString(0)] = reader.GetInt32(1);
        }

        await GrimoireScopedConsumerTestSeam
            .PauseAsync(
                "WizardIntelligenceProvider.GetTotalChunksByPathAsync",
                GrimoireScopedConsumerFinalUseKind.ReaderMaterialized,
                result.Count,
                cancellationToken)
            .ConfigureAwait(false);

        return result;
    }

    private static void AddParameter(DbCommand cmd, string name, object value)
    {
        DbParameter parameter = cmd.CreateParameter();

        parameter.ParameterName = name;

        parameter.Value = value;

        cmd.Parameters.Add(parameter);
    }

    private static bool TryResolveOverrideSpellMetadata(
        string? overrideSpellName,
        IReadOnlyList<SpellMetadata> spells,
        out SpellMetadata? matched)
    {
        matched = null;

        if (string.IsNullOrWhiteSpace(overrideSpellName))
        {
            return false;
        }

        string needle = overrideSpellName.Trim();

        for (int i = 0; i < spells.Count; i++)
        {
            SpellMetadata spell = spells[i];

            if (string.Equals(spell.Name, needle, StringComparison.OrdinalIgnoreCase))
            {
                matched = spell;

                return true;
            }

            string? directoryPath = Path.GetDirectoryName(spell.FilePath);

            string leaf = GetSpellDirectoryLeafName(directoryPath ?? string.Empty);

            if (string.Equals(leaf, needle, StringComparison.OrdinalIgnoreCase))
            {
                matched = spell;

                return true;
            }
        }

        return false;
    }

    private static string GetSpellDirectoryLeafName(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return string.Empty;
        }

        try
        {
            string trimmed = directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            return Path.GetFileName(trimmed);
        }
        catch (ArgumentException)
        {
            return string.Empty;
        }
    }

    private async Task<List<AITool>> BuildToolSetWithMcpAsync(
        PingRequest request,
        ResolvedSpell? resolvedSpell,
        Guid? sessionIdForTurn,
        Guid? assistantEntryIdForTurn,
        CancellationToken cancellationToken,
        List<ContextPreviewTool>? previewExclusions = null,
        MemoryDelegationRootBinding? memoryDelegation = null,
        ArcanumInvocationContext? recallInvocation = null,
        CovenantTurnScope? recallTurn = null,
        GuildOperatorWorkspaceWrite? workspaceWrite = null)
    {
        if (request.DisableAllTools)
        {
            return [];
        }

        string workingDirectory = workspaceWrite?.WorkingDirectory ?? request.WorkingDirectory;

        ParsedSpell? activeSpell = resolvedSpell?.Primary;

        List<AITool> tools = [_localTimeTool, _systemInfoTool];

        if (recallInvocation is not null
            && ArcanumMemoryRecallTool.IsEligible(request, recallInvocation, settings.Value.Features.AgentMemoryRecall)
            && (activeSpell?.SkillMetadata?.DeclaredTools is not { Count: > 0 } recallDeclared
                || recallDeclared.Contains(ArcanumBuiltInToolNames.RecallMemory, StringComparer.OrdinalIgnoreCase))
            && serviceProvider?.GetService<IMemoryRecallCandidateReader>() is { } recallReader)
        {
            var recallSettings = serviceProvider.GetService<IOptionsMonitor<ArcanumSettings>>();

            tools.Add(new ArcanumMemoryRecallTool(recallReader, request, recallInvocation, recallTurn,
                settings.Value.Features.AgentMemoryRecall, settings.Value.Features.CampaignScopedMemory,
                (int)ArcanumSettingClamps.ToolOutputCapBytes(settings.Value.ResolveIntelligence().ToolOutputCapBytes),
                serviceProvider.GetRequiredService<ICovenantAuthoritySnapshotProvider>(),
                enabledNow: () => recallSettings?.CurrentValue.Features.AgentMemoryRecall ?? settings.Value.Features.AgentMemoryRecall));
        }

        if (subagentRunner is not null)
        {
            tools.Add(new ArcanumDelegateTaskTool(
                subagentRunner,
                request.Model,
                memoryDelegation));
        }

        List<string> scriptRoots = CollectScriptRoots(resolvedSpell);

        ArcanumEdition edition = ArcanumEnvironment.ResolveEdition(settings.Value.Edition);

        bool hostProcessToolsAllowed = HostProcessToolPolicy.AllowsUnrestrictedForegroundExecution
            || HostProcessToolPolicy.AreAllowed(edition);

        bool executeCommandAllowed = hostProcessToolsAllowed || HostProcessToolPolicy.AllowsSandboxedExecuteCommand(edition);

        if (scriptRoots.Count > 0 && hostProcessToolsAllowed)
        {
            long outputCap = ArcanumSettingClamps.ToolOutputCapBytes(
                settings.Value.ResolveIntelligence().ToolOutputCapBytes);

            // The SpellScript profile's ARCANUM_ prefix scrub only covers the derived default names.
            // Every credential variable an operator can rename — a provider key at MY_OPENAI_KEY, the
            // Comm Link webhook URL at TEAM_WEBHOOK_URL — has to travel with the tool by name, or the
            // spell script reads it straight out of its own environment. execute_command sources the
            // same list at its call site (ArcanumInternalToolServer.ExecuteCommand).
            IReadOnlyList<string> operatorDeclaredSecrets =
                FamiliarSecretEnvironmentNames.Collect(settings.Value);

            tools.Add(new ArcanumSpellScriptTool(
                scriptRoots,
                outputCap,
                logger,
                sanctumGuard,
                processResourceLimiter,
                workingDirectory,
                settings.Value.Security.AllowUnsandboxedToolChildren,
                settings.Value.Edition,
                operatorDeclaredSecrets));
        }

        IReadOnlyList<string>? declaredTools = activeSpell?.SkillMetadata?.DeclaredTools;

        bool unrestrictedWebTools = declaredTools is not { Count: > 0 };
        bool webSearchAttuned = unrestrictedWebTools
            || declaredTools!.Contains(
                ArcanumWebSearchTool.ToolName,
                StringComparer.OrdinalIgnoreCase);
        bool readUrlAttuned = unrestrictedWebTools
            || declaredTools!.Contains(
                ArcanumReadUrlTool.ToolName,
                StringComparer.OrdinalIgnoreCase)
            || declaredTools!.Contains(
                ArcanumBrowseWebTool.ToolName,
                StringComparer.OrdinalIgnoreCase);

        if (settings.Value.ResolveWebBrowsing().Enabled
            && webResearchProviderCatalog is not null)
        {
            if (webSearchAttuned)
            {
                tools.Add(
                    new ArcanumWebSearchTool(
                        webResearchProviderCatalog,
                        settings,
                        logger));
            }

            if (readUrlAttuned)
            {
                tools.Add(
                    new ArcanumReadUrlTool(
                        webResearchProviderCatalog,
                        settings,
                        logger));
            }
        }
        else if (settings.Value.ResolveWebBrowsing().Enabled && readUrlAttuned)
        {
            // Constructor compatibility for embedders that have not yet registered the
            // provider catalog. The production host always registers the native catalog.
            tools.Add(
                new ArcanumBrowseWebTool(
                    httpClientFactory,
                    settings,
                    logger,
                    TimeProvider.System,
                    new RetroDownfall.Arcanum.Infrastructure.Security.SystemDnsResolver()));
        }

        if (ShouldDisableMcpTools(request))
        {
            return FilterHostProcessTools(tools, hostProcessToolsAllowed);
        }

        IReadOnlyList<AITool> mcpTools = await mcpConnectionManager
            .GetAvailableToolsAsync(workingDirectory, cancellationToken)
            .ConfigureAwait(false);

        AttunementResult attunement = ArtifactAttunement.ApplyAttunement(
            mcpTools,
            declaredTools);

        if (attunement.Excluded.Count > 0)
        {
            logger.LogDebug(
                "Artifact Attunement: spell {Spell} restricted MCP toolset to {Allowed}/{Total}; excluded {Count}: {Names}",
                activeSpell?.Name ?? "(none)",
                attunement.Allowed.Count,
                mcpTools.Count,
                attunement.Excluded.Count,
                string.Join(", ", attunement.Excluded));

            if (previewExclusions is not null)

            {
                previewExclusions.AddRange(
                    attunement.Excluded.Select(
                        static name => new ContextPreviewTool(
                            name,

                            "mcp",

                            false,

                            "Excluded by active Spell tool attunement.")));
            }
        }

        AttachmentsSettings attachments = settings.Value.ResolveAttachments();

        bool advertiseAttachTool = attachments.Enabled
            && attachments.EnableModelAttachTool
            && (request.SessionId.HasValue || sessionIdForTurn.HasValue);

        bool advertiseApplyPatch =
            sessionIdForTurn is { } patchSessionId
            && patchSessionId != Guid.Empty
            && assistantEntryIdForTurn is { } patchAssistantEntryId
            && patchAssistantEntryId != Guid.Empty;

        foreach (AITool t in attunement.Allowed)
        {
            if (!advertiseAttachTool
                && t.Name is "attach_session_file" or "refresh_session_file")
            {
                continue;
            }

            bool isManagedWriter = IsLegacyMutatingFilesystemTool(t.Name)
                || string.Equals(t.Name, ToolRiskClassifier.ApplyPatchToolName, StringComparison.OrdinalIgnoreCase);

            if (isManagedWriter && (!advertiseApplyPatch || RequiresGuildWorkspaceAuthority
                && (workspaceWrite is null || t is not McpBridgeTool { IsNativeWorkspaceWriter: true })))
            {
                continue;
            }

            if (t.Name == ToolRiskClassifier.WorkspaceCheckToolName && RequiresGuildWorkspaceAuthority
                && (workspaceWrite is null || t is not McpBridgeTool { OwnsWorkspaceCheckResult: true }))
            {
                continue;
            }

            bool isCommandTool = string.Equals(t.Name, ToolRiskClassifier.ExecuteCommandToolName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.Name, ToolRiskClassifier.ReadCommandOutputToolName, StringComparison.OrdinalIgnoreCase);

            if (isCommandTool ? !executeCommandAllowed : !hostProcessToolsAllowed && HostProcessToolPolicy.IsHostProcessTool(t.Name))
            {
                continue;
            }

            tools.Add(t);
        }

        return tools;
    }

    private static bool IsLegacyMutatingFilesystemTool(
        string? toolName) =>
        string.Equals(
            toolName,
            "write_file",
            StringComparison.OrdinalIgnoreCase)
        || string.Equals(
            toolName,
            "edit_file",
            StringComparison.OrdinalIgnoreCase);

    private static List<AITool> FilterHostProcessTools(List<AITool> tools, bool hostProcessToolsAllowed)
    {
        if (hostProcessToolsAllowed)
        {
            return tools;
        }

        tools.RemoveAll(static t => HostProcessToolPolicy.IsHostProcessTool(t.Name));

        return tools;
    }

    private List<AITool> BuildClientForwardedToolSet(PingRequest request)
    {
        if (request.ClientTools is not { Length: > 0 } tools)
        {
            return [];
        }

        var forwarded = new List<AITool>(tools.Length);

        foreach (OpenAiToolDefinition? tool in tools)
        {
            if (tool?.Function is null)
            {
                continue;
            }

            forwarded.Add(new ClientForwardedFunction(tool.Function));
        }

        logger.LogDebug("Prepared {ToolCount} client-supplied tool definitions for client execution.", forwarded.Count);

        return forwarded;
    }

    private static List<string> CollectScriptRoots(ResolvedSpell? resolvedSpell)
    {
        if (resolvedSpell is null)
        {
            return [];
        }

        var roots = new List<string>();

        if (resolvedSpell.Primary is { AvailableScripts.Count: > 0, DirectoryPath: { Length: > 0 } directoryPath })
        {
            roots.Add(Path.Combine(directoryPath, "scripts"));
        }

        foreach (ParsedSpell dep in resolvedSpell.Resonants)
        {
            if (dep.AvailableScripts is { Count: > 0 }
                && !string.IsNullOrWhiteSpace(dep.DirectoryPath))
            {
                roots.Add(Path.Combine(dep.DirectoryPath, "scripts"));
            }
        }

        return roots;
    }

    /// <summary>
    /// <c>toolPolicy</c> and <c>disableMcpTools</c> are both narrowing instructions, so the answer to
    /// both is their intersection. The filtering policies no longer supersede the flag, which used to
    /// leave a caller that asked for no MCP tools with a filtered MCP toolset anyway.
    ///
    /// <para>The <c>_</c> arm treats an unrecognized policy as <c>noTools</c>. The wire converter
    /// refuses undefined values, so one can only arrive from in-process construction — and an unknown
    /// restriction must never be the arm that widens advertisement.</para>
    /// </summary>
    private static bool ShouldDisableMcpTools(PingRequest request) =>
        request.ToolPolicy switch
        {
            ToolPolicy.NoTools => true,
            null
                or ToolPolicy.AllTools
                or ToolPolicy.ReadOnlyTools
                or ToolPolicy.NoForbiddenArts => request.DisableMcpTools,
            _ => true,
        };

    /// <summary>
    /// The advertisement filter for a resolved policy. Its <c>_</c> arm advertises nothing, for the same
    /// reason <see cref="ShouldDisableMcpTools"/>'s does: an undefined policy is not a licence.
    /// </summary>
    private IReadOnlyList<AITool> ApplyToolPolicyFilters(PingRequest request, IReadOnlyList<AITool> tools) =>
        request.ToolPolicy switch
        {
            null or ToolPolicy.AllTools => tools,
            ToolPolicy.NoTools => [],
            ToolPolicy.ReadOnlyTools => FilterReadOnlyTools(tools),
            ToolPolicy.NoForbiddenArts => FilterToolsExcludingNames(
                tools,
                ToolRiskClassifier.BuildForbiddenToolNames(
                    settings.Value.Security?.Ward?.ForbiddenArts ?? [])),
            _ => [],
        };

    /// <summary>
    /// A closed observation surface, not a claim supplied by tool metadata or a matching name.
    /// Existing invocation/source/egress authority is still required by every admitted tool.
    /// </summary>
    private static IReadOnlyList<AITool> FilterReadOnlyTools(IReadOnlyList<AITool> tools)
    {
        var filtered = new List<AITool>(tools.Count);

        foreach (AITool tool in tools)
        {
            if (tool is ArcanumLocalTimeTool or ArcanumSystemInfoTool or ArcanumMemoryRecallTool
                or ArcanumWebSearchTool or ArcanumReadUrlTool or ArcanumBrowseWebTool
                || ReadOnlyToolProvenance.IsCurrent(tool))
            {
                filtered.Add(tool);
            }
        }

        return filtered;
    }

    private static IReadOnlyList<AITool> FilterToolsExcludingNames(IReadOnlyList<AITool> tools, IEnumerable<string> excludedNames)
    {
        var excluded = new HashSet<string>(excludedNames, StringComparer.OrdinalIgnoreCase);

        var filtered = new List<AITool>(tools.Count);

        foreach (AITool tool in tools)
        {
            if (tool is AIFunction function && excluded.Contains(function.Name))
            {
                continue;
            }

            filtered.Add(tool);
        }

        return filtered;
    }

    private ChatOptions CreateInferenceChatOptions(bool includeTools, IReadOnlyList<AITool>? tools, PingRequest request, ChatClientLease lease)
    {
        var options = new ChatOptions();

        ApplyInferenceParameters(options, request);

        ReasoningChatOptionsAdapter.Apply(
            options,
            request.Reasoning,
            ResolveReasoningWireDialect(lease));

        if (request.DisableAllTools)
        {
            options.ToolMode = ChatToolMode.None;

            return options;
        }

        if (!includeTools || tools is null)
        {
            return options;
        }

        ApplyClientToolMode(options, request);

        options.Tools = tools.ToList();

        return options;
    }

    private static ReasoningWireDialect ResolveReasoningWireDialect(ChatClientLease lease) =>
        ProviderResolver.TryResolveModelEntry(lease.Provider, lease.ResolvedModel, out ModelEntry? modelEntry)
            ? modelEntry?.Reasoning?.WireDialect ?? ReasoningWireDialect.Standard
            : ReasoningWireDialect.Standard;

    private static bool ModelDeclaresToolsUnsupported(ChatClientLease lease) =>
        ProviderResolver.TryResolveModelEntry(
            lease.Provider,
            lease.ResolvedModel,
            out ModelEntry? modelEntry)
        && modelEntry is { SupportsTools: false };

    private static bool ResolveReasoningEnabled(ChatClientLease lease) =>
        ProviderResolver.TryResolveModelEntry(
            lease.Provider,
            lease.ResolvedModel,
            out ModelEntry? modelEntry)
            ? modelEntry?.Reasoning?.WireDialect is not null
            : false;

    private static IReadOnlyList<ReasoningContentSegment> ProjectClientReasoningSegments(
        IReadOnlyList<ModelCallReasoningSegment> segments,
        ReasoningOutputMode clientReasoningOutput)
    {
        List<ReasoningContentRun> projected = [];

        foreach (ModelCallReasoningSegment segment in segments)
        {
            if (!TryProjectClientReasoning(
                    segment.VisibleText,
                    clientReasoningOutput,
                    out ReasoningContentSegment? clientSegment))
            {
                continue;
            }

            if (projected.Count > 0 && projected[^1].Output == clientSegment.Output)
            {
                projected[^1].Append(clientSegment.Text);
            }
            else
            {
                projected.Add(new ReasoningContentRun(clientSegment));
            }
        }

        return projected
            .Select(static run => run.Materialize())
            .ToArray();
    }

    private static void AppendReplacementFramesInContentOrder(
        BufferedOutputFrameAccumulator frames,
        ModelCallResult replacement,
        ReasoningOutputMode clientReasoningOutput)
    {
        foreach (ChatMessage message in replacement.Response.Messages)
        {
            foreach (AIContent content in message.Contents)
            {
                switch (content)
                {
                    case TextContent { Text.Length: > 0 } text:
                        frames.AppendToken(replacement.ModelCallId, text.Text);
                        break;

                    case TextReasoningContent reasoning
                        when TryProjectClientReasoning(
                            reasoning.Text ?? string.Empty,
                            clientReasoningOutput,
                            out ReasoningContentSegment? projected):
                        frames.AppendReasoning(replacement.ModelCallId, projected);
                        break;
                }
            }
        }
    }

    private static bool TryProjectClientReasoning(
        string visibleText,
        ReasoningOutputMode clientReasoningOutput,
        [NotNullWhen(true)] out ReasoningContentSegment? projected)
    {
        projected = null;

        if (visibleText.Length == 0
            || clientReasoningOutput == ReasoningOutputMode.None)
        {
            return false;
        }

        projected = new ReasoningContentSegment(visibleText, clientReasoningOutput);
        return true;
    }

    private static ReasoningOutputMode ResolveClientReasoningOutput(
        ReasoningOutputMode? requestedOutput,
        bool reasoningCapable,
        bool reasoningSummariesEnabled,
        bool streaming)
    {
        // Projection is best-effort: the provider returns what it returns. The only hard gates are
        // reasoning capability (declared reasoning block) and the operator display preference
        // (features.reasoningSummaries).
        if (!reasoningCapable || !reasoningSummariesEnabled)
        {
            return ReasoningOutputMode.None;
        }

        return requestedOutput switch
        {
            ReasoningOutputMode.None => ReasoningOutputMode.None,
            ReasoningOutputMode.Summary => ReasoningOutputMode.Summary,
            ReasoningOutputMode.Full => ReasoningOutputMode.Full,
            _ => ReasoningOutputMode.Summary,
        };
    }

    private static string BuildSafetyInspectionText(
        string finalText,
        IReadOnlyList<ReasoningContentSegment> reasoning)
    {
        if (reasoning.Count == 0)
        {
            return finalText;
        }

        StringBuilder inspection = new(finalText);

        foreach (ReasoningContentSegment segment in reasoning)
        {
            if (inspection.Length > 0)
            {
                _ = inspection.Append('\n');
            }

            _ = inspection.Append(segment.Text);
        }

        return inspection.ToString();
    }

    private static string BuildSafetyInspectionText(
        IEnumerable<IntelligenceEvent> orderedFrames)
    {
        StringBuilder inspection = new();

        foreach (IntelligenceEvent frame in orderedFrames)
        {
            string? text = frame.Type switch
            {
                IntelligenceEventType.Token => frame.Data,
                IntelligenceEventType.Reasoning => frame.Reasoning?.Text,
                _ => null,
            };

            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            if (inspection.Length > 0)
            {
                _ = inspection.Append('\n');
            }

            _ = inspection.Append(text);
        }

        return inspection.ToString();
    }

    private static string DescribeRepeatedTools(IReadOnlyList<ToolLoopProgressEntry> entries, ChatOptions options)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<string> shown = [];
        foreach (ToolLoopProgressEntry entry in entries)
        {
            AIFunction? registered = options.Tools?.OfType<AIFunction>()
                .FirstOrDefault(tool => string.Equals(tool.Name, entry.ToolName, StringComparison.Ordinal));
            string name = registered?.Name ?? ToolExecutionPipeline.UnregisteredToolMetricLabel;
            if (!seen.Add(name)) continue;
            if (shown.Count < 8)
            {
                string bounded = new(name.Take(64).Select(character => char.IsControl(character) || character is '\u2028' or '\u2029' ? '?' : character).ToArray());
                if (bounded.Length > 0 && char.IsHighSurrogate(bounded[^1])) bounded = bounded[..^1];
                shown.Add(name.Length > bounded.Length ? bounded + "…" : bounded);
            }
        }

        string description = string.Join(", ", shown);
        return seen.Count > shown.Count ? $"{description} (+{seen.Count - shown.Count} more tools)" : description;
    }

    private Result EnsureContextBudget(
        List<MeAiChatMessage> chatMessages,
        ChatOptions chatOptions,
        ChatClientLease lease,
        PingRequest request,
        out ContextTokenBreakdown breakdown) =>
        EnsureContextBudgetWithMaterializations(
            chatMessages,
            chatOptions,
            lease,
            request,
            ledger: null,
            onSemanticDropped: null,
            out breakdown);

    /// <summary>
    /// Evicts semantic materializations, lowest priority first, until the payload fits the model's
    /// context window or the ledger has no semantic entry left.
    /// </summary>
    /// <remarks>
    /// A ledger entry whose counterpart the rendered prompt does not hold frees nothing when it is
    /// surrendered. Two things follow. Its drop is rescinded, so the turn's reported <c>Dropped*</c>
    /// counts never claim relief the payload never got. And the cascade continues past it rather than
    /// abandoning admission — the ledger has already given the entry up, so the next iteration
    /// considers the next-lowest, which may well be the entry actually holding the payload over budget.
    /// <paramref name="isOverBudget"/> is a full tokenizer pass over the whole payload, so it is
    /// re-evaluated only after an eviction that changed something.
    /// </remarks>
    internal static void CascadeSemanticDrops(
        ContextMaterializationLedger ledger,
        Func<ContextMaterializationEntry, bool> onSemanticDropped,
        Func<bool> isOverBudget)
    {
        bool overBudget = isOverBudget();

        while (overBudget)
        {
            ContextMaterializationEntry? removed = ledger.DropLowestPrioritySemantic();

            if (removed is null)
            {
                break;
            }

            if (!onSemanticDropped(removed))
            {
                ledger.RescindContextPressureDrop(removed);

                continue;
            }

            overBudget = isOverBudget();
        }
    }

    /// <summary>
    /// Commits this dispatch's Covenant evidence, or refuses to let the bytes leave.
    /// </summary>
    /// <remarks>
    /// The one pre-egress obligation of the turn loop. A clean call on a clean Session that cannot
    /// stage anything returns success without touching the database, freezing an envelope, or
    /// allocating a receipt — that is what keeps the disabled path identical to the path that existed
    /// before the Covenant did.
    ///
    /// <para>A turn that may stage is not that turn, even when it admitted nothing. Its admission
    /// receipt is the sole authority a staging tool call runs under, so withholding one because no
    /// Covenant bytes were injected leaves the proposal tool advertised and permanently refused on
    /// every installation whose Covenant is still empty — which is every installation until some turn
    /// authors the first proposal, and none ever can.</para>
    ///
    /// <para>Every other call fails closed. A frozen envelope that cannot be built, an installation
    /// with no established authority, and a journal that cannot commit are all refusals, because each
    /// of them means the receipt an operator would later read would not describe what went out.</para>
    /// </remarks>
    private async ValueTask<Result<CovenantDispatchAdmission?>> AcknowledgeCovenantDispatchAsync(
        CovenantTurnScope? covenantScope,
        CovenantDispatchPlan dispatch,
        ChatClientLease lease,
        string targetModel,
        bool streaming,
        SystemPromptDocument systemPromptDocument,
        IReadOnlyList<MeAiChatMessage> messages,
        ChatOptions chatOptions,
        ContextTokenBreakdown breakdown,
        CancellationToken cancellationToken, bool localReadContinuation)
    {
        if (covenantScope?.CampaignPreparation is { IsCompletedSuccessfully: true } prepared
            && prepared.Result.IsSuccess
            && prepared.Result.Value is { } campaign)
        {
            Result valid = await campaign.ValidateAsync(cancellationToken, localReadContinuation).ConfigureAwait(false);

            if (valid.IsFailure)
            {
                return valid.Error;
            }
        }

        if (covenantDispatch is null || covenantScope is not { } scope)
        {
            if (covenantScope?.Protection is not null || covenantScope?.DerivedSensitivity?.Level is ContentSensitivity.CovenantDerived
                || covenantScope?.CampaignArtifact?.Sensitivity is ContentSensitivity.CovenantDerived)
            {
                return new Error(ErrorCodes.Covenant.Unavailable, "Protected Campaign context has no disclosure gate.");
            }

            return Result<CovenantDispatchAdmission?>.Success(null);
        }

        if (scope.Protection is null && scope.DerivedSensitivity?.Level is not ContentSensitivity.CovenantDerived
            && !dispatch.HasAdmittedContent && !scope.HistoryTainted && !scope.MayStage
            && scope.CampaignArtifact?.Sensitivity is not ContentSensitivity.CovenantDerived)
        {
            return Result<CovenantDispatchAdmission?>.Success(null);
        }

        SystemPromptBuildResult built = systemPromptDocument.BuildResult();

        // The envelope freezes the document this method was handed, while the transcript's own system
        // message is rewritten independently by compression and by the materialization rebuilds. If the
        // two ever diverge, the receipt would describe a prompt the provider never saw — so the whole
        // class of drift is turned into one fail-closed comparison rather than a set of invariants each
        // rebuild has to remember.
        if (messages.Count > 0
            && messages[0].Role == ChatRole.System
            && !string.Equals(messages[0].Text, built.Prompt, StringComparison.Ordinal))
        {
            return Result<CovenantDispatchAdmission?>.Failure(new Error(
                ErrorCodes.Covenant.StaleSnapshot,
                "The frozen system prompt does not match the transcript this dispatch would send."));
        }

        ProviderCallSensitivity sensitivity = CovenantDispatchGate.ResolveSensitivity(scope, dispatch);

        Result<ProviderCallEnvelope> frozen = CovenantProviderCallFreezer.TryFreeze(
            new CovenantProviderCallDescriptor(
                lease.Provider.Name,
                targetModel,
                streaming ? CovenantProviderDispatchMode.Streaming : CovenantProviderDispatchMode.Buffered,
                breakdown.Profile.TokenizerId,
                (ulong)ArcanumSettingClamps.ContextWindowLimit(lease.Provider.ContextWindowLimit),
                0,
                built.Prompt,
                built.Attribution,
                messages,
                chatOptions),
            sensitivity,
            new ProviderCallMaterializationSnapshot(false, []));

        if (frozen.IsFailure)
        {
            return Result<CovenantDispatchAdmission?>.Failure(frozen.Error);
        }

        Result<CovenantDispatchAdmission> admitted = await covenantDispatch
            .AcknowledgeDispatchAsync(scope, dispatch, frozen.Value, cancellationToken)
            .ConfigureAwait(false);

        if (admitted.IsSuccess
            && scope.CampaignPreparation is { IsCompletedSuccessfully: true } acknowledgedPreparation
            && acknowledgedPreparation.Result.IsSuccess
            && acknowledgedPreparation.Result.Value is { } acknowledgedCampaign)
        {
            Result valid = await acknowledgedCampaign.ValidateAsync(cancellationToken, localReadContinuation).ConfigureAwait(false);

            if (valid.IsFailure)
            {
                return valid.Error;
            }
        }

        return admitted.IsFailure
            ? Result<CovenantDispatchAdmission?>.Failure(admitted.Error)
            : Result<CovenantDispatchAdmission?>.Success(admitted.Value);
    }

    /// <summary>
    /// Decides what this attempt's Covenant plan may actually inject, against this attempt's budget.
    /// </summary>
    /// <remarks>
    /// Runs once per provider attempt, not once per tool round: the same plan and the same admitted
    /// prefix have to be what every round of one attempt saw, or the admission receipt would describe
    /// a prompt that changed underneath it.
    ///
    /// <para>The budget is the head-room the rest of the prompt leaves. It is measured against the
    /// transcript as it stands before any Covenant bytes exist, which is the only measurement that is
    /// not circular. Both delegates measure through the same estimator the context gate uses, so a
    /// section that the planner believes fits is a section the gate will also accept.</para>
    ///
    /// <para>A turn with no plan does none of this work and allocates nothing.</para>
    /// </remarks>
    private CovenantDispatchPlan ResolveCovenantAdmission(
        CovenantTurnScope? covenantScope,
        ChatClientLease lease,
        PingRequest request,
        IReadOnlyList<MeAiChatMessage> messages,
        ChatOptions chatOptions)
    {
        if (covenantScope is not { HasPlan: true } scope)
        {
            return CovenantDispatchPlan.Empty;
        }

        int contextWindowLimit = ArcanumSettingClamps.ContextWindowLimit(lease.Provider.ContextWindowLimit);

        ModelCallContext context = BuildModelCallContext(lease, request);

        int baseline = ModelTokenEstimator.EstimateContext(
            new ModelTokenizationRequest(
                lease.Provider,
                lease.ResolvedModel,
                messages,
                chatOptions,
                context.ReservedAnswerTokens,
                context.ReservedReasoningTokens))
            .TotalTokens;

        ulong headroom = (ulong)Math.Max(0, contextWindowLimit - baseline);

        // Request-wide options already consume baseline headroom. A fragment pays only for its own
        // content and framing; charging the tool catalog again can withhold a Confirmed agreement.
        ulong Measure(string text) =>
            text.Length == 0
                ? 0UL
                : (ulong)ModelTokenEstimator.EstimateContext(
                    new ModelTokenizationRequest(
                        lease.Provider,
                        lease.ResolvedModel,
                        [new MeAiChatMessage(ChatRole.System, text)],
                        new ChatOptions(),
                        0,
                        0))
                    .TotalTokens;

        // The builder owns the headings, the untrusted-data notice, and the fences, and none of them
        // are visible from here. A fixed allowance per emitted section covers them. Overstating is the
        // safe direction for a budget: it can only admit less than would have fitted, never more than
        // the window holds.
        ulong MeasureSections(CovenantPromptContent content) =>
            Measure(content.GlobalConfirmed)
            + Measure(content.CampaignConfirmed)
            + Measure(content.CampaignProposed)
            + (content.HasGlobalConfirmed ? CovenantSectionFramingTokenAllowance : 0UL)
            + (content.HasCampaignConfirmed ? CovenantSectionFramingTokenAllowance : 0UL)
            + (content.HasProposed ? CovenantSectionFramingTokenAllowance : 0UL);

        CovenantDispatchPlan dispatch = CovenantDispatchGate.PlanDispatch(
            scope,
            headroom,
            MeasureSections,
            Measure);

        if (dispatch.Admission is { } admission)
        {
            // Sampling defaults share the exact admission that controls their source bytes. Applying
            // them sooner would let a withheld Confirmed preference affect this provider attempt.
            foreach (CovenantOperationalDefault operationalDefault in CovenantOperationalDefaultCatalog.SelectAdmitted(scope.Plan!, admission))
            {
                switch (operationalDefault.Kind)
                {
                    case CovenantOperationalDefaultKind.Temperature when request.Temperature is null:
                        chatOptions.Temperature = operationalDefault.Value;
                        break;
                    case CovenantOperationalDefaultKind.TopP when request.TopP is null:
                        chatOptions.TopP = operationalDefault.Value;
                        break;
                }
            }
        }

        return dispatch;
    }

    private Result EnsureContextBudgetWithMaterializations(
        List<MeAiChatMessage> chatMessages,
        ChatOptions chatOptions,
        ChatClientLease lease,
        PingRequest request,
        ContextMaterializationLedger? ledger,
        Func<ContextMaterializationEntry, bool>? onSemanticDropped,
        out ContextTokenBreakdown breakdown,
        Func<SystemPromptAttributionMap?>? systemPromptAttribution = null,
        ToolLoopProgressDetector? progress = null,
        bool discloseWorkspaceMutations = false,
        ToolStrategyRecovery? strategyRecovery = null,
        ToolStrategyRecovery.DiscoveryHint? discoveryHint = null)
    {
        int contextWindowLimit = ArcanumSettingClamps.ContextWindowLimit(lease.Provider.ContextWindowLimit);
        ModelCallContext context = BuildModelCallContext(lease, request);

        ContextTokenBreakdown? latestFullBreakdown = null;

        ContextTokenBreakdown Measure(IReadOnlyList<MeAiChatMessage> messages)
        {
            ContextTokenBreakdown measured = ModelTokenEstimator.EstimateContext(
                new ModelTokenizationRequest(
                    lease.Provider,
                    lease.ResolvedModel,
                    messages,
                    chatOptions,
                    context.ReservedAnswerTokens,
                    context.ReservedReasoningTokens,
                    systemPromptAttribution?.Invoke()));

            if (ReferenceEquals(messages, chatMessages))
            {
                latestFullBreakdown = measured;
            }

            return measured;
        }

        long Count(IReadOnlyList<MeAiChatMessage> messages) => Measure(messages).TotalTokensForAdmission;

        // Last call's optional facts must not evict fresh evidence or semantic materializations.
        progress?.WorkspaceMutations.RemoveProjection(chatMessages);

        // Optional guidance must yield before any evidence or semantic material.
        if (discoveryHint is not null && Count(chatMessages) > contextWindowLimit)
        {
            discoveryHint.Dispose();

            latestFullBreakdown = null;
        }

        if (latestFullBreakdown is null && ledger is not null && onSemanticDropped is not null)
        {
            CascadeSemanticDrops(
                ledger,
                onSemanticDropped,
                () => Count(chatMessages) > contextWindowLimit);
        }

        breakdown = latestFullBreakdown ?? Measure(chatMessages);

        if (breakdown.TotalTokensForAdmission > contextWindowLimit)
        {
            _ = TurnContextGuards.TryTrimOldestToolExchanges(
                chatMessages,
                messages => TurnContextGuards.TrimMeasurement.FromBreakdown(Measure(messages)),
                contextWindowLimit,
                progress,
                TurnContextGuards.TrimMeasurement.FromBreakdown(breakdown));

            // The authoritative trimmed transcript already has a breakdown. A restored advisory
            // system message can use the remaining space, but must not make dispatch fail.
            breakdown = latestFullBreakdown!;

            if (strategyRecovery?.PreserveGuidanceAfterTrim(chatMessages) == true)
            {
                ContextTokenBreakdown withGuidance = Measure(chatMessages);

                if (withGuidance.TotalTokensForAdmission > contextWindowLimit)
                {
                    strategyRecovery.RemoveSystemGuidance(chatMessages);
                }
                else
                {
                    breakdown = withGuidance;
                }
            }
        }

        if (discloseWorkspaceMutations && progress?.TryProjectWorkspaceMutations(chatMessages, contextWindowLimit, contextWindowLimit - breakdown.TotalTokens,
            text => ModelTokenEstimator.EstimateText(lease.Provider, lease.ResolvedModel, text).TokenCount) == true)
        {
            breakdown = Measure(chatMessages);

            if (breakdown.TotalTokensForAdmission > contextWindowLimit)
            {
                progress.WorkspaceMutations.RemoveProjection(chatMessages);
                breakdown = Measure(chatMessages);
            }
        }

        if (ledger is not null)
        {
            breakdown = breakdown with
            {
                DroppedAttachmentRagChunks = ledger.DroppedAttachmentRagChunks,

                DroppedAttachmentRagTokens = ledger.DroppedAttachmentRagTokens,

                DroppedWorkspaceRagChunks = ledger.DroppedWorkspaceRagChunks,

                DroppedWorkspaceRagTokens = ledger.DroppedWorkspaceRagTokens,

                DroppedTapestryNodes = ledger.DroppedTapestryNodes,

                DroppedTapestryTokens = ledger.DroppedTapestryTokens,

                DroppedCovenantProposed = ledger.DroppedCovenantProposed,

                DroppedCovenantProposedTokens = ledger.DroppedCovenantProposedTokens,

                CovenantConfirmedNoFit = ledger.CovenantConfirmedNoFit,
            };
        }

        breakdown = breakdown with { ToolEvidenceEviction = progress?.Eviction };

        Result admission = TurnContextGuards.CheckContextBudget(
            breakdown,
            contextWindowLimit);
        if (admission.IsSuccess)
        {
            return admission;
        }

        ArcanumMetrics.ContextBudgetRejectionsTotal.Add(
            1,
            new KeyValuePair<string, object?>("provider", lease.Provider.Name),
            new KeyValuePair<string, object?>("model", lease.ResolvedModel));
        return admission;
    }

    private ModelCallContext BuildModelCallContext(
        ChatClientLease lease,
        PingRequest request,
        ContextTokenBreakdown? precomputedBreakdown = null,
        PromptCachePlan? promptCachePlan = null,
        ContentSensitivity sensitivity = ContentSensitivity.None,
        IPromptCacheDispatchBinding? promptCacheBinding = null,
        SystemPromptAttributionMap? systemPromptAttribution = null,
        IProtectedProviderCallBinding? protectedBinding = null,
        ITapestryRetrievalObservation? tapestryObservation = null) =>
        new(
            lease.Provider,
            lease.ResolvedModel,
            ReservedAnswerTokens: Math.Max(
                0,
                request.MaxOutputTokens
                ?? ArcanumSettingClamps.ReservedOutputTokens(
                    settings.Value.ResolveIntelligence().ReservedOutputTokens)),
            ReservedReasoningTokens: Math.Max(0, request.Reasoning?.BudgetTokens ?? 0),
            PrecomputedBreakdown: precomputedBreakdown,
            PromptCachePlan: promptCachePlan,
            Sensitivity: sensitivity,
            PromptCacheBinding: promptCacheBinding,
            SystemPromptAttribution: systemPromptAttribution,
            ProtectedBinding: protectedBinding)
        {
            TapestryObservation = tapestryObservation,
        };

    private PromptCachePlan BuildPromptCachePlan(
        ChatClientLease lease,
        SystemPromptDocument document,
        ChatOptions options,
        PromptCacheSemanticNamespace semanticNamespace,
        PromptCachePreparedPrompt? prepared = null)
    {
        bool useDynamicContextInjection = settings.Value.Features.DynamicContextInjectionV2;

        if (useDynamicContextInjection && prepared is not null)
        {
            return prepared.CreatePlan(options, ModelTokenEstimator);
        }

        PromptCachingProfile? profile = ProviderResolver.ResolvePromptCachingProfile(
            lease.Provider,
            lease.ResolvedModel);

        if (profile?.ControlMode != PromptCachingControlMode.Explicit)
        {
            return PromptCachePlanner.Create(
                lease.Provider,
                lease.ResolvedModel,
                document,
                options,
                semanticNamespace,
                eligiblePrefixTokenEstimate: 0);
        }

        if (useDynamicContextInjection)
        {
            return PromptCachePlan.NonCacheable(lease.Provider.Name, lease.ResolvedModel, semanticNamespace,
                PromptCacheEligibility.NonCacheable, PromptCacheNonEligibilityReason.InvalidPlan);
        }

        StringBuilder prefix = new();
        int eligibleLength = 0;

        foreach (PromptSegment segment in document.OrderedSegments)
        {
            if (segment.Stability == PromptSegmentStability.Volatile)
            {
                break;
            }

            _ = prefix.Append(segment.Text);

            if (segment.CacheBoundaryEligible)
            {
                eligibleLength = prefix.Length;
            }
        }

        int eligiblePrefixTokens = eligibleLength == 0
            ? 0
            : ModelTokenEstimator
                .EstimateText(
                    lease.Provider,
                    lease.ResolvedModel,
                    prefix.ToString(0, eligibleLength))
                .TokenCount;

        return PromptCachePlanner.Create(
            lease.Provider,
            lease.ResolvedModel,
            document,
            options,
            semanticNamespace,
            eligiblePrefixTokens);
    }

    private static void ApplyClientToolMode(ChatOptions options, PingRequest request)
    {
        if (!request.ForwardClientTools
            || !ClientToolCapabilityValidator.TryParse(
                request.ClientToolChoice,
                out ClientToolCapabilityValidator.ParsedChoice choice))
        {
            return;
        }

        switch (choice.Mode)
        {
            case ClientToolCapabilityValidator.ChoiceMode.Auto:
                options.ToolMode = ChatToolMode.Auto;
                break;
            case ClientToolCapabilityValidator.ChoiceMode.None:
                options.ToolMode = ChatToolMode.None;
                break;
            case ClientToolCapabilityValidator.ChoiceMode.Required:
                options.ToolMode = ChatToolMode.RequireAny;
                break;
            case ClientToolCapabilityValidator.ChoiceMode.Specific:
                options.ToolMode = ChatToolMode.RequireSpecific(choice.FunctionName!);
                break;
        }
    }

    private static void ApplyInferenceParameters(ChatOptions options, PingRequest request)
    {
        if (request.Temperature is { } temp)
        {
            options.Temperature = temp;
        }

        if (request.TopP is { } topP)
        {
            options.TopP = topP;
        }

        if (request.MaxOutputTokens is { } maxOutput && maxOutput > 0)
        {
            options.MaxOutputTokens = maxOutput;
        }

        if (request.PresencePenalty is { } presence)
        {
            options.PresencePenalty = presence;
        }

        if (request.FrequencyPenalty is { } frequency)
        {
            options.FrequencyPenalty = frequency;
        }

        if (request.Seed is { } seed)
        {
            options.Seed = seed;
        }

        if (request.Stop is { Count: > 0 } stops)
        {
            options.StopSequences = stops.ToList();
        }

        if (request.ResponseFormat is { } responseFormatType && !string.IsNullOrWhiteSpace(responseFormatType))
        {
            string normalizedFormat = responseFormatType.Trim().ToLowerInvariant();

            if (normalizedFormat == "json_schema"
                && request.ResponseFormatJsonSchema is { } jsonSchemaWrapper)
            {
                JsonElement schemaElement = jsonSchemaWrapper;

                string schemaName = "response";

                if (jsonSchemaWrapper.ValueKind == JsonValueKind.Object
                    && jsonSchemaWrapper.TryGetProperty("schema", out JsonElement nestedSchema))
                {
                    schemaElement = nestedSchema;

                    if (jsonSchemaWrapper.TryGetProperty("name", out JsonElement nameElement)
                        && nameElement.ValueKind == JsonValueKind.String)
                    {
                        string? parsedName = nameElement.GetString();

                        if (!string.IsNullOrWhiteSpace(parsedName))
                        {
                            schemaName = parsedName.Trim();
                        }
                    }
                }

                options.ResponseFormat = ChatResponseFormat.ForJsonSchema(
                    schemaElement,
                    schemaName,
                    schemaDescription: string.Empty);
            }
            else
            {
                options.ResponseFormat = normalizedFormat switch
                {
                    "json_object" or "json_schema" => ChatResponseFormat.Json,
                    "text" => ChatResponseFormat.Text,
                    _ => options.ResponseFormat,
                };
            }
        }
    }

    private static string? ReadReportedFinishReason(ChatFinishReason? finishReason) =>
        finishReason == ChatFinishReason.Stop || finishReason == ChatFinishReason.Length
            || finishReason == ChatFinishReason.ToolCalls || finishReason == ChatFinishReason.ContentFilter
            ? MapChatFinishReasonToOpenAi(finishReason)
            : null;

    private static ProviderCallUsage? ReadReportedUsage(UsageDetails? usage) =>
        usage is null || usage is
        {
            InputTokenCount: null,
            OutputTokenCount: null,
            TotalTokenCount: null,
            CachedInputTokenCount: null,
            ReasoningTokenCount: null,
        }
            ? null
            : new ProviderCallUsage(usage.InputTokenCount, usage.OutputTokenCount, usage.TotalTokenCount,
                usage.CachedInputTokenCount, usage.ReasoningTokenCount);

    private static bool FilledOllamaContextWindow(ChatClientLease lease, PingRequest request, UsageDetails? usage)
    {
        int window = ArcanumSettingClamps.ContextWindowLimit(lease.Provider.ContextWindowLimit);

        return request.MaxOutputTokens is null && request.Reasoning?.BudgetTokens is null
            && ProviderWorkClientIdentity.Lookup(lease.ChatClient)?.Ollama == true
            && usage is { InputTokenCount: > 0 and long input, OutputTokenCount: > 0 and long output }
            && usage.TotalTokenCount == window
            && input < window
            && output == window - input;
    }

    private static ChatCompletionUsage? MapUsageDetails(UsageDetails? usage)
    {
        if (usage is null)
        {
            return null;
        }

        if (usage.InputTokenCount is null
            && usage.OutputTokenCount is null
            && usage.TotalTokenCount is null
            && usage.CachedInputTokenCount is null
            && usage.ReasoningTokenCount is null)
        {
            return null;
        }

        long providerPrompt = usage.InputTokenCount ?? 0L;
        long providerCompletion = usage.OutputTokenCount ?? 0L;

        int prompt = ClampUsageToInt(providerPrompt);

        int completion = ClampUsageToInt(providerCompletion);

        int total = ClampUsageToInt(
            usage.TotalTokenCount
            ?? SaturatingAdd(prompt, completion));

        int cached = ReadCachedTokens(usage);

        int reasoning = ClampUsageToInt(usage.ReasoningTokenCount ?? 0L);

        return new ChatCompletionUsage(prompt, completion, total, cached, reasoning);
    }

    private static int ReadCachedTokens(UsageDetails usage)
    {
        // Microsoft.Extensions.AI.Abstractions (v10.6.0+) surfaces prompt-cache hits via the
        // dedicated CachedInputTokenCount member. Cached input tokens are already included in
        // InputTokenCount, so we record them separately here only for the cache-hit metric.
        return ClampUsageToInt(usage.CachedInputTokenCount ?? 0L);
    }

    private static int ClampUsageToInt(long value)
    {
        if (value < 0)
        {
            return 0;
        }

        if (value > int.MaxValue)
        {
            return int.MaxValue;
        }

        return (int)value;
    }

    private static long SaturatingAdd(long left, long right)
    {
        if (right > 0 && left > long.MaxValue - right)
        {
            return long.MaxValue;
        }

        if (right < 0 && left < long.MinValue - right)
        {
            return long.MinValue;
        }

        return left + right;
    }

    private static ChatCompletionUsage AccumulateUsage(ChatCompletionUsage? running, ChatCompletionUsage? round)
    {
        int p = ClampUsageToInt(
            (long)(running?.PromptTokens ?? 0)
            + (round?.PromptTokens ?? 0));

        int c = ClampUsageToInt(
            (long)(running?.CompletionTokens ?? 0)
            + (round?.CompletionTokens ?? 0));

        int total = ClampUsageToInt(
            (long)(running?.TotalTokens ?? 0)
            + (round?.TotalTokens ?? 0));

        int cached = ClampUsageToInt(
            (long)(running?.CachedTokens ?? 0)
            + (round?.CachedTokens ?? 0));

        int reasoning = ClampUsageToInt(
            (long)(running?.ReasoningTokens ?? 0)
            + (round?.ReasoningTokens ?? 0));

        return new ChatCompletionUsage(p, c, total, cached, reasoning);
    }

    /// <summary>
    /// Records <c>arcanum_inference_duration_seconds</c> and <c>arcanum_inference_tokens_total</c> for a
    /// completed turn (buffered or streamed). Only called on the success path — a failed/cancelled/retried
    /// attempt does not represent a completed inference turn for latency purposes.
    /// </summary>
    private static void RecordInferenceMetrics(ProviderSettings provider, string model, TimeSpan elapsed, ChatCompletionUsage? usage)
    {
        string providerName = provider.Name;

        ArcanumMetrics.InferenceDuration.Record(
            elapsed.TotalSeconds,
            new KeyValuePair<string, object?>("provider", providerName),
            new KeyValuePair<string, object?>("model", model));

        if (usage is null)
        {
            return;
        }

        if (usage.PromptTokens > 0)
        {
            ArcanumMetrics.InferenceTokensTotal.Add(
                usage.PromptTokens,
                new KeyValuePair<string, object?>("provider", providerName),
                new KeyValuePair<string, object?>("model", model),
                new KeyValuePair<string, object?>("direction", "prompt"));
        }

        if (usage.CompletionTokens > 0)
        {
            ArcanumMetrics.InferenceTokensTotal.Add(
                usage.CompletionTokens,
                new KeyValuePair<string, object?>("provider", providerName),
                new KeyValuePair<string, object?>("model", model),
                new KeyValuePair<string, object?>("direction", "completion"));
        }

        if (usage.ReasoningTokens > 0)
        {
            ArcanumMetrics.ReasoningTokensTotal.Add(
                usage.ReasoningTokens,
                new KeyValuePair<string, object?>("provider", providerName),
                new KeyValuePair<string, object?>("model", model));
        }
    }

    /// <summary>
    /// Writes one <see cref="InferenceAuditRecord"/> to the persisted inference audit log (§8.26) for
    /// a successfully completed turn. Called from both the buffered and streaming success paths,
    /// mirroring <see cref="TryIncrementSessionTokensAsync"/>'s call sites and error-tolerance
    /// contract: never throws, and a failure here must never surface as a failure of the inference
    /// turn it is recording (the turn has already succeeded by the time this runs).
    /// </summary>
    private async Task TryLogInferenceAuditAsync(
        InferenceAuditContext auditContext,
        Guid? sessionId,
        string providerName,
        string model,
        ChatCompletionUsage? usage,
        string finishReason,
        string? spellName,
        Guid? campaignId,
        TimeSpan elapsed,
        List<ContextTokenBreakdown> contextBreakdowns,
        CancellationToken cancellationToken)
    {
        try
        {
            List<string>? toolArgumentsJson = settings.Value.Host.AuditLog.RedactToolArguments
                ? null
                : [.. auditContext.ToolArgumentsJson];

            InferenceAuditRecord record = new(
                Timestamp: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                SessionId: sessionId?.ToString(),
                RequestType: auditContext.RequestType,
                Model: model,
                Provider: providerName,
                PromptTokens: usage?.PromptTokens ?? 0,
                CompletionTokens: usage?.CompletionTokens ?? 0,
                TotalTokens: usage?.TotalTokens ?? 0,
                LatencyMs: (long)elapsed.TotalMilliseconds,
                ToolCalls: auditContext.ToolNames.Count,
                ToolNames: [.. auditContext.ToolNames],
                ToolArgumentsJson: toolArgumentsJson,
                FinishReason: finishReason,
                ClientIp: auditContext.ClientIp,
                SpellName: spellName,
                CampaignId: campaignId?.ToString(),
                ReasoningTokens: usage?.ReasoningTokens ?? 0,
                ContextBreakdowns: contextBreakdowns);

            await inferenceAuditLogger.LogAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (ProviderWorkDeferredException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Defense-in-depth: IInferenceAuditLogger.LogAsync itself promises never to throw, but a
            // failure while building the record (should not happen) must still never fail the turn.
            logger.LogWarning(
                "Failed to write inference audit record; continuing without it (exception type {ExceptionType}).",
                ex.GetType().FullName);
        }
    }

    internal static (string Provider, string Model) ResolveAuxiliaryAccountingIdentity(
        string? auxiliaryProvider,
        string? auxiliaryModel,
        string mainProvider,
        string mainModel) =>
        (
            string.IsNullOrWhiteSpace(auxiliaryProvider) ? mainProvider : auxiliaryProvider,
            string.IsNullOrWhiteSpace(auxiliaryModel) ? mainModel : auxiliaryModel
        );

    /// <summary>
    /// Records the provider-reported usage a streamed round had already delivered before it ended
    /// abnormally — the caller cancelled, or the provider failed or timed out.
    /// </summary>
    /// <remarks>
    /// The same conversion the completed-round path uses, from the raw updates that arrived, and on
    /// <see cref="CancellationToken.None"/>. A round that reported no usage records nothing.
    /// </remarks>
    private Task RecordPartialRoundUsageAsync(
        List<ChatResponseUpdate> roundUpdates,
        TurnAccountingHandle accounting,
        string provider,
        string model,
        ModelCallPurpose callPurpose, MemoryDelegationUsageCommit? protectedUsage = null) =>
        protectedUsage?.Attempt is { } attempt ? attempt : roundUpdates.Count == 0
            ? Task.CompletedTask
            : RecordProviderCallUsageAsync(
                accounting,
                MapUsageDetails(roundUpdates.ToChatResponse().Usage),
                provider,
                model,
                callPurpose,
                CancellationToken.None);

    private MemoryDelegationProtection? BindProtectedUsage(CovenantTurnScope? scope, TurnAccountingHandle accounting,
        string provider, string model, ModelCallPurpose purpose, out MemoryDelegationUsageCommit? usageCommit)
    {
        var protection = scope?.Protection;

        usageCommit = new(usage => RecordProviderCallUsageAsync(
            accounting, MapUsageDetails(usage), provider, model, purpose, CancellationToken.None));

        return protection?.WithUsageCommit(usageCommit);
    }

    // A cancelled or declined selection can still incur a provider charge. Retain
    // the fast role's own model for pricing, independently of Wizard's next call.
    private async Task<ChatCompletionUsage?> RecordSelectionAsync(MetamagicSelectorResult result,
        Guid attemptId, int round, TurnAccountingHandle accounting, string provider)
    {
        logger.LogInformation(
            "Metamagic selection {Attempt} {Round} {Eligible} {Outcome} {Sends} {InputTokens} {OutputTokens} {Milliseconds} {Bound}",
            attemptId, round, 2, result.Outcome, result.Sends, result.InputTokens ?? -1,
            result.OutputTokens ?? -1, result.ElapsedMilliseconds, result.CostBound ?? -1);

        if (result.Sends == 0) return null;

        logger.LogInformation("Metamagic charge {Attempt} {Round} {Call}",
            attemptId, round, result.ModelCallId ?? "unknown");

        if (result.Model is not { } model || MapUsageDetails(result.Usage) is not { } usage)
        {
            accounting.RecordUncertainProviderEffect();

            return null;
        }

        await RecordProviderCallUsageAsync(accounting, usage, provider, model, ModelCallPurpose.MetamagicSelection,
            CancellationToken.None).ConfigureAwait(false);

        return usage;
    }

    private async Task RecordProviderCallUsageAsync(
        TurnAccountingHandle accounting,
        ChatCompletionUsage? usage,
        string provider,
        string model,
        ModelCallPurpose callPurpose,
        CancellationToken cancellationToken, MemoryDelegationUsageCommit? protectedUsage = null)
    {
        // Re-observe the same attempt: successful persistence is acknowledged once, while
        // failed/ambiguous persistence stays failed instead of writing a second ledger row.
        if (protectedUsage?.Attempt is { } attempt)
        {
            await attempt.ConfigureAwait(false);
            return;
        }

        if (usage is null)
        {
            return;
        }

        ModelPricingEntry pricing = settings.Value.ResolvePricing().ResolveForModel(model);

        BillableOperationType operationType = callPurpose is
            ModelCallPurpose.StructuredOutputRetry or ModelCallPurpose.ToolCompatibilityRetry
                ? BillableOperationType.Retry
                : BillableOperationType.Chat;

        string purpose = callPurpose switch
        {
            ModelCallPurpose.ToolContinuation => "tool-continuation",
            ModelCallPurpose.MetamagicSelection => "metamagic-selection",
            ModelCallPurpose.StructuredOutputRetry => "structured-output-retry",
            ModelCallPurpose.ToolCompatibilityRetry => "tool-compatibility-retry",
            _ => "chat",
        };

        await accounting.RecordUsageAsync(
                turnRunWriter,
                operationType,
                provider,
                model,
                purpose,
                usage.PromptTokens,
                usage.CompletionTokens,
                usage.CachedTokens,
                usage.ReasoningTokens,
                pricing,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task TryRecordAuxiliaryUsageAsync(
        UsageDetails? usage,
        BillableOperationType operationType,
        string purpose,
        string? provider,
        string? model)
    {
        ChatCompletionUsage? mapped = MapUsageDetails(usage);

        PreviewAuxiliaryObserver.Value?.Invoke(
            new ContextPreviewAuxiliaryCall(
                purpose,

                true,

                provider,

                model,

                mapped?.TotalTokens,

                mapped is null

                    ? TokenEstimateClassification.Unknown

                    : TokenEstimateClassification.ProviderReported,

                mapped is null

                    ? "The auxiliary model call was invoked, but provider token usage was unavailable."

                    : "The auxiliary model call was invoked; token usage is provider-reported."));

        if (TurnAccountingAmbient.Current is not TurnAccountingHandle accounting)
        {
            return;
        }

        if (mapped is null || string.IsNullOrWhiteSpace(model))
        {
            return;
        }

        ModelPricingEntry pricing = settings.Value.ResolvePricing().ResolveForModel(model);

        await accounting.RecordUsageAsync(
                TurnAccountingAmbient.Writer ?? turnRunWriter,
                operationType,
                provider ?? "unknown",
                model,
                purpose,
                mapped.PromptTokens,
                mapped.CompletionTokens,
                mapped.CachedTokens,
                mapped.ReasoningTokens,
                pricing,
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    private async Task TryIncrementSessionTokensAsync(
        Guid? sessionId,
        ChatCompletionUsage? usage,
        string? model,
        decimal? ledgeredCostUsd,
        CancellationToken cancellationToken)
    {
        if (usage is null && ledgeredCostUsd is null)
        {
            return;
        }

        decimal costUsd;

        if (ledgeredCostUsd is { } ledgered)
        {
            costUsd = ledgered;
        }
        else
        {
            ModelPricingEntry pricing = settings.Value.ResolvePricing().ResolveForModel(model);
            ChatCompletionUsage reportedUsage = usage!;

            costUsd = CostCalculator.CalculateCost(
                reportedUsage.PromptTokens,
                reportedUsage.CompletionTokens,
                reportedUsage.CachedTokens,
                reportedUsage.ReasoningTokens,
                pricing);
        }

        if (!sessionId.HasValue)
        {
            return;
        }

        try
        {
            await grimoire
                .IncrementSessionTokensAndCostAsync(
                    sessionId.Value,
                    usage?.TotalTokens ?? 0,
                    costUsd,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ProviderWorkDeferredException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "Grimoire could not increment token totals for session {SessionId}; exception type {ExceptionType}.",
                sessionId,
                ex.GetType().FullName);
        }
    }

    /// <summary>
    /// RAG Phase 4 — enqueues Saga memory extraction for <paramref name="sessionId"/> after a
    /// successful inference turn. Fire-and-forget: enqueue failures never affect the completed turn
    /// (see <see cref="SagaExtractionService.EnqueueExtraction"/>, which itself never throws — the
    /// try/catch here is defense in depth against unexpected failures resolving settings).
    /// </summary>
    private void TryEnqueueSagaExtraction(
        Guid? sessionId,
        IReadOnlyList<AttachmentMemoryProvenance> attachmentProvenance,
        bool hadUnprovenancedAttachmentContent,
        long afterEntrySequenceExclusive,
        long? throughEntrySequence)
    {
        if (!sessionId.HasValue || !throughEntrySequence.HasValue)
        {
            return;
        }

        try
        {
            EmbeddingSettings embeddings = settings.Value.ResolveEmbeddings();

            if (!embeddings.Enabled || !embeddings.SagaEnabled || !embeddings.Saga.ExtractionEnabled)
            {
                return;
            }

            sagaExtractionService.EnqueueExtraction(
                new SagaExtractionRequest(
                    sessionId.Value,
                    attachmentProvenance,
                    hadUnprovenancedAttachmentContent,
                    afterEntrySequenceExclusive,
                    throughEntrySequence.Value));
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                "Failed to enqueue Saga extraction for session {SessionId}; exception type {ExceptionType}.",
                sessionId,
                ex.GetType().FullName);
        }
    }

    private async Task TryRecordAttachmentConsultationsAsync(
        Guid? sourceEntryId,
        IReadOnlyList<AttachmentMemoryProvenance> provenance,
        CancellationToken cancellationToken)
    {
        if (attachmentMemoryProvenanceStore is null
            || sourceEntryId is null
            || provenance.Count == 0)
        {
            return;
        }

        try
        {
            await attachmentMemoryProvenanceStore
                .RecordConsultationsAsync(
                    sourceEntryId.Value,
                    provenance,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Attachment consultation provenance could not be persisted; durable attachment-derived promotion will remain fail-closed for this turn.");
        }
    }

    private static bool LooksLikeModelDoesNotSupportTools(string? message)
    {
        return !string.IsNullOrEmpty(message)

            && message.Contains("does not support tools", StringComparison.OrdinalIgnoreCase);
    }

    internal static string MapChatFinishReasonToOpenAi(ChatFinishReason? finishReason)
    {
        if (finishReason is null)
        {
            return "stop";
        }

        if (finishReason == ChatFinishReason.Stop)
        {
            return "stop";
        }

        if (finishReason == ChatFinishReason.Length)
        {
            return "length";
        }

        if (finishReason == ChatFinishReason.ToolCalls)
        {
            return "tool_calls";
        }

        if (finishReason == ChatFinishReason.ContentFilter)
        {
            return "content_filter";
        }

        return finishReason.Value.Value;
    }

    private static bool HasSessionAttachmentPayload(PingRequest request) =>
        request.AttachedFiles is { Count: > 0 }
        || request.ScryingFoci is { Count: > 0 }
        || request.AttachmentReferences is { Count: > 0 };

    private static int EstimateMaterializedTokens(long materializedBytes) =>
        int.CreateSaturating((Math.Max(0L, materializedBytes) + 3L) / 4L);

    /// <summary>
    /// Runs the guardrails input filter (Tier 3 Phase 4) when a <see cref="GuardrailsPipeline"/> is
    /// injected. Stateless transcripts select the latest user group in the pipeline; stateful turns
    /// synthesize a single user message from <see cref="PingRequest.Prompt"/>. A <see langword="null"/>
    /// pipeline (tests that don't opt in) is a no-op success — matching every other disabled-feature
    /// convention in Arcanum.
    /// </summary>
    private async Task<Result> FilterGuardrailsInputAsync(
        PingRequest request,
        CancellationToken cancellationToken,
        bool applyInUnrestrictedMode = false)
    {
        if (guardrailsPipeline is null || (!applyInUnrestrictedMode && HostProcessToolPolicy.AllowsUnrestrictedForegroundExecution))
        {
            return Result.Success();
        }

        IReadOnlyList<CoreChatMessage> messages = request.StatelessMessages is { Count: > 0 } stateless
            ? stateless
            : string.IsNullOrEmpty(request.Prompt)
                ? []
                : [new CoreChatMessage("user", request.Prompt)];

        if (messages.Count == 0)
        {
            return Result.Success();
        }

        string? auditModel = ProviderResolver.TryResolveProviderForModel(settings.Value, request.Model, out _, out string resolvedModel)
            ? resolvedModel
            : request.Model;

        Result<GuardrailsResult> outcome = await guardrailsPipeline
            .FilterInputAsync(messages, cancellationToken, new GuardrailAuditContext(request.SessionId?.ToString(), auditModel))
            .ConfigureAwait(false);

        return outcome.IsSuccess ? Result.Success() : Result.Failure(outcome.Error);
    }

    /// <summary>
    /// Runs the guardrails output filter on the model's completed text. A blocked output is not
    /// finalized as the assistant's reply (the caller resolves the grimoire turn as interrupted), and
    /// the violation is recorded in the guardrails audit log by the pipeline itself.
    /// </summary>
    private async Task<Result> FilterGuardrailsOutputAsync(
        string text,
        Guid? sessionId,
        string model,
        CancellationToken cancellationToken,
        bool applyInUnrestrictedMode = false)
    {
        if (guardrailsPipeline is null || (!applyInUnrestrictedMode && HostProcessToolPolicy.AllowsUnrestrictedForegroundExecution))
        {
            return Result.Success();
        }

        Result<GuardrailsResult> outcome = await guardrailsPipeline
            .FilterOutputAsync(text, cancellationToken, new GuardrailAuditContext(sessionId?.ToString(), model))
            .ConfigureAwait(false);

        return outcome.IsSuccess ? Result.Success() : Result.Failure(outcome.Error);
    }

    private enum RetrievalSource
    {
        QueryEmbedding,

        Workspace,

        Saga,

        Attachment,

        Tapestry,

        Lexicon,
    }

    private enum RetrievalStage
    {
        Availability,

        Embedding,

        Registration,

        Search,

        Materialization,

        Eligibility,

        EntityExtraction,

        Matching,
    }

    private enum RetrievalReason
    {
        Disabled,

        NoWorkspace,

        NoSession,

        NoAuthority,

        NoService,

        EmbeddingUnavailable,

        EmbeddingFailed,

        MissingProvenance,

        NoHits,

        NotMaterialized,

        Retrieved,

        Failed,

        NotRequested,

        NoEligibleEntries,

        NoEntities,
    }

    // Per logical turn: closed observations and correlation GUIDs only; no request, source text or authority is retained.
    private sealed class RetrievalDiagnostics
    {
        private readonly Dictionary<RetrievalSource, RetrievalReason> _outcomes = [];

        private readonly HashSet<(RetrievalSource, RetrievalStage)> _reportedFailures = [];

        internal Guid? SessionId { get; set; }

        internal RetrievalReason QueryUnavailableReason { get; set; } = RetrievalReason.EmbeddingUnavailable;

        internal void Set(RetrievalSource source, RetrievalReason reason) => _outcomes[source] = reason;

        internal bool ReportOnce(RetrievalSource source, RetrievalStage stage) => _reportedFailures.Add((source, stage));

        internal string? Describe(ContextTokenSource source) => source switch
        {
            ContextTokenSource.WorkspaceRag => Describe(RetrievalSource.Workspace),

            ContextTokenSource.AttachmentRag => Describe(RetrievalSource.Attachment),

            ContextTokenSource.TapestryRag => Describe(RetrievalSource.Tapestry),

            ContextTokenSource.LexiconSaga => $"Saga: {Describe(RetrievalSource.Saga) ?? "No observed outcome."} Lexicon: {Describe(RetrievalSource.Lexicon) ?? "No observed outcome."}",

            _ => null,
        };

        private string? Describe(RetrievalSource source) => !_outcomes.TryGetValue(source, out RetrievalReason reason) ? null : reason switch
        {
            RetrievalReason.Disabled => "Skipped because the source feature is disabled.",

            RetrievalReason.NoWorkspace => "No Workspace was selected; retrieval was skipped.",

            RetrievalReason.NoSession => "No Session was selected; retrieval was skipped.",

            RetrievalReason.NoAuthority => "Skipped because this invocation has no eligible source scope.",

            RetrievalReason.NoService => "Skipped because the retrieval service is unavailable.",

            RetrievalReason.EmbeddingUnavailable => "Skipped because the shared query embedding is unavailable.",

            RetrievalReason.EmbeddingFailed => "Skipped because the shared query embedding failed.",

            RetrievalReason.MissingProvenance => "Skipped because the query embedding has no first-party provenance.",

            RetrievalReason.NoHits => "Retrieval succeeded with no hits.",

            RetrievalReason.NotMaterialized => "Retrieval found candidates but no current source content was materialized.",

            RetrievalReason.Retrieved => "Content was retrieved but is not included after production admission and context budgeting.",

            RetrievalReason.Failed => "Source retrieval failed; continuing without affected context.",

            RetrievalReason.NotRequested => "Skipped by this turn's source selection policy.",

            RetrievalReason.NoEligibleEntries => "No eligible source entries were available.",

            RetrievalReason.NoEntities => "No entities were selected for source matching.",

            _ => "No observed outcome.",
        };
    }

    private void ReportRetrievalFailure(RetrievalDiagnostics? diagnostics, RetrievalSource source, RetrievalStage stage, Exception? failure = null)
    {
        diagnostics?.Set(source, RetrievalReason.Failed);

        if (diagnostics is not null && !diagnostics.ReportOnce(source, stage)) return;

        logger.LogWarning(
            "{RetrievalSource} semantic retrieval failed at {RetrievalStage}; reason {RetrievalReason}, Session {SessionId}, run {RunId}, exception type {ExceptionType}. Check embedding configuration and local retrieval state; continuing without affected context.",
            source,
            stage,
            RetrievalReason.Failed,
            diagnostics?.SessionId,
            TurnAccountingAmbient.Current?.RunId,
            failure?.GetType().FullName ?? "None");
    }

    private void LogModelResolutionFailure(
        ChatClientFactory.ResolutionFailureReason reason,
        Exception? failure = null,
        ProviderSettings? provider = null,
        string? configuredModel = null)
    {
        string modelLabel = provider is not null
            && ProviderResolver.TryResolveModelEntry(provider, configuredModel, out ModelEntry? entry)
            && entry is not null
                ? LongRestProviderFailure.Label(entry.Name)
                : "Unknown";

        logger.LogWarning(
            "Hub model resolution failed; reason {ResolutionReason}, configured provider {ProviderName}, model {Model}, exception type {ExceptionType}. Check Arcanum:Providers and Arcanum:DefaultModel, then select a configured model.",
            reason,
            provider is null ? "Unknown" : LongRestProviderFailure.Label(provider.Name),
            modelLabel,
            failure?.GetType().FullName ?? "None");
    }

    private static Error ObservedCallFailure(string message, bool providerInvocation) => new(ErrorCodes.Hub.Error, message)
    {
        FailureEvidence = providerInvocation
            ? new(TurnFailurePhase.ProviderRequest, TurnEffectState.Unknown, TurnRecoveryAction.CheckProvider)
            : new(TurnFailurePhase.HostExecution, TurnEffectState.Unknown, TurnRecoveryAction.InspectSession),
    };

    private static string BuildInferenceFailureMessage(ChatClientLease lease, Exception? ex = null) =>
        BuildInferenceFailureMessage(lease.Provider, ex);

    private static string BuildInferenceFailureMessage(ProviderSettings provider, Exception? ex = null) =>
        InferenceProviderFailureMessage.Build(provider.Name, ex);

    /// <summary>
    /// Resolves structured-output behavior from the code-owned policy plus the standard
    /// <c>json_schema.strict</c> request contract. The removed configuration root is not consulted.
    /// </summary>
    private static StructuredOutputSettings ResolveStructuredOutputPolicy(PingRequest request)
    {
        StructuredOutputSettings policy = ArcanumRuntimeDefaults.StructuredOutput;
        bool requestRequiresStrictValidation =
            request.ResponseFormatJsonSchema is { ValueKind: JsonValueKind.Object } wrapper
            && wrapper.TryGetProperty("schema", out _)
            && wrapper.TryGetProperty("strict", out JsonElement strict)
            && strict.ValueKind == JsonValueKind.True;

        return policy with
        {
            StrictMode = policy.StrictMode || requestRequiresStrictValidation,
        };
    }

    private Task<ModelCallOutcome> ExecuteWizardBufferedAsync(
        IChatClient chatClient, IList<ChatMessage> messages, ChatOptions options, ITurnBudget budget,
        ModelCallPurpose purpose, CancellationToken cancellationToken, ModelCallContext? context,
        NativeModelCallExecutor.FailureObservation? observation, MemoryDelegationUsageCommit? usageCommit) =>
        ModelCallExecutor is NativeModelCallExecutor native && observation is not null
            ? native.ExecuteObservedBufferedAsync(chatClient, messages, options, budget, purpose, cancellationToken, context, observation, usageCommit)
            : ModelCallExecutor.ExecuteBufferedAsync(chatClient, messages, options, budget, purpose, cancellationToken, context);

    private Task<ModelCallOutcome> ExecuteWizardAccountedBufferedAsync(
        IChatClient chatClient, IList<ChatMessage> messages, ChatOptions options, ITurnBudget budget,
        ModelCallPurpose purpose, CancellationToken cancellationToken, ModelCallContext? context,
        MemoryDelegationUsageCommit? usageCommit) =>
        ModelCallExecutor is NativeModelCallExecutor native
            ? native.ExecuteAccountedBufferedAsync(chatClient, messages, options, budget, purpose, cancellationToken, context, usageCommit)
            : ModelCallExecutor.ExecuteBufferedAsync(chatClient, messages, options, budget, purpose, cancellationToken, context);

    private IAsyncEnumerable<ModelCallUpdate> ExecuteWizardStreamingAsync(
        IChatClient chatClient, IList<ChatMessage> messages, ChatOptions options, ITurnBudget budget,
        ModelCallPurpose purpose, CancellationToken cancellationToken, ModelCallContext? context,
        NativeModelCallExecutor.FailureObservation? observation) =>
        ModelCallExecutor is NativeModelCallExecutor native && observation is not null
            ? native.ExecuteObservedStreamingAsync(chatClient, messages, options, budget, purpose, cancellationToken, context, observation)
            : ModelCallExecutor.ExecuteStreamingAsync(chatClient, messages, options, budget, purpose, cancellationToken, context);

    private (string Provider, string Model) ResolveDiagnosticLabels(ProviderSettings captured, string model)
    {
        string providerLabel = "Unknown";

        string modelLabel = "Unknown";

        try
        {
            ProviderSettings[] configured = settings.Value.Providers
                .Where(provider => string.Equals(provider.Name, captured.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();

            if (configured.Length == 1 && CompatibilityDiagnostics.Matches(configured[0], captured))
            {
                providerLabel = LongRestProviderFailure.Label(configured[0].Name);

                if (ProviderResolver.TryResolveModelEntry(configured[0], model, out ModelEntry? entry) && entry is not null)
                    modelLabel = LongRestProviderFailure.Label(entry.Name);
            }
        }
        catch
        {
            // Diagnostic uncertainty preserves unknown labels; it cannot change the turn outcome.
        }

        return (providerLabel, modelLabel);
    }

    private void LogPipelineFailure(ProviderSettings provider, string model, Guid? sessionId, Exception failure)
    {
        (string providerLabel, string modelLabel) = ResolveDiagnosticLabels(provider, model);

        logger.LogError(
            "Inference pipeline failed at phase {FailureOrigin}; Session {SessionId}, configured provider {Provider}, model {Model}; exception type {ExceptionType}. Check local Session, admission, finalization, and storage state before retrying.",
            NativeModelCallExecutor.FailureOrigin.LocalPipeline, sessionId, providerLabel, modelLabel,
            failure.GetType().FullName);
    }

    private void LogObservedModelFailure(LogLevel level, ChatClientLease lease,
        NativeModelCallExecutor.FailureObservation observation, Exception? failure,
        Guid? sessionId, Guid? runId, bool restartingWithoutTools)
    {
        (string providerLabel, string modelLabel) = ResolveDiagnosticLabels(lease.Provider, lease.ResolvedModel);

        int? status = observation.RecordedOrigin == NativeModelCallExecutor.FailureOrigin.ModelInvocation
            ? InferenceProviderFailureMessage.TryGetHttpStatus(failure) : null;

        logger.Log(level,
            "Model call {ModelCallId} ended for purpose {Purpose}; Session {SessionId}, run {RunId}, phase {FailureOrigin}, provider {Provider}, model {Model}, HTTP {HttpStatus}, restarting without tools {RestartingWithoutTools}; exception type {ExceptionType}. {Guidance}",
            observation.ModelCallId, observation.Purpose, sessionId, runId, observation.RecordedOrigin,
            providerLabel, modelLabel, status, restartingWithoutTools,
            failure?.GetType().FullName ?? "None",
            restartingWithoutTools ? "Set supportsTools=false on the configured model if tools are unavailable."
                : level == LogLevel.Warning ? "Trying the next configured provider after a transport failure."
                : observation.RecordedOrigin == NativeModelCallExecutor.FailureOrigin.ModelInvocation
                    ? "Check configured provider availability, credentials, and model capabilities."
                    : "Check local model-call admission, finalization, and storage state before retrying.");
    }

    // Host-owned diagnostics only. A weak monitor snapshot controls warning repetition, never
    // tools, retries, provider capabilities, or any source/execution/network authority.
    internal sealed class CompatibilityDiagnostics(IOptionsMonitor<ArcanumSettings> monitor)
    {
        private readonly ConditionalWeakTable<ArcanumSettings, Snapshot> _snapshots = new();

        internal Attempt? Capture(ChatClientLease lease)
        {
            try
            {
                ArcanumSettings current = monitor.CurrentValue;

                ProviderSettings[] providers = current.Providers
                    .Where(provider => string.Equals(provider.Name, lease.Provider.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();

                if (providers.Length != 1 || string.IsNullOrWhiteSpace(providers[0].Name)
                    || !Matches(providers[0], lease.Provider)
                    || !ProviderResolver.TryResolveModelEntry(providers[0], lease.ResolvedModel, out ModelEntry? entry)
                    || entry is null || string.IsNullOrWhiteSpace(entry.Name)) return null;

                // Capture this attempt's actual matched snapshot before I/O. A later reload cannot
                // relabel its result as belonging to a new configuration window.
                return new(_snapshots.GetValue(current, static _ => new()), providers[0].Name, entry.Name);
            }
            catch
            {
                return null;
            }
        }

        internal static bool Matches(ProviderSettings configured, ProviderSettings captured) =>
            JsonSerializer.Serialize(configured, ConfigurationJsonContext.Default.ProviderSettings)
                == JsonSerializer.Serialize(captured, ConfigurationJsonContext.Default.ProviderSettings);

        internal sealed class Snapshot
        {
            internal ConcurrentDictionary<(string Provider, string Model), byte> Reported { get; } = new();
        }

        internal sealed class Attempt(Snapshot snapshot, string provider, string model)
        {
            internal bool TryReport() => snapshot.Reported.TryAdd((provider, model), 0);
        }
    }

    private static bool IsConnectivityFailure(Exception ex, CancellationToken callerToken) =>
        ProviderFailureClassifier.IsConnectivityFailure(ex, callerToken);

    private readonly record struct InferenceAttemptResult(
        Result<PromptTurnResult> Result,
        bool IsConnectivityFailure,
        bool ProviderCommitted);

    /// <summary>
    /// Per-logical-run turn seed (DESIGN §10.7.2: "<c>TurnContextSeed</c> is built once per logical
    /// run, while each provider receives an isolated <c>ProviderAttemptContext</c>"). The fallback
    /// orchestrator creates one and hands it to every candidate attempt, so a run that falls back
    /// from a dead provider reuses the Grimoire turn it already opened — one Session, one user
    /// <c>Entry</c>, one assistant row — and pays for the RAG query embedding exactly once, instead
    /// of re-seeding (and permanently duplicating) the turn per candidate.
    /// </summary>
    private sealed class TurnContextSeed
    {
        internal RetrievalDiagnostics RetrievalDiagnostics { get; } = new();

        internal List<InferenceNotice> Notices { get; } = [];

        /// <summary>
        /// The Grimoire turn opened by the first candidate that got far enough to begin one.
        /// <see langword="null"/> until then; a stateless request seeds an empty handle.
        /// </summary>
        public GrimoireTurnWriter.TurnHandle? Turn { get; set; }

        /// <summary>
        /// The Session thread as the first candidate loaded it, before any candidate began the turn.
        /// Every later candidate, and the compression decision each makes, reads this snapshot rather
        /// than a reload that would already contain the turn's own user <c>Entry</c>.
        /// </summary>
        public Session? Thread { get; set; }

        public bool ThreadLoaded { get; set; }

        public bool QueryEmbeddingResolved { get; set; }

        public Embedding<float>? QueryEmbedding { get; set; }
    }

    private sealed class StreamFailureClassification
    {
        internal bool PreparingAssistantEntry { get; set; }

        internal Error LocalFailure(string message) => new(ErrorCodes.Hub.Error, message)
        {
            FailureEvidence = PreparingAssistantEntry
                ? new(TurnFailurePhase.HostPreparation, TurnEffectState.NotDispatched, TurnRecoveryAction.InspectSession)
                : new(TurnFailurePhase.HostExecution, TurnEffectState.Unknown, TurnRecoveryAction.InspectSession),
        };

        public bool IsConnectivityFailure { get; set; }

        public bool PartialReplyDropped { get; set; }

        /// <summary>
        /// True once this provider attempt has committed (answer or reasoning content, actionable
        /// tool proposal, or empty successful round). Status/SessionBound alone do not commit.
        /// </summary>
        public bool ProviderCommitted { get; set; }

        /// <summary>
        /// Buffered-mode terminal outcome (preserves <see cref="PromptTurnResult"/> / <see cref="Error"/> codes).
        /// </summary>
        public Result<PromptTurnResult>? BufferedTerminal { get; set; }
    }

    private sealed record TokenAccountingDependencies(
        IModelTokenEstimator Estimator,
        IModelCallExecutor Executor)
    {
        public static TokenAccountingDependencies Create(
            IModelTokenEstimator? estimator,
            IModelCallExecutor? executor,
            InferenceTokenizerResolver tokenizerResolver,
            ILogger logger,
            TapestryInvocationValidator tapestryInvocationValidator)
        {
            IModelTokenEstimator resolvedEstimator =
                estimator ?? new ModelTokenEstimator(tokenizerResolver);
            return new TokenAccountingDependencies(
                resolvedEstimator,
                executor ?? new ModelCallExecutor(
                    resolvedEstimator,
                    settings: null,
                    logger: logger,
                    promptCacheDispatchValidator: null,
                    tapestryValidator: null,
                    tapestryInvocationValidator: tapestryInvocationValidator));
        }
    }

    private sealed class ModelCallAdmissionException(Error error) : Exception(error.Message)
    {
        public Error Error { get; } = error;
    }
}
