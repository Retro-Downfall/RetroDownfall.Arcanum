using RetroDownfall.Arcanum.Api.Intelligence.MemoryDelegation;
using RetroDownfall.Arcanum.Core.Guild;
using RetroDownfall.Arcanum.Infrastructure.Guild;
using System.Buffers;

using System.Globalization;

using System.Runtime.CompilerServices;

using System.Text;

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Microsoft.Extensions.AI;

using Microsoft.Extensions.Logging;

using Microsoft.Extensions.Options;

using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Covenant;

using RetroDownfall.Arcanum.Core.Intelligence;

using RetroDownfall.Arcanum.Core.Intelligence.Models;

using RetroDownfall.Arcanum.Core.Intelligence.WebResearch;

using RetroDownfall.Arcanum.Core.Primitives;

using RetroDownfall.Arcanum.Core.Sanctum;

using RetroDownfall.Arcanum.Core.Security;

using RetroDownfall.Arcanum.Core.Telemetry;

using RetroDownfall.Arcanum.Core.Tower;

using RetroDownfall.Arcanum.Core.Storage.Entities;

using RetroDownfall.Arcanum.Core.Storage;

using RetroDownfall.Arcanum.Api.Serialization;

using RetroDownfall.Arcanum.Infrastructure.Intelligence.Spells;
using RetroDownfall.Arcanum.Infrastructure.Intelligence;

using RetroDownfall.Arcanum.Infrastructure.Mcp;

using RetroDownfall.Arcanum.Infrastructure.Mcp.Protocol;

using RetroDownfall.Arcanum.Infrastructure.Security;

using RetroDownfall.Arcanum.Infrastructure.Weave;

using RetroDownfall.Arcanum.Infrastructure.Workspaces;

using RetroDownfall.Arcanum.Infrastructure.Workspaces.CodingTools;

using MeAiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>
/// Shared ward/Sanctum validation, tool invocation, and per-call message shaping used by both
/// buffered and streaming inference paths in <see cref="WizardIntelligenceProvider"/>.
/// </summary>
public sealed class ToolExecutionPipeline(
    IOptionsSnapshot<ArcanumSettings> settings,
    IOptionsMonitor<ArcanumSettings> liveSettings,
    IWard ward,
    ISanctumGuard sanctumGuard,
    ISessionAttachmentStore sessionAttachmentStore,
    ILogger<ToolExecutionPipeline> logger,
    IToolInvocationStore? toolInvocationStore,
    IToolResultMaterializer? toolResultMaterializer = null,
    GrimoireTurnWriter? grimoireTurnWriter = null,
    IAttachmentSourceResolver? attachmentSourceResolver = null,
    CovenantToolEgressGuard? covenantEgressGuard = null,
    ICovenantAuthoritySnapshotProvider? covenantAuthority = null)
{
    private readonly IOptionsMonitor<ArcanumSettings> _liveSettings = liveSettings ?? throw new ArgumentNullException(nameof(liveSettings));

    /// <summary>Constructs a pipeline for callers that supply fixed options. The host supplies a live monitor.</summary>
    public ToolExecutionPipeline(
        IOptionsSnapshot<ArcanumSettings> settings,
        IWard ward,
        ISanctumGuard sanctumGuard,
        ISessionAttachmentStore sessionAttachmentStore,
        ILogger<ToolExecutionPipeline> logger,
        IToolInvocationStore? toolInvocationStore,
        IToolResultMaterializer? toolResultMaterializer = null,
        GrimoireTurnWriter? grimoireTurnWriter = null,
        IAttachmentSourceResolver? attachmentSourceResolver = null,
        CovenantToolEgressGuard? covenantEgressGuard = null,
        ICovenantAuthoritySnapshotProvider? covenantAuthority = null)
        : this(settings, new SnapshotOptionsMonitor(settings), ward, sanctumGuard, sessionAttachmentStore, logger, toolInvocationStore,
            toolResultMaterializer, grimoireTurnWriter, attachmentSourceResolver, covenantEgressGuard, covenantAuthority)
    {
    }

    private sealed class SnapshotOptionsMonitor(IOptionsSnapshot<ArcanumSettings> settings) : IOptionsMonitor<ArcanumSettings>
    {
        public ArcanumSettings CurrentValue => settings.Value;

        public ArcanumSettings Get(string? name) => settings.Get(name);

        public IDisposable? OnChange(Action<ArcanumSettings, string?> listener) => null;
    }

    /// <summary>
    /// Synthesized tool result text when an unexpected (infrastructure-fault) exception is tolerated
    /// rather than failing the whole turn under the code-owned tolerant mode policy. The model sees
    /// this text as the tool's result and can decide how to proceed (retry, apologize, try a
    /// different approach) instead of the turn failing outright with <c>Hub.Error</c>. Exact wording
    /// is a contract with the model prompt, not just a log message — do not change casually.
    /// </summary>
    public static string PublicToolFailureMessage(string toolName) =>
        $"[Tool error: {toolName} failed with an internal error. The operator has been notified.]";

    private const string AttachmentReceiptPrefix = "Materialized Session attachment ";

    private const string AttachmentReplayUnavailable = "Not attached: the original snapshot cannot be read with the current Session authority.";

    private const string ApplyPatchSessionRequiredResult =
        "{\"status\":\"invalid_request\",\"code\":\"session_required\",\"message\":\"apply_patch requires a bound persisted session and assistant-turn invocation.\"}";

    public sealed class TurnContext
    {
        internal GuildToolInvocationContext? GuildTools { get; init; }

        internal GuildOperatorWorkspaceWrite? WorkspaceWrite { get; init; }

        public Campaign? Campaign { get; init; }

        public string? CampaignId { get; init; }

        public string? WorkspaceRoot { get; init; }

        public Guid? PersistedSessionId { get; init; }

        public Guid? AssistantEntryId { get; init; }

        internal SessionTurnClaimLease? ClaimLease { get; init; }

        public string? InvocationId { get; init; }

        public string? ModelUsed { get; init; }

        /// <summary>The invocation this turn runs under, or absent on a surface that has none.</summary>
        /// <remarks>
        /// Carried rather than re-derived, because the invocation context owns the read, proposal,
        /// and retirement eligibility answers. Restating that truth table at this seam is how two
        /// callers come to disagree about what an unattended stateless preview may do.
        /// </remarks>
        public ArcanumInvocationContext? Invocation { get; init; }

        public bool ProtectedContent { get; set; }

        internal NativeCheckObservation? CheckObservation { get; set; }

        internal NativeReadFileObservation? ReadObservation { get; set; }

        public bool SanctumEnabled { get; init; }

        public SanctumMode SanctumMode { get; init; }

        /// <summary>
        /// True when the turn is bound to a Campaign whose Sanctum policy could not be read (the row is gone, the read failed, or the stored
        /// configuration does not parse). Whether that Sanctum was enabled is unknowable, so every tool call of the turn is refused rather than
        /// run unrestricted.
        /// </summary>
        public bool SanctumPolicyUnreadable { get; init; }

        public IReadOnlyList<AITool> InferenceTools { get; init; } = [];

        public IReadOnlySet<Guid>? VisibleAttachmentIds { get; init; }

        /// <summary>
        /// Full <c>scripts/</c> roots the spell-script tool will resolve against (active spell + resonant
        /// dependencies). The Sanctum preflight validates every candidate root, not just the active spell's.
        /// </summary>
        public IReadOnlyList<string> SpellScriptRoots { get; init; } = [];
    }

    public sealed record WardedToolExecutionResult(
        string ResultText,
        IReadOnlyList<IntelligenceEvent> WardEvents,
        bool Denied = false,
        bool Failed = false)
    {
        public ProviderCallSensitivity? Sensitivity { get; init; }

        public ToolOutcome? ToolOutcome { get; init; }

        public TurnFailureEvidence? FailureEvidence { get; init; }

        internal bool OwnerProvedNoDispatch { get; init; }

        internal IReadOnlyList<WorkspaceMutationFact>? CommittedWorkspaceMutations { get; init; }

        internal bool? CompletedWorkspaceCheckPassed { get; init; }
    }

    internal sealed record ConfirmedNativeRead(Guid ReceiptId, NativeReadFileEvidence Evidence);

    public sealed record ProcessedToolCall(
        string CallId,
        string ToolName,
        string ArgsSnapshot,
        string ResultText,
        IReadOnlyList<IntelligenceEvent> WardEvents,
        bool Failed = false,
        IReadOnlyList<AIContent>? AdditionalContextContents = null,
        bool ReceiptHandled = false,
        bool Denied = false,
        AttachmentRefreshEvent? AttachmentRefresh = null)
    {
        internal string? ModelResultText { get; init; }

        internal NativeCheckEvidence? NativeCheck { get; init; }

        internal ConfirmedNativeRead? NativeRead { get; init; }

        // Ordinary reads also settle a receipt, even when no range observation was requested.
        internal bool ConfirmedReadFile { get; init; }

        internal bool CanReadWorkspaceCheckOutput { get; init; }

        internal bool CompletedReadOnlyMcpCall { get; init; }

        internal ToolInvocationCompletion? ProtectedInvocationCompletion { get; init; }

        internal IReadOnlyList<WorkspaceMutationFact>? CommittedWorkspaceMutations { get; init; }

        internal bool? CompletedWorkspaceCheckPassed { get; init; }

        public ProviderCallSensitivity? Sensitivity { get; init; }

        public ToolOutcome? ToolOutcome { get; init; }

        public TurnFailureEvidence? FailureEvidence { get; init; }
    }

    public static List<FunctionCallContent> CollectActionableFunctionCalls(ChatResponse response)
    {
        return CollectFunctionCalls(response)
            .Where(static c => !c.InformationalOnly)
            .ToList();
    }

    internal static Result ValidateProviderToolCalls(IReadOnlyList<FunctionCallContent> calls)
    {
        // The SDK retains malformed argument JSON as a parse exception and may leave Arguments
        // null. Null alone also represents legitimate no-argument calls, so do not erase the
        // exception by serializing that call as an empty object before validating the whole set.
        for (int index = 0; index < calls.Count; index++)
        {
            if (calls[index].Exception is null) continue;

            return Result.Failure(new Error(ErrorCodes.Hub.ProviderToolCallInvalid,
                "A provider tool call carried arguments that are not valid JSON.")
            {
                FailureEvidence = new(TurnFailurePhase.ToolArguments, TurnEffectState.NotDispatched,
                    TurnRecoveryAction.CorrectArguments, index),
            });
        }

        return Result.Success();
    }

    private static readonly ConditionalWeakTable<FunctionCallContent, string> _fallbackCallIds = new();

    private static bool RequiresEmptyArgumentObject(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object
        && schema.TryGetProperty("type", out JsonElement type)
        && type.ValueKind == JsonValueKind.String
        && type.ValueEquals("object")
        && schema.TryGetProperty("properties", out JsonElement properties)
        && properties.ValueKind == JsonValueKind.Object
        && !properties.EnumerateObject().Any()
        && !schema.TryGetProperty("patternProperties", out _)
        && !schema.TryGetProperty("$ref", out _)
        && !schema.TryGetProperty("$dynamicRef", out _)
        && schema.TryGetProperty("additionalProperties", out JsonElement additional)
        && additional.ValueKind == JsonValueKind.False;

    public string ResolveCallId(FunctionCallContent fcc)
    {
        if (!string.IsNullOrEmpty(fcc.CallId))
        {
            return fcc.CallId;
        }

        if (!_fallbackCallIds.TryGetValue(fcc, out string? fallbackId))
        {
            fallbackId = Guid.NewGuid().ToString("N");

            _fallbackCallIds.Add(fcc, fallbackId);

            logger.LogWarning(
                "Provider returned a tool call with an empty id for tool '{ToolName}'; assigning fallback id {FallbackId}.",
                fcc.Name,
                fallbackId);
        }

        return fallbackId;
    }

    public static string SerializeToolArgumentsForGrimoire(FunctionCallContent fcc)
    {
        if (fcc.Arguments is null || fcc.Arguments.Count == 0)
        {
            return string.Empty;
        }

        ArrayBufferWriter<byte> buffer = new(256);

        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();

            foreach (KeyValuePair<string, object?> pair in fcc.Arguments)
            {
                if (string.Equals(
                        pair.Key,
                        SessionAttachmentToolAmbient.OpaqueInvocationTokenArgumentName,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                writer.WritePropertyName(pair.Key);

                WriteArgumentValue(writer, pair.Value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string FormatToolCallEventData(FunctionCallContent fcc, string argsSnapshot)
    {
        return string.IsNullOrEmpty(argsSnapshot) ? fcc.Name ?? string.Empty : $"{fcc.Name}: {argsSnapshot}";
    }

    /// <summary>
    /// The fixed <c>tool_name</c> label used when the model named a tool that is not in the
    /// advertised set. Echoing the model's own string there would make the label unbounded.
    /// </summary>
    internal const string UnregisteredToolMetricLabel = "unregistered";

    /// <summary>
    /// A call that resolved to no registered function never ran, so it is an <c>error</c> rather
    /// than a <c>success</c> even though the pipeline hands the model a synthetic string result.
    /// </summary>
    private static string ResolveInvocationOutcome(bool isRegisteredTool, bool denied, bool failed) =>
        denied ? "denied"
        : isRegisteredTool && !failed ? "success"
        : "error";

    /// <summary>
    /// Records <c>arcanum_tool_invocations_total</c>. <paramref name="outcome"/> is one of
    /// <c>success</c>, <c>denied</c> (Sanctum or another live policy blocked the call), or <c>error</c> (the tool
    /// invocation itself threw, or the model named a tool that was never registered). The configured
    /// MCP/local tool set is finite and an unregistered name collapses to
    /// <see cref="UnregisteredToolMetricLabel"/>, so <paramref name="toolName"/> is a bounded label
    /// value by construction.
    /// </summary>
    private static void RecordToolInvocationMetric(string toolName, string outcome)
    {
        ArcanumMetrics.ToolInvocationsTotal.Add(
            1,
            new KeyValuePair<string, object?>("tool_name", toolName),
            new KeyValuePair<string, object?>("outcome", outcome));
    }

    /// <summary>
    /// Records <c>arcanum_ward_decisions_total</c>. Both labels are closed by construction — the
    /// configured tool set is finite and <paramref name="origin"/> is an enum — so no model-supplied
    /// text (arguments, paths, prompts, or free-text resolution reasons) reaches the metric.
    /// </summary>
    private static void RecordWardDecisionMetric(string toolName, WardResolutionOrigin origin)
    {
        ArcanumMetrics.WardDecisionsTotal.Add(
            1,
            new KeyValuePair<string, object?>("tool_name", toolName),
            new KeyValuePair<string, object?>("origin", WardResolutionOrigins.ToMetricLabel(origin)));
    }

    public static void AppendToolExchangeToMessages(
        List<MeAiChatMessage> chatMessages,
        FunctionCallContent fcc,
        string callId,
        string resultText,
        IReadOnlyList<TextReasoningContent>? reasoningContents = null,
        string? assistantText = null)
    {
        // The pinned OpenAI adapter rebuilds outgoing calls from these public fields and ignores
        // ChatToolCall transport bookkeeping. Project that known representation before materialization;
        // unknown raw types and additional metadata remain subject to exact payload proof.
        FunctionCallContent normalizedCall = string.IsNullOrEmpty(fcc.CallId) || fcc.RawRepresentation is OpenAI.Chat.ChatToolCall
            ? new FunctionCallContent(string.IsNullOrEmpty(fcc.CallId) ? callId : fcc.CallId, fcc.Name, fcc.Arguments)
            {
                AdditionalProperties = fcc.AdditionalProperties,

                Annotations = fcc.Annotations,

                Exception = fcc.Exception,

                InformationalOnly = fcc.InformationalOnly,

                RawRepresentation = fcc.RawRepresentation is OpenAI.Chat.ChatToolCall ? null : fcc.RawRepresentation,
            }
            : fcc;

        List<AIContent> assistantContents = new((reasoningContents?.Count ?? 0) + 2);

        if (reasoningContents is not null)
        {
            // Preserve the provider's original objects (including opaque ProtectedData) only in
            // this in-memory, same-provider continuation chain.
            assistantContents.AddRange(reasoningContents);
        }

        if (!string.IsNullOrEmpty(assistantText))
        {
            assistantContents.Add(new TextContent(assistantText));
        }

        assistantContents.Add(normalizedCall);

        chatMessages.Add(new MeAiChatMessage(ChatRole.Assistant, assistantContents));

        chatMessages.Add(
            new MeAiChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, resultText)]));
    }

    public async Task<ProcessedToolCall> ProcessSingleToolCallAsync(
        FunctionCallContent fcc,
        PingRequest request,
        ChatOptions chatOptions,
        ParsedSpell? activeSpell,
        string? sessionId,
        TurnContext turnContext,
        bool suppressInvocationFailures,
        CancellationToken cancellationToken,
        Func<IntelligenceEvent, CancellationToken, Task>? liveWardEmit = null,
        Func<ToolExecutionEvent, ValueTask>? observer = null,
        string? argumentsSnapshot = null,
        int toolRoundOrdinal = 0,
        int callOrdinal = 0)
    {
        NativeReadFileObservation? readObservation = turnContext.ReadObservation;

        string argsSnapshot =
            argumentsSnapshot ?? SerializeToolArgumentsForGrimoire(fcc);

        string? providerToolCallId = string.IsNullOrEmpty(fcc.CallId)
            ? null
            : fcc.CallId;
        string callId = ResolveCallId(fcc);

        string toolName = fcc.Name ?? string.Empty;

        // A model can name a tool that was never advertised. InvokeToolCallAsync answers such a call
        // with a synthetic "no local tool registered" string rather than invoking anything, so the
        // metric must not report it as a success, and the model's arbitrary string must not become
        // the label value.
        AIFunction? registeredFunction = ResolveRegisteredFunction(chatOptions, fcc.Name);

        bool isRegisteredTool = registeredFunction is not null;

        string metricToolName = isRegisteredTool ? toolName : UnregisteredToolMetricLabel;

        // Caller-owned so every exit after a provider-issued call can report its record-only
        // resolution, including apply_patch's persisted-turn prerequisite below.
        List<IntelligenceEvent>? wardEvents = liveWardEmit is null
            ? new List<IntelligenceEvent>(2)
            : null;

        if (fcc.Arguments is { Count: > 0 }
            && registeredFunction is McpBridgeTool bridge
            && RequiresEmptyArgumentObject(bridge.JsonSchema))
        {
            await RecordUngatedWardResolutionAsync(
                    toolName,
                    argsSnapshot,
                    metricToolName,
                    wardEvents,
                    cancellationToken,
                    liveWardEmit)
                .ConfigureAwait(false);

            RecordToolInvocationMetric(metricToolName, "error");

            return new ProcessedToolCall(
                callId,
                toolName,
                argsSnapshot,
                "[Tool argument error: This tool takes no arguments. Retry with an empty JSON object ({}).]",
                BufferedWardEventsOrEmpty(wardEvents),
                Failed: true)
            {
                FailureEvidence = new(TurnFailurePhase.ToolArguments, TurnEffectState.NotDispatched,
                    TurnRecoveryAction.CorrectArguments),
            };
        }

        bool isApplyPatch = isRegisteredTool && string.Equals(
                toolName,
                ToolRiskClassifier.ApplyPatchToolName,
                StringComparison.OrdinalIgnoreCase)
            && (turnContext.GuildTools ?? GuildToolInvocationAmbient.Current) is null;

        if (isApplyPatch
            && (turnContext.PersistedSessionId is not { } persistedSessionId
                || persistedSessionId == Guid.Empty
                || turnContext.AssistantEntryId is not { } assistantEntryId
                || assistantEntryId == Guid.Empty
                || string.IsNullOrWhiteSpace(turnContext.InvocationId)
                || string.IsNullOrWhiteSpace(turnContext.ModelUsed)
                || grimoireTurnWriter is null))
        {
            await RecordUngatedWardResolutionAsync(
                    toolName,
                    argsSnapshot,
                    metricToolName,
                    wardEvents,
                    cancellationToken,
                    liveWardEmit)
                .ConfigureAwait(false);

            return new ProcessedToolCall(
                callId,
                toolName,
                argsSnapshot,
                ApplyPatchSessionRequiredResult,
                BufferedWardEventsOrEmpty(wardEvents));
        }

        ToolInvocationRecovery? recovery = null;

        if (isRegisteredTool && toolInvocationStore is not null && grimoireTurnWriter is not null
            && !string.Equals(toolName, "ask_human", StringComparison.Ordinal)
            && !string.Equals(toolName, CovenantToolNames.RetireCovenant, StringComparison.Ordinal)
            && (turnContext.GuildTools ?? GuildToolInvocationAmbient.Current) is null
            && turnContext.PersistedSessionId is { } recoverySession && recoverySession != Guid.Empty
            && turnContext.AssistantEntryId is { } recoveryAssistant && recoveryAssistant != Guid.Empty
            && turnContext.ModelUsed is { Length: > 0 } recoveryModel)
        {
            ToolInvocationIdentity identity = new(recoveryAssistant.ToString("D"), providerToolCallId, toolRoundOrdinal, callOrdinal, toolName);

            recovery = new(toolInvocationStore, grimoireTurnWriter,
                ToolInvocationKey.Capture(recoverySession, recoveryAssistant, identity, argsSnapshot), identity,
                turnContext.ClaimLease, argsSnapshot, recoveryModel);

            await recovery.PrepareAsync(cancellationToken).ConfigureAwait(false);
        }

        ApplyPatchInvocationContext? applyPatchContext = null;

        if (isApplyPatch)
        {
            applyPatchContext = new ApplyPatchInvocationContext(
                turnContext.PersistedSessionId!.Value,
                turnContext.AssistantEntryId!.Value,
                new ToolInvocationIdentity(
                    turnContext.InvocationId!,
                    providerToolCallId,
                    toolRoundOrdinal,
                    callOrdinal,
                    toolName),
                argsSnapshot,
                turnContext.ModelUsed!,
                recovery?.CreatedAt ?? DateTimeOffset.UtcNow,
                new GrimoirePendingReceiptSink(grimoireTurnWriter!));
        }

        PersistedToolInvocationContext? persistedToolContext =
            turnContext.PersistedSessionId is { } boundSessionId
            && boundSessionId != Guid.Empty
            && turnContext.AssistantEntryId is { } boundAssistantEntryId
            && boundAssistantEntryId != Guid.Empty
                ? new PersistedToolInvocationContext(
                    boundSessionId,
                    boundAssistantEntryId)
                : null;

        if (readObservation is not null && persistedToolContext is not null
            && registeredFunction is McpBridgeTool { OwnsNativeReadFile: true } && recovery is not null)
        {
            persistedToolContext = persistedToolContext with { ReadFileObservation = readObservation };
        }
        else if (readObservation?.ExpectedInput is not null)
        {
            await RecordUngatedWardResolutionAsync(
                    toolName, argsSnapshot, metricToolName, wardEvents, cancellationToken, liveWardEmit)
                .ConfigureAwait(false);

            RecordToolInvocationMetric(metricToolName, "denied");

            return new ProcessedToolCall(
                callId, toolName, argsSnapshot, "The deferred read lost its native invocation binding.",
                BufferedWardEventsOrEmpty(wardEvents), Denied: true)
            {
                FailureEvidence = new(TurnFailurePhase.ToolPrecondition, TurnEffectState.NotDispatched,
                    TurnRecoveryAction.InspectWorkspace),
            };
        }
        else
        {
            readObservation = null;
        }

        NativeCheckObservation? check = turnContext.CheckObservation;

        if (check is not null)
        {
            if (persistedToolContext is null || recovery is null || !_liveSettings.CurrentValue.Features.WorkspaceChecks
                || registeredFunction is not McpBridgeTool { OwnsWorkspaceCheckResult: true })
            {
                await RecordUngatedWardResolutionAsync(
                    toolName, argsSnapshot, metricToolName, wardEvents, cancellationToken, liveWardEmit).ConfigureAwait(false);

                RecordToolInvocationMetric(metricToolName, "denied");

                return new ProcessedToolCall(callId, toolName, argsSnapshot,
                    "The deferred check lost its native invocation binding.", BufferedWardEventsOrEmpty(wardEvents), Denied: true)
                {
                    FailureEvidence = new(TurnFailurePhase.ToolPrecondition, TurnEffectState.NotDispatched,
                        TurnRecoveryAction.InspectWorkspace),
                };
            }

            check.Receipt = recovery.ReceiptId;

            persistedToolContext = persistedToolContext with { CheckObservation = check };
        }

        using IDisposable? persistedToolScope =
            persistedToolContext is null
                ? null
                : PersistedToolInvocationAmbient.Begin(
                    persistedToolContext);

        using IDisposable? applyPatchScope = applyPatchContext is null
            ? null
            : ApplyPatchInvocationAmbient.Begin(applyPatchContext);

        WardedToolExecutionResult wardedExecution;

        if (suppressInvocationFailures)
        {
            try
            {
                wardedExecution = await ExecuteToolCallWithAuditAsync(
                    fcc,
                    chatOptions,
                    activeSpell,
                    turnContext,
                    argsSnapshot,
                    metricToolName,
                    wardEvents,
                    cancellationToken,
                    liveWardEmit,
                    observer,
                    recovery)
                    .ConfigureAwait(false);

                RecordToolInvocationMetric(
                    metricToolName,
                    ResolveInvocationOutcome(isRegisteredTool, wardedExecution.Denied, wardedExecution.Failed));
            }
            catch (OperationCanceledException) when (InferenceWorkAttempt.IsCancellationRequested(cancellationToken))
            {
                // Only the caller's cancellation propagates. A cancellation the caller did not ask
                // for — a tool's own timeout surfacing as TaskCanceledException — is a tool failure
                // and falls through to the tolerated-failure arm below, as ModelCallExecutor does.
                throw;
            }
            catch (Exception) when (
                applyPatchContext?.RequiresTurnFailure == true
                || applyPatchContext?.CancellationClassified == true)
            {
                RecordToolInvocationMetric(metricToolName, "error");
                throw;
            }
            catch (HumanPromptTimeoutException ex)
            {
                wardedExecution = new WardedToolExecutionResult(
                    ex.Message,
                    BufferedWardEventsOrEmpty(wardEvents),
                    Failed: true);

                RecordToolInvocationMetric(metricToolName, "error");
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "Tool {ToolName} failed during inference (tolerated by mode policy); exception type {ExceptionType}, call {ToolCallId}.",
                    toolName,
                    ex.GetType().FullName,
                    callId);

                wardedExecution = new WardedToolExecutionResult(
                    PublicToolFailureMessage(toolName),
                    BufferedWardEventsOrEmpty(wardEvents),
                    Failed: true);

                RecordToolInvocationMetric(metricToolName, "error");
            }
        }
        else
        {
            // Unlike the streaming branch above, the buffered path does not suppress invocation
            // failures — an exception here still propagates to the caller unchanged. This try/catch
            // exists solely to record the "error" outcome symmetrically before rethrowing.
            try
            {
                wardedExecution = await ExecuteToolCallWithAuditAsync(
                    fcc,
                    chatOptions,
                    activeSpell,
                    turnContext,
                    argsSnapshot,
                    metricToolName,
                    wardEvents,
                    cancellationToken,
                    liveWardEmit,
                    observer,
                    recovery)
                    .ConfigureAwait(false);

                RecordToolInvocationMetric(
                    metricToolName,
                    ResolveInvocationOutcome(isRegisteredTool, wardedExecution.Denied, wardedExecution.Failed));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                RecordToolInvocationMetric(metricToolName, "error");

                throw;
            }
        }

        bool ownerProvedNoDispatch = wardedExecution.OwnerProvedNoDispatch
            || ((isApplyPatch || toolName is ToolRiskClassifier.WorkspaceCheckToolName or ToolRiskClassifier.SearchWorkspaceToolName)
                && wardedExecution.FailureEvidence?.Effect == TurnEffectState.NotDispatched);

        if (recovery is { AdmittedForDispatch: true } && applyPatchContext?.ReceiptHandled != true && ownerProvedNoDispatch)
        {
            await recovery.ReleaseUndispatchedAsync(CancellationToken.None).ConfigureAwait(false);
        }

        if (recovery is { AdmittedForDispatch: true } && wardedExecution.Failed
            && wardedExecution.ToolOutcome is null && wardedExecution.FailureEvidence is null)
        {
            wardedExecution = wardedExecution with
            {
                ResultText = wardedExecution.ResultText + " Reconcile invocation " + recovery.ReceiptId.ToString("D") + " in this Session.",
                FailureEvidence = new(TurnFailurePhase.ToolExecution, TurnEffectState.Unknown, TurnRecoveryAction.ReconcileTool)
                {
                    InvocationId = recovery.ReceiptId,
                },
            };
        }

        IReadOnlyList<AIContent>? additionalContext = null;

        string resultText = wardedExecution.ResultText;

        AttachmentRefreshEvent? attachmentRefresh = null;

        SessionAttachmentRecord? materializedAttachment = null;

        bool ownsAttachment = ResolveRegisteredFunction(chatOptions, fcc.Name) is McpBridgeTool { OwnsSessionAttachmentResult: true };

        bool executedSuccessfully = isRegisteredTool && !wardedExecution.Failed && !wardedExecution.Denied;

        if (executedSuccessfully && recovery?.ReusedReceipt == true
            && string.Equals(toolName, "attach_session_file", StringComparison.Ordinal))
        {
            var restored = ownsAttachment
                ? await RestoreAttachmentSnapshotAsync(resultText, request, turnContext, cancellationToken).ConfigureAwait(false)
                : new SessionAttachmentToolInjection.AttachMaterialization(null, AttachmentReplayUnavailable);

            additionalContext = restored.Contents;
            resultText = restored.NotAttachedMessage ?? "The exact original Session attachment is queued for this turn.";
        }
        else if (executedSuccessfully
            && string.Equals(toolName, "attach_session_file", StringComparison.Ordinal)
            && SessionAttachmentToolAmbient.CurrentSessionId is { } ambientSessionId
            && SessionAttachmentToolInjection.TryParseAttachArguments(fcc.Arguments, out string logicalName, out int? version))
        {
            try
            {
                SessionAttachmentToolInjection.AttachMaterialization attached = await SessionAttachmentToolInjection
                    .MaterializeAttachAsync(
                        sessionAttachmentStore,
                        ambientSessionId,
                        logicalName,
                        version,
                        settings.Value,
                        request.Model,
                        SessionAttachmentDocumentExtractors.For,
                        cancellationToken)
                    .ConfigureAwait(false);

                additionalContext = attached.Contents;

                materializedAttachment = attached.Attachment;

                // The tool accepted the attachment before anything read it. When nothing was materialized,
                // that acceptance would promise content the next turn never receives, so the model is told
                // it was not attached and the code-owned reason instead.
                if (attached.NotAttachedMessage is { } notAttached)
                {
                    resultText = notAttached;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (suppressInvocationFailures)
                {
                    logger.LogError(
                        "attach_session_file post-process failed during inference (tolerated by mode policy); exception type {ExceptionType}, call {ToolCallId}.",
                        ex.GetType().FullName,
                        callId);

                    RecordToolInvocationMetric(metricToolName, "error");

                    return new ProcessedToolCall(
                        callId,
                        toolName,
                        argsSnapshot,
                        PublicToolFailureMessage(toolName),
                        wardedExecution.WardEvents,
                        Failed: true,
                        AdditionalContextContents: null);
                }

                RecordToolInvocationMetric(metricToolName, "error");

                throw;
            }
        }
        else if (executedSuccessfully
            && string.Equals(toolName, "refresh_session_file", StringComparison.Ordinal))
        {
            try
            {
                RefreshPostProcess refresh = await ProcessRefreshSessionFileAsync(
                        fcc,
                        request,
                        turnContext,
                        cancellationToken)
                    .ConfigureAwait(false);
                resultText = refresh.ResultText;
                additionalContext = refresh.AdditionalContext;
                attachmentRefresh = refresh.Event;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (suppressInvocationFailures)
                {
                    logger.LogError(
                        "refresh_session_file post-process failed during inference (tolerated by mode policy); exception type {ExceptionType}, call {ToolCallId}.",
                        ex.GetType().FullName,
                        callId);
                    RecordToolInvocationMetric(metricToolName, "error");
                    return new ProcessedToolCall(
                        callId,
                        toolName,
                        argsSnapshot,
                        PublicToolFailureMessage(toolName),
                        wardedExecution.WardEvents,
                        Failed: true);
                }

                RecordToolInvocationMetric(metricToolName, "error");
                throw;
            }
        }

        bool receiptHandled = applyPatchContext?.ReceiptHandled == true
            || recovery is { ReusedReceipt: true } or { OwnerResultRecorded: true };

        bool observedOwnerResult = (isApplyPatch || toolName == ToolRiskClassifier.WorkspaceCheckToolName)
            && wardedExecution.FailureEvidence is { Phase: TurnFailurePhase.ToolExecution, Effect: TurnEffectState.Completed };

        if (recovery is { AdmittedForDispatch: true } && executedSuccessfully
            && (wardedExecution.FailureEvidence is null || observedOwnerResult)
            && !turnContext.ProtectedContent && wardedExecution.Sensitivity is null
            && toolName is not ("attach_session_file" or "refresh_session_file"))
        {
            receiptHandled |= await recovery.RecordResultAsync(resultText, receiptHandled, CancellationToken.None).ConfigureAwait(false);
        }

        if (recovery is { AdmittedForDispatch: true } && ownsAttachment
            && materializedAttachment is { } attachment && attachment.SessionId == turnContext.PersistedSessionId
            && !turnContext.ProtectedContent && wardedExecution.Sensitivity is null)
        {
            string reference = string.Create(CultureInfo.InvariantCulture,
                $"{AttachmentReceiptPrefix}{attachment.Id:D} {attachment.Version} {attachment.ContentSha256}");

            receiptHandled |= await recovery.RecordResultAsync(reference, receiptHandled, CancellationToken.None).ConfigureAwait(false);
        }

        // A proven pre-read refusal releases its dispatch before this check. After a real
        // handoff, a tool error alone cannot settle the invocation or advance the graph.
        if ((readObservation is not null || check is not null) && recovery is { AdmittedForDispatch: true, ResultConfirmed: false })
        {
            return new ProcessedToolCall(
                callId, toolName, argsSnapshot, "The native action receipt requires reconciliation.",
                wardedExecution.WardEvents, Failed: true, ReceiptHandled: true)
            {
                FailureEvidence = new(TurnFailurePhase.ToolExecution, TurnEffectState.Unknown, TurnRecoveryAction.ReconcileTool)
                {
                    InvocationId = recovery.ReceiptId,
                },
            };
        }

        // Fresh owner metadata ties the retained artifact to this check. A replay keeps its saved console.
        TurnFailureOutput? readableCheckOutput = recovery is not { ReusedReceipt: true }
            && registeredFunction is McpBridgeTool { OwnsWorkspaceCheckResult: true } owner
            && executedSuccessfully
            && wardedExecution.FailureEvidence?.Output is { ToolName: ToolRiskClassifier.ReadToolOutputToolName } output
            && Guid.TryParseExact(output.Handle, "N", out _)
            && output.Streams.Contains("diagnostics", StringComparer.Ordinal)
            && CanDeferWorkspaceCheckOutput(turnContext)
            && ResolveRegisteredFunction(chatOptions, output.ToolName) is McpBridgeTool reader
            && reader.CanReadWorkspaceCheckOutput(owner, output.Handle,
                persistedToolContext?.SessionId ?? SessionAttachmentToolAmbient.CurrentSessionId)
                ? output
                : null;

        bool confirmedReadFile = recovery is { ResultConfirmed: true, ReusedReceipt: false }
            && wardedExecution.FailureEvidence is null && executedSuccessfully
            && !turnContext.ProtectedContent && wardedExecution.Sensitivity is null
            && registeredFunction is McpBridgeTool { OwnsNativeReadFile: true };

        return new ProcessedToolCall(
            callId,
            toolName,
            argsSnapshot,
            resultText,
            wardedExecution.WardEvents,
            wardedExecution.Failed || !isRegisteredTool,
            additionalContext,
            receiptHandled,
            wardedExecution.Denied,
            attachmentRefresh)
        {
            NativeCheck = recovery is not null && executedSuccessfully
                && !turnContext.ProtectedContent && wardedExecution.Sensitivity is null
                    ? check?.Confirm(recovery.ReceiptId, recovery.ResultConfirmed, recovery.ReusedReceipt)
                    : null,
            ConfirmedReadFile = confirmedReadFile,
            NativeRead = confirmedReadFile && readObservation?.Completed is { } read
                ? new(recovery!.ReceiptId, read)
                : null,
            CanReadWorkspaceCheckOutput = readableCheckOutput is not null,
            CompletedReadOnlyMcpCall = executedSuccessfully && !turnContext.ProtectedContent
                && wardedExecution.Sensitivity is null && registeredFunction is McpBridgeTool { ReportsReadOnly: true },
            ModelResultText = wardedExecution.FailureEvidence is { Phase: TurnFailurePhase.ToolExecution, Effect: TurnEffectState.Completed }
                && readableCheckOutput is not null
                    ? CompactFailedWorkspaceCheckResult(resultText, readableCheckOutput)
                    : null,
            Sensitivity = wardedExecution.Sensitivity,
            ToolOutcome = wardedExecution.ToolOutcome,
            FailureEvidence = wardedExecution.FailureEvidence,
            CommittedWorkspaceMutations = executedSuccessfully && wardedExecution.FailureEvidence is null
                && !turnContext.ProtectedContent && wardedExecution.Sensitivity is null
                ? wardedExecution.CommittedWorkspaceMutations
                : null,
            CompletedWorkspaceCheckPassed = executedSuccessfully && !turnContext.ProtectedContent && wardedExecution.Sensitivity is null
                ? wardedExecution.CompletedWorkspaceCheckPassed
                : null,
            ProtectedInvocationCompletion = !receiptHandled && executedSuccessfully
                && (turnContext.ProtectedContent || wardedExecution.Sensitivity is not null)
                && (wardedExecution.FailureEvidence is null or { Effect: TurnEffectState.Completed })
                ? recovery?.OwnerCompletion
                : null,
        };
    }

    private async Task<SessionAttachmentToolInjection.AttachMaterialization> RestoreAttachmentSnapshotAsync(
        string receipt, PingRequest request, TurnContext turnContext, CancellationToken ct)
    {
        SessionAttachmentToolInjection.AttachMaterialization unavailable = new(null, AttachmentReplayUnavailable);

        if (turnContext.PersistedSessionId is not { } sessionId
            || SessionAttachmentToolAmbient.CurrentSessionId != sessionId
            || !receipt.StartsWith(AttachmentReceiptPrefix, StringComparison.Ordinal))
        {
            return unavailable;
        }

        string[] fields = receipt[AttachmentReceiptPrefix.Length..].Split(' ', 3);

        if (fields.Length != 3 || !Guid.TryParseExact(fields[0], "D", out Guid attachmentId)
            || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int version) || version <= 0)
        {
            return unavailable;
        }

        try
        {
            SessionAttachmentRecord? attachment = await sessionAttachmentStore.GetByIdAsync(attachmentId, ct).ConfigureAwait(false);

            if (attachment is null || !CanRestore(attachment)) return unavailable;

            var restored = await SessionAttachmentToolInjection.MaterializeBoundAttachAsync(
                sessionAttachmentStore, attachment, settings.Value, request.Model, SessionAttachmentDocumentExtractors.For, ct)
                .ConfigureAwait(false);

            if (restored.Contents is not { Count: > 0 }) return restored;

            // Recheck the exact bound version after a read that may have raced with deletion.
            SessionAttachmentRecord? current = await sessionAttachmentStore.GetByIdAsync(attachmentId, ct).ConfigureAwait(false);

            return current is not null && CanRestore(current) ? restored : unavailable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return unavailable;
        }

        bool CanRestore(SessionAttachmentRecord attachment) =>
            attachment.Id == attachmentId && attachment.Version == version && attachment.ContentSha256 == fields[2]
            && SessionAttachmentToolAmbient.CurrentSessionId == sessionId
            && SessionAttachmentToolInjection.CanMaterialize(attachment, sessionId)
            && (turnContext.VisibleAttachmentIds is not { } visible || visible.Contains(attachmentId)
                || attachment.EntryId == turnContext.AssistantEntryId);
    }

    private sealed record RefreshPostProcess(
        string ResultText,
        IReadOnlyList<AIContent>? AdditionalContext,
        AttachmentRefreshEvent? Event);

    private async Task<RefreshPostProcess> ProcessRefreshSessionFileAsync(
        FunctionCallContent call,
        PingRequest request,
        TurnContext turnContext,
        CancellationToken cancellationToken)
    {
        if (attachmentSourceResolver is null)
        {
            throw new InvalidOperationException("No attachment source resolver is available.");
        }

        if (SessionAttachmentToolAmbient.CurrentSessionId is not { } sessionId)
        {
            return RefreshError("session_required", "No current session is available for attachment refresh.");
        }

        if (!TryParseRefreshSelector(call.Arguments, out Guid? attachmentId, out string? logicalKey, out string? selectorError))
        {
            return RefreshError(
                "invalid_selector",
                selectorError!);
        }

        return await ProcessRefreshSessionFileCoreAsync(
                sessionId,

                attachmentId,

                logicalKey,

                request,

                turnContext,

                TurnAuthorizer(turnContext),

                includeAdditionalContext: true,

                cancellationToken)

            .ConfigureAwait(false);
    }

    /// <summary>
    /// The Sanctum a refresh made by a tool call of a turn is judged by: the one the turn is already bound to, which was chosen from every
    /// claim the turn carries when it began, and the mode that Sanctum is in.
    /// </summary>
    private AttachmentSourcePathAuthorizer TurnAuthorizer(TurnContext turnContext) =>
        async (read, cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(turnContext.CampaignId))
            {
                return true;
            }

            SanctumResult result = await sanctumGuard.ValidatePathAsync(
                    turnContext.CampaignId,
                    read.CanonicalPath,
                    AttachmentSourceSanctum.OperationType,
                    "refresh_session_file",
                    cancellationToken)
                .ConfigureAwait(false);

            return SanctumEnforcement.AllowsContinuation(result, turnContext.SanctumMode);
        };

    /// <summary>
    /// Refreshes one tracked attachment of a Session for the operator route. No turn is running, so the caller supplies the decision that
    /// judges the live read, chosen the way a reference chooses it (<see cref="AttachmentSourceSanctum"/>), instead of taking one from a turn.
    /// </summary>
    /// <param name="sessionId">The Session the attachment belongs to.</param>
    /// <param name="attachmentId">The attachment to refresh.</param>
    /// <param name="authorizeRead">Decides, once the source is open and before it is read, whether the Sanctum lets the read go on.</param>
    /// <param name="cancellationToken">Cancels the refresh.</param>
    public async Task<Result<AttachmentRefreshEvent>> RefreshSessionAttachmentAsync(
        Guid sessionId,

        Guid attachmentId,

        AttachmentSourcePathAuthorizer authorizeRead,

        CancellationToken cancellationToken = default)

    {
        ArgumentNullException.ThrowIfNull(authorizeRead);

        if (sessionId == Guid.Empty || attachmentId == Guid.Empty)

        {
            return Result<AttachmentRefreshEvent>.Failure(
                new Error(ErrorCodes.Attachment.InvalidRequest, "A session and attachment are required."));
        }

        if (!settings.Value.ResolveAttachments().Enabled)

        {
            return Result<AttachmentRefreshEvent>.Failure(
                new Error(
                    ErrorCodes.Attachment.Disabled,

                    "Session attachments are disabled."));
        }

        PingRequest request = new(
            Prompt: string.Empty,

            Model: settings.Value.DefaultModel,

            SessionId: sessionId);

        RefreshPostProcess refreshed = await ProcessRefreshSessionFileCoreAsync(
                sessionId,

                attachmentId,

                logicalKey: null,

                request,

                new TurnContext(),

                authorizeRead,

                includeAdditionalContext: false,

                cancellationToken)

            .ConfigureAwait(false);

        if (refreshed.Event is { } detail)

        {
            return Result<AttachmentRefreshEvent>.Success(detail);
        }

        RefreshSessionFileResultWire? failure = JsonSerializer.Deserialize(
            refreshed.ResultText,

            McpJsonSerializerContext.Default.RefreshSessionFileResultWire);

        return Result<AttachmentRefreshEvent>.Failure(
            new Error(
                MapAttachmentRefreshErrorCode(failure?.ErrorCode),

                failure?.Message ?? "The tracked attachment could not be refreshed."));
    }

    private static string MapAttachmentRefreshErrorCode(string? errorCode) =>

        errorCode switch

        {
            "attachment_not_visible" => ErrorCodes.Attachment.NotFound,

            "source_unavailable" => ErrorCodes.Attachment.SourceUnavailable,

            "image_policy_denied" or "invalid_content" => ErrorCodes.Attachment.InvalidContent,

            "attachment_budget_exhausted" => ErrorCodes.Attachment.LimitExceeded,

            "ambiguous_logical_key" => ErrorCodes.Attachment.InvalidRequest,

            _ => ErrorCodes.Attachment.InvalidReference,
        };

    private async Task<RefreshPostProcess> ProcessRefreshSessionFileCoreAsync(
        Guid sessionId,

        Guid? attachmentId,

        string? logicalKey,

        PingRequest request,

        TurnContext turnContext,

        AttachmentSourcePathAuthorizer authorizeRead,

        bool includeAdditionalContext,

        CancellationToken cancellationToken)

    {
        IAttachmentSourceResolver sourceResolver = attachmentSourceResolver

            ?? throw new InvalidOperationException("No attachment source resolver is available.");

        IReadOnlyList<SessionAttachmentRecord> bound = await sessionAttachmentStore
            .ListBoundAsync(sessionId, cancellationToken)
            .ConfigureAwait(false);
        IEnumerable<SessionAttachmentRecord> visible = turnContext.VisibleAttachmentIds is { } visibleIds
            ? bound.Where(row =>
                visibleIds.Contains(row.Id)
                || turnContext.AssistantEntryId is { } assistantEntryId
                    && row.EntryId == assistantEntryId)
            : bound;
        SessionAttachmentRecord? selected;

        if (attachmentId is { } id)
        {
            selected = visible.FirstOrDefault(row => row.Id == id);
        }
        else
        {
            List<string> matchingKeys = visible
                .Select(static row => row.LogicalKey)
                .Distinct(StringComparer.Ordinal)
                .Where(key => string.Equals(key, logicalKey, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matchingKeys.Count == 0 && logicalKey is not null
                && !string.Equals(logicalKey, logicalKey.Trim(), StringComparison.Ordinal))
            {
                matchingKeys = visible
                    .Select(static row => row.LogicalKey)
                    .Distinct(StringComparer.Ordinal)
                    .Where(key => string.Equals(key, logicalKey.Trim(), StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            if (matchingKeys.Count > 1)
            {
                return RefreshError(
                    "ambiguous_logical_key",
                    "The logicalKey selector is ambiguous in the current logical turn.");
            }

            selected = matchingKeys.Count == 1
                ? bound
                    .Where(row => string.Equals(row.LogicalKey, matchingKeys[0], StringComparison.Ordinal))
                    .OrderByDescending(static row => row.Version)
                    .FirstOrDefault()
                : null;
        }

        if (selected is null
            || selected.State != SessionAttachmentState.Bound
            || selected.SessionId != sessionId)
        {
            return RefreshError(
                "attachment_not_visible",
                "The selected attachment is not bound and visible to the current logical turn.");
        }

        SessionAttachmentRecord latest = bound
            .Where(row => string.Equals(row.LogicalKey, selected.LogicalKey, StringComparison.Ordinal))
            .OrderByDescending(static row => row.Version)
            .First();

        if (latest.Source is not { Kind: AttachmentSourceKind.WorkspaceFile } source
            || string.IsNullOrWhiteSpace(source.WorkspaceRelativePath)
            || string.IsNullOrWhiteSpace(source.WorkspaceIdentity))
        {
            return RefreshError(
                "source_unavailable",
                "The selected attachment is snapshot-only or lacks verified refreshable source metadata.");
        }

        long maxBytes = SessionAttachmentContentPolicy.ResolveMaximumReadBytes(settings.Value);

        AttachmentSourceResolution current = await sourceResolver.ResolveCurrentAsync(
                source,
                latest.ContentSha256,
                maxBytes,
                authorizeRead,
                cancellationToken)
            .ConfigureAwait(false);

        if (current.Metadata.Status is not (AttachmentSourceStatus.Refreshable or AttachmentSourceStatus.PriorVersion))
        {
            return RefreshError(
                "source_unavailable",
                current.Metadata.DiagnosticReason ?? "The attachment source could not be safely refreshed.");
        }

        string? contentError = ValidateRefreshedContent(
            current,
            settings.Value,
            out SessionAttachmentKind refreshedKind);

        if (contentError is not null)
        {
            return RefreshError("invalid_content", contentError);
        }

        if (includeAdditionalContext && refreshedKind == SessionAttachmentKind.Image)
        {
            SessionAttachmentRecord refreshedImage = latest with
            {
                MimeType = current.DetectedMimeType!,

                ByteLength = current.VerifiedBytes.Length,

                Kind = refreshedKind,
            };

            if (SessionAttachmentToolInjection.ValidateImageAttach(
                    refreshedImage,
                    refreshedImage.ByteLength,
                    settings.Value,
                    request.Model) is { } imagePolicyError)
            {
                return RefreshError("image_policy_denied", imagePolicyError);
            }
        }

        SessionAttachmentRefreshPersistence persisted;
        try
        {
            persisted = await sessionAttachmentStore.PersistRefreshedAsync(
                    latest,
                    turnContext.AssistantEntryId,
                    current,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AttachmentLimitExceededException)
        {
            return RefreshError("attachment_budget_exhausted", "The session attachment storage limit was reached. Remove unneeded attachment versions or choose a smaller source.");
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(
                "Session attachment refresh persistence refused for attachment {AttachmentId}; exception type {ExceptionType}.",
                latest.Id,
                ex.GetType().FullName);

            return RefreshError("source_unavailable", "The attachment source could not be verified or saved. Reattach the source; if this continues, check the host logs.");
        }

        IReadOnlyList<AIContent>? additional = includeAdditionalContext

            ? await SessionAttachmentToolInjection

                .TryBuildRefreshedContentsAsync(
                    sessionAttachmentStore,

                    persisted.Record,

                    settings.Value,

                    request.Model,

                    cancellationToken)

                .ConfigureAwait(false)

            : null;
        bool queued = additional is { Count: > 0 };
        AttachmentSourceMetadata persistedSource = persisted.Record.Source ?? current.Metadata;
        DateTimeOffset freshness = persistedSource.LastObservedWriteTime ?? DateTimeOffset.UtcNow;
        string safePath = SystemPromptBuilder.HardenAttachmentIndexName(
            persistedSource.WorkspaceRelativePath ?? persisted.Record.OriginalFileName);
        AttachmentRefreshEvent detail = new(
            persisted.Record.Id,
            persisted.Record.LogicalKey,
            persisted.Record.Version,
            persisted.NewVersionCreated,
            queued,
            safePath,
            persisted.Record.ContentSha256,
            persisted.Record.ByteLength,
            freshness);
        RefreshSessionFileResultWire wire = new(
            Success: true,
            persisted.Record.Id,
            persisted.Record.LogicalKey,
            persisted.Record.Version,
            persisted.NewVersionCreated,
            queued,
            safePath,
            persisted.Record.ContentSha256,
            persisted.Record.ByteLength,
            freshness);
        string text = JsonSerializer.Serialize(
            wire,
            McpJsonSerializerContext.Default.RefreshSessionFileResultWire);
        return new RefreshPostProcess(text, additional, detail);
    }

    private static RefreshPostProcess RefreshError(string code, string message)
    {
        RefreshSessionFileResultWire wire = new(
            Success: false,
            AttachmentId: null,
            LogicalKey: null,
            Version: null,
            NewVersionCreated: false,
            QueuedForInjection: false,
            SanitizedSourcePath: null,
            ContentSha256: null,
            ByteLength: null,
            SourceFreshnessTimestamp: null,
            ErrorCode: code,
            Message: message);
        return new RefreshPostProcess(
            JsonSerializer.Serialize(wire, McpJsonSerializerContext.Default.RefreshSessionFileResultWire),
            AdditionalContext: null,
            Event: null);
    }

    private static bool TryParseRefreshSelector(
        IDictionary<string, object?>? arguments,
        out Guid? attachmentId,
        out string? logicalKey,
        out string? error)
    {
        attachmentId = null;
        logicalKey = null;
        error = "Exactly one of attachmentId or logicalKey is required. Choose an attachment from the session attachment index.";
        if (arguments is null)
        {
            return false;
        }

        foreach ((string key, object? raw) in arguments)
        {
            if (string.Equals(key, "attachmentId", StringComparison.OrdinalIgnoreCase))
            {
                string? text = raw switch
                {
                    Guid guid => guid.ToString("D"),
                    JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
                    string value => value,
                    _ => null,
                };
                if (!Guid.TryParse(text, out Guid parsed) || parsed == Guid.Empty)
                {
                    error = "attachmentId must be a valid non-empty GUID from the session attachment index.";
                    return false;
                }

                attachmentId = parsed;
            }
            else if (string.Equals(key, "logicalKey", StringComparison.OrdinalIgnoreCase))
            {
                logicalKey = raw switch
                {
                    JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
                    string value => value,
                    _ => null,
                };
                if (string.IsNullOrEmpty(logicalKey))
                {
                    error = "logicalKey must be a non-empty string from the session attachment index.";
                    return false;
                }
            }
        }

        bool byId = attachmentId is not null;
        bool byLogical = !string.IsNullOrEmpty(logicalKey);
        return byId != byLogical;
    }

    private static string? ValidateRefreshedContent(
        AttachmentSourceResolution current,
        ArcanumSettings settings,
        out SessionAttachmentKind refreshedKind)
    {
        if (string.IsNullOrWhiteSpace(current.DetectedMimeType))
        {
            refreshedKind = default;

            return "Attachment content type is required.";
        }

        refreshedKind = SessionAttachmentContentPolicy.Classify(current.DetectedMimeType);

        return SessionAttachmentContentPolicy.Validate(
            refreshedKind,
            current.VerifiedBytes,
            current.DetectedMimeType,
            settings);
    }

    private static List<FunctionCallContent> CollectFunctionCalls(ChatResponse response)
    {
        var results = new List<FunctionCallContent>();

        foreach (MeAiChatMessage message in response.Messages)
        {
            AppendFunctionCallsFromContents(message.Contents, results);
        }

        return results;
    }

    private static void AppendFunctionCallsFromContents(IList<AIContent>? contents, List<FunctionCallContent> sink)
    {
        if (contents is null)
        {
            return;
        }

        foreach (AIContent item in contents)
        {
            if (item is FunctionCallContent fcc)
            {
                sink.Add(fcc);
            }
        }
    }

    private static void WriteArgumentValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;

            case JsonElement je:
                je.WriteTo(writer);
                break;

            case string s:
                writer.WriteStringValue(s);
                break;

            case bool b:
                writer.WriteBooleanValue(b);
                break;

            case sbyte sb:
                writer.WriteNumberValue(sb);
                break;

            case byte by:
                writer.WriteNumberValue(by);
                break;

            case short sh:
                writer.WriteNumberValue(sh);
                break;

            case ushort us:
                writer.WriteNumberValue(us);
                break;

            case int i:
                writer.WriteNumberValue(i);
                break;

            case uint ui:
                writer.WriteNumberValue(ui);
                break;

            case long l:
                writer.WriteNumberValue(l);
                break;

            case ulong ul:
                writer.WriteNumberValue(ul);
                break;

            case double d:
                writer.WriteNumberValue(d);
                break;

            case float f:
                writer.WriteNumberValue(f);
                break;

            case decimal dec:
                writer.WriteNumberValue(dec);
                break;

            case DateTime dt:
                writer.WriteStringValue(dt.ToString("O", CultureInfo.InvariantCulture));
                break;

            case DateTimeOffset dto:
                writer.WriteStringValue(dto.ToString("O", CultureInfo.InvariantCulture));
                break;

            case Guid g:
                writer.WriteStringValue(g.ToString("D", CultureInfo.InvariantCulture));
                break;

            case Uri uri:
                writer.WriteStringValue(uri.ToString());
                break;

            case IReadOnlyDictionary<string, object?> dict:
                writer.WriteStartObject();

                foreach (KeyValuePair<string, object?> kv in dict)
                {
                    writer.WritePropertyName(kv.Key);

                    WriteArgumentValue(writer, kv.Value);
                }

                writer.WriteEndObject();
                break;

            case System.Collections.IEnumerable enumerable:
                writer.WriteStartArray();

                foreach (object? item in enumerable)
                {
                    WriteArgumentValue(writer, item);
                }

                writer.WriteEndArray();
                break;

            default:
                writer.WriteStringValue(value.ToString());
                break;
        }
    }

    internal static AIFunction? ResolveRegisteredFunction(ChatOptions chatOptions, string? functionName)
    {
        if (string.IsNullOrEmpty(functionName) || chatOptions.Tools is null)
        {
            return null;
        }

        foreach (AITool tool in chatOptions.Tools)
        {
            if (tool is AIFunction fn && string.Equals(fn.Name, functionName, StringComparison.Ordinal))
            {
                return fn;
            }
        }

        return null;
    }

    private static async Task<object?> InvokeToolCallAsync(
        FunctionCallContent fcc,
        ChatOptions chatOptions,
        CancellationToken cancellationToken)
    {
        AIFunction? func = ResolveRegisteredFunction(chatOptions, fcc.Name);

        if (func is null)
        {
            List<string> advertised = (chatOptions.Tools ?? [])
                .OfType<AIFunction>()
                .Select(static tool => tool.Name)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            List<string> shown = advertised
                .Where(static name => name.Length is > 0 and <= 64
                    && name.All(static character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.' or ':'))
                .Take(32)
                .ToList();
            if (advertised.Count == 0)
            {
                return "No callable tools are advertised for this turn. Continue without a tool call.";
            }

            string remaining = shown.Count < advertised.Count
                ? $" ({advertised.Count - shown.Count} more; consult the advertised tool schemas.)"
                : string.Empty;
            return "The requested tool is not advertised for this turn. Choose an advertised tool: "
                + string.Join(", ", shown) + remaining;
        }

        AIFunctionArguments args = fcc.Arguments is { Count: > 0 }
            ? new AIFunctionArguments(fcc.Arguments)
            : [];

        using IDisposable? dispatch = InferenceWorkAttempt.Current is { } attempt
            ? McpToolDispatchObserver.Enter(InferenceWorkAttempt.OperatorStopToken,
                attempt.Work.BeginRemoteDispatch, attempt.Work.FinishRemoteDispatch)
            : null;

        object? output = await func
            .InvokeAsync(args, cancellationToken)
            .ConfigureAwait(false);

        return output;
    }

    /// <summary>
    /// <paramref name="wardEvents"/> is caller-owned so that buffered <c>warded</c>/<c>wardResolved</c>
    /// frames survive an exception out of the invocation: the tolerant catches in
    /// <see cref="ProcessSingleToolCallAsync"/> still have to report the call's record-only resolution.
    /// </summary>
    private async Task<WardedToolExecutionResult> ExecuteToolCallWithAuditAsync(
        FunctionCallContent fcc,
        ChatOptions chatOptions,
        ParsedSpell? activeSpell,
        TurnContext turnContext,
        string argsSnapshot,
        string metricToolName,
        List<IntelligenceEvent>? wardEvents,
        CancellationToken cancellationToken,
        Func<IntelligenceEvent, CancellationToken, Task>? liveWardEmit = null,
        Func<ToolExecutionEvent, ValueTask>? observer = null,
        ToolInvocationRecovery? recovery = null)
    {
        string toolName = fcc.Name ?? string.Empty;

        await RecordUngatedWardResolutionAsync(
                toolName,
                turnContext.ProtectedContent
                    || string.Equals(toolName, ArcanumBuiltInToolNames.RecallMemory, StringComparison.OrdinalIgnoreCase)
                        ? string.Empty : argsSnapshot,
                metricToolName,
                wardEvents,
                cancellationToken,
                liveWardEmit)
            .ConfigureAwait(false);

        InferenceWorkAttempt.ThrowIfDispatchCancelled(cancellationToken);

        if ((turnContext.GuildTools ?? GuildToolInvocationAmbient.Current) is { } guildContext)
        {
            AIFunction? function = ResolveRegisteredFunction(chatOptions, fcc.Name);

            string denial = GuildToolInvocationContext.Format(GuildToolInvocationContext.Unavailable);

            if (function is not null)
            {
                using IDisposable guildScope = GuildToolInvocationAmbient.Begin(guildContext);

                object? result = await guildContext.InvokeBoundAsync(function,
                    fcc.Arguments is { Count: > 0 } ? new AIFunctionArguments(fcc.Arguments) : [], cancellationToken).ConfigureAwait(false);

                if (result is McpToolFailure failure)
                {
                    return new WardedToolExecutionResult(failure.ResultText, BufferedWardEventsOrEmpty(wardEvents), failure.Outcome.Denied, Failed: true)
                    { ToolOutcome = failure.Outcome };
                }

                if (result is GuildLocalChildToolResult child)
                {
                    string body = (child.WorkspaceDisclosure is not null || GuildLocalToolRegistry.IsWorkspaceMutationTool(toolName))
                        && child.Projection is { } workspace
                        ? SystemPromptBuilder.FormatUntrusted("Workspace tool result — UNTRUSTED DATA", workspace.GetRawText())
                        : GuildPromptBuilder.Build(child.Authority, GuildEnvelopeKind.Result, child.Quest.ResultReceiptId ?? child.Quest.Id,
                            child.Projection?.GetRawText() ?? child.Summary ?? $"Child Quest {child.Quest.Id:N}: {child.Quest.State}.");

                    return new WardedToolExecutionResult(body, BufferedWardEventsOrEmpty(wardEvents)) { Sensitivity = child.Sensitivity };
                }

                denial = result as string ?? denial;
            }

            return new WardedToolExecutionResult(denial, BufferedWardEventsOrEmpty(wardEvents), Denied: true);
        }

        if (string.Equals(toolName, CovenantToolNames.RetireCovenant, StringComparison.Ordinal))
        {
            return await ExecuteCovenantRetirementAsync(
                    fcc,
                    chatOptions,
                    activeSpell,
                    turnContext,
                    argsSnapshot,
                    BufferedWardEventsOrEmpty(wardEvents),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (string.Equals(toolName, "ask_human", StringComparison.Ordinal) && observer is not null)
        {
            string promptText = TryExtractAskHumanPrompt(argsSnapshot);

            await observer(
                    new ToolHumanInputRequestedEvent(ResolveCallId(fcc), promptText))
                .ConfigureAwait(false);
        }

        return await InvokeToolCallWithSanctumAsync(
            fcc,
            activeSpell,
            chatOptions,
            turnContext,
            argsSnapshot,
            BufferedWardEventsOrEmpty(wardEvents),
            cancellationToken,
            recovery).ConfigureAwait(false);
    }

    private async Task RecordUngatedWardResolutionAsync(
        string toolName,
        string argsSnapshot,
        string metricToolName,
        List<IntelligenceEvent>? wardEvents,
        CancellationToken cancellationToken,
        Func<IntelligenceEvent, CancellationToken, Task>? liveWardEmit)
    {
        string recordWardId = Guid.NewGuid().ToString();

        string disclosure = ToolRiskClassifier.GetWardDisclosure(toolName, WorkspaceMutationFence.IsInstalled);

        JsonElement? recordWardArguments = null;

        if (!string.IsNullOrWhiteSpace(argsSnapshot)
            || !string.IsNullOrEmpty(disclosure))
        {
            using JsonDocument recordArgsDocument = BuildWardArgumentsDocument(
                argsSnapshot,
                disclosure);

            recordWardArguments = recordArgsDocument.RootElement.Clone();
        }

        IntelligenceEvent recordWardedEvent = new(
            IntelligenceEventType.Warded,
            toolName,
            null,
            null,
            null,
            recordWardId,
            toolName,
            recordWardArguments,
            null,
            null,
            DateTimeOffset.UtcNow,
            Origin: WardResolutionOrigin.Ungated);

        await EmitWardEventAsync(recordWardedEvent, wardEvents, liveWardEmit, cancellationToken).ConfigureAwait(false);

        WardResolution recordResolution = ward.RecordAutomaticResolution(
            recordWardId,
            allowed: true,
            reason: null,
            WardResolutionOrigin.Ungated);

        RecordWardDecisionMetric(metricToolName, recordResolution.Origin);

        IntelligenceEvent recordResolvedEvent = new(
            IntelligenceEventType.WardResolved,
            toolName,
            null,
            null,
            null,
            recordWardId,
            toolName,
            null,
            recordResolution.Allowed,
            recordResolution.Reason,
            DateTimeOffset.UtcNow,
            Origin: recordResolution.Origin);

        await EmitWardEventAsync(recordResolvedEvent, wardEvents, liveWardEmit, cancellationToken).ConfigureAwait(false);
    }

    private static string TryExtractAskHumanPrompt(string argsSnapshot)
    {
        if (string.IsNullOrWhiteSpace(argsSnapshot))
        {
            return string.Empty;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsSnapshot);

            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("question", out JsonElement question)
                && question.ValueKind == JsonValueKind.String)
            {
                return question.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // Fall through — surface raw args when question cannot be parsed.
        }

        return argsSnapshot;
    }

    /// <summary>
    /// Preflights, discloses, and dispatches one agent-initiated Covenant retirement.
    /// </summary>
    /// <remarks>
    /// Canonical preflight resolves the exact content, lane, revision, key epoch, and Global fallback
    /// fact before any effect. The one-call capability binds that exact result rather than trusting
    /// the model's pointer after resolution.
    ///
    /// <para>Every refusal here happens before the effect. A turn that may not stage, a target that
    /// does not exist, a tombstone, and a pinned head are each things the write authority would refuse.</para>
    ///
    /// <para>The disclosure is committed before dispatch. Staging is the effect, and a journal written
    /// after it cannot record the one case it exists for.</para>
    /// </remarks>
    private async Task<WardedToolExecutionResult> ExecuteCovenantRetirementAsync(
        FunctionCallContent fcc,
        ChatOptions chatOptions,
        ParsedSpell? activeSpell,
        TurnContext turnContext,
        string argsSnapshot,
        IReadOnlyList<IntelligenceEvent> wardEvents,
        CancellationToken cancellationToken)
    {
        string toolName = fcc.Name ?? string.Empty;

        if (CovenantToolStagingAmbient.Current is not { } staging
            || turnContext.Invocation is not { } invocation
            || covenantEgressGuard is null)
        {
            return CovenantRetirementDenied(
                "This turn carries no Covenant staging capability, so it cannot retire a standing preference.",
                wardEvents);
        }

        Result<ProviderToolCallClassification> classified = CovenantToolClassifier.ClassifyCovenantTool(
            toolName,
            Encoding.UTF8.GetBytes(argsSnapshot));

        if (classified.IsFailure)
        {
            return CovenantRetirementDenied(classified.Error.Message, wardEvents);
        }

        CovenantEgressWardDecision decision = CovenantEgressWardPolicy.Resolve(
            classified.Value,
            invocation);

        if (decision.IsDenied)
        {
            return CovenantRetirementDenied(
                "This turn may not stage a Covenant mutation.",
                wardEvents);
        }

        if (!TryReadRetirementTarget(argsSnapshot, out string normalizedKey, out CovenantLane lane))
        {
            return CovenantRetirementDenied(
                "A Covenant retirement names one preference key and a lane of Confirmed or Proposed.",
                wardEvents);
        }

        Result<CovenantRetirementPreflight> resolved = await staging.HeadProbe
            .ResolveRetirementPreflightAsync(lane, normalizedKey, cancellationToken)
            .ConfigureAwait(false);

        if (resolved.IsFailure)
        {
            return CovenantRetirementDenied(resolved.Error.Message, wardEvents);
        }

        CovenantRetirementPreflight preflight = resolved.Value;

        if (!string.Equals(preflight.NormalizedKey, normalizedKey, StringComparison.Ordinal)
            || preflight.Lane != lane)
        {
            return CovenantRetirementDenied(
                "The resolved Covenant retirement target did not match the requested key and lane.",
                wardEvents);
        }

        CovenantToolCapabilityNonce nonce = CovenantToolCapabilityNonce.Create();

        CovenantToolEgressAttempt attempt = new(
            ResolveInstallationIdentity(),
            staging.Collector.LogicalTurnId,
            PhysicalAttemptOrdinal: 1,
            staging.ProducingAdmission.Digest,
            nonce.ToDigest(),
            ResolveCallId(fcc),
            classified.Value.FrozenNameDigest,
            classified.Value.CanonicalArgumentDigest,
            CovenantEgressDestination.Process,

            // Nothing left the machine, and a staged tombstone publishes only if this turn's own answer
            // commits, so local erasure can still reach every byte of it.
            CovenantDisclosureRevocability.LocallyRevocable,
            preflight.PreflightBodyDigest,
            staging.ProducingAdmission.Sensitivity,
            WardEvidenceDigest: null,
            Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        Result<WardedToolExecutionResult> disclosed = await covenantEgressGuard
            .DiscloseThenAsync(
                attempt,
                async (_, effectToken) =>
                {
                    using IDisposable scope = CovenantToolStagingAmbient.Push(staging with
                    {
                        RetirementPreflight = preflight,
                        Nonce = nonce,
                    });

                    return Result<WardedToolExecutionResult>.Success(await InvokeToolCallWithSanctumAsync(
                            fcc,
                            activeSpell,
                            chatOptions,
                            turnContext,
                            argsSnapshot,
                            wardEvents,
                            effectToken)
                        .ConfigureAwait(false));
                },
                cancellationToken)
            .ConfigureAwait(false);

        return disclosed.IsFailure
            ? CovenantRetirementDenied(disclosed.Error.Message, wardEvents)
            : disclosed.Value;
    }

    private Guid ResolveInstallationIdentity() =>
        Guid.TryParse(covenantAuthority?.Current?.InstallationIdentity, out Guid installationId)
            ? installationId
            : Guid.Empty;

    /// <summary>
    /// Reads the key and lane a retirement names, on the same terms the handler reads them.
    /// </summary>
    private static bool TryReadRetirementTarget(
        string argsSnapshot,
        out string normalizedKey,
        out CovenantLane lane)
    {
        normalizedKey = string.Empty;

        lane = CovenantLane.Confirmed;

        try
        {
            using JsonDocument parsed = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(argsSnapshot) ? "{}" : argsSnapshot);

            if (!parsed.RootElement.TryGetProperty("key", out JsonElement keyElement)
                || keyElement.ValueKind != JsonValueKind.String
                || keyElement.GetString() is not { Length: > 0 } rawKey
                || !parsed.RootElement.TryGetProperty("lane", out JsonElement laneElement)
                || laneElement.ValueKind != JsonValueKind.String
                || !Enum.TryParse(laneElement.GetString(), ignoreCase: false, out lane)
                || lane is not (CovenantLane.Confirmed or CovenantLane.Proposed))
            {
                return false;
            }

            normalizedKey = new CovenantKey(rawKey.Trim()).Value;

            return true;
        }
        catch (Exception failure) when (failure is JsonException or ArgumentException)
        {
            return false;
        }
    }

    private static WardedToolExecutionResult CovenantRetirementDenied(
        string message,
        IReadOnlyList<IntelligenceEvent> wardEvents) =>
        new(message, wardEvents, Denied: true);

    private async Task<WardedToolExecutionResult> InvokeToolCallWithSanctumAsync(
        FunctionCallContent fcc,
        ParsedSpell? activeSpell,
        ChatOptions chatOptions,
        TurnContext turnContext,
        string argsSnapshot,
        IReadOnlyList<IntelligenceEvent> wardEvents,
        CancellationToken cancellationToken,
        ToolInvocationRecovery? recovery = null)
    {
        SanctumEnforcementOutcome outcome = await EnforceSanctumAsync(
            fcc,
            turnContext,
            activeSpell,
            argsSnapshot,
            cancellationToken).ConfigureAwait(false);

        if (outcome.Enabled && !SanctumEnforcement.AllowsContinuation(outcome.Result, outcome.Mode))
        {
            return new(SanctumDenialMessage(outcome.Result), wardEvents, Denied: true)
            {
                FailureEvidence = new(TurnFailurePhase.ToolAuthorization, TurnEffectState.NotDispatched, TurnRecoveryAction.UseAuthorizedScope),
            };
        }

        // Sanctum cleared the initial URL above; the ward keeps every redirect hop under the same policy.
        using IDisposable? egressWard = BeginSanctumEgressWard(fcc, turnContext);

        if (recovery is not null)
        {
            InferenceWorkAttempt.ThrowIfDispatchCancelled(cancellationToken);

            var admitted = await recovery.AdmitOrRecoverAsync(cancellationToken).ConfigureAwait(false);

            if (admitted.IsFailure)
            {
                return new(admitted.Error.Message + " Invocation " + recovery.ReceiptId.ToString("D") + ".", wardEvents, Failed: true)
                {
                    FailureEvidence = new(TurnFailurePhase.ToolPrecondition,
                        recovery.CompletionRecorded ? TurnEffectState.Completed : TurnEffectState.Unknown,
                        recovery.OwnerResultRecorded ? TurnRecoveryAction.InspectSession : TurnRecoveryAction.ReconcileTool)
                    {
                        InvocationId = recovery.ReceiptId,
                    },
                };
            }

            if (admitted.Value is { } saved)
            {
                McpBridgeTool? nativeBridge = ResolveRegisteredFunction(chatOptions, fcc.Name) as McpBridgeTool;

                TurnFailureEvidence? savedFailure = null;

                if (ApplyPatchInvocationAmbient.Current is { } patch)
                {
                    patch.RecordHandoffOutcome(MandatoryToolInteractionAppendOutcome.RecoveredCommitted);

                    WorkspacePatchToolResultEnvelope? verdict = ApplyPatchToolExecutionService.ReadReceipt(saved);

                    if (ApplyPatchToolExecutionService.ReceiptIsUnresolved(verdict))
                    {
                        return new(saved, wardEvents, Failed: true)
                        {
                            FailureEvidence = new(TurnFailurePhase.ToolExecution, TurnEffectState.Unknown, TurnRecoveryAction.ReconcileTool)
                            {
                                InvocationId = recovery.ReceiptId,
                            },
                        };
                    }

                    if (nativeBridge is { OwnsWorkspacePatchResult: true } && verdict is { Status: "conflict" })
                        savedFailure = ApplyPatchToolExecutionService.ObserveExecutionFailure(verdict);
                }
                else if (nativeBridge is { OwnsWorkspaceCheckResult: true })
                {
                    savedFailure = ReadCompletedWorkspaceCheckFailure(saved);
                }

                _ = await recovery.ConfirmReusedReceiptAsync(CancellationToken.None).ConfigureAwait(false);

                return new(saved, wardEvents) { FailureEvidence = savedFailure };
            }
        }

        bool nativeWorkspaceTool = ResolveRegisteredFunction(chatOptions, fcc.Name) is McpBridgeTool
            { IsNativeWorkspaceWriter: true } or McpBridgeTool { OwnsWorkspaceCheckResult: true };

        bool requiresWorkspaceAuthority = nativeWorkspaceTool && (turnContext.WorkspaceWrite is not null
            || WorkspaceMutationFence.IsInstalled
            || (!IsUnrestrictedForeground(turnContext) && _liveSettings.CurrentValue.Features.Guild));

        PersistedToolInvocationContext? persisted = PersistedToolInvocationAmbient.Current;

        using GuildOperatorWorkspaceWrite.Call? workspaceCall = requiresWorkspaceAuthority && persisted is { IsValid: true }
            ? turnContext.WorkspaceWrite?.BeginCall(persisted.SessionId, persisted.AssistantEntryId, fcc.Name)
            : null;

        if (requiresWorkspaceAuthority && (workspaceCall is null || !WorkspaceMutationFence.IsInstalled))
        {
            return new(GuildToolInvocationContext.Format(GuildOperatorWorkspaceWrite.Forbidden), wardEvents, Denied: true)
            {
                FailureEvidence = new(TurnFailurePhase.ToolAuthorization, TurnEffectState.NotDispatched, TurnRecoveryAction.UseAuthorizedScope),
            };
        }

        using IDisposable? workspaceScope = workspaceCall is not null
            ? PersistedToolInvocationAmbient.Begin(persisted! with { WorkspaceMutation = workspaceCall })
            : null;

        try
        {
            InferenceWorkAttempt.ThrowIfDispatchCancelled(cancellationToken);
        }
        catch (OperationCanceledException) when (recovery is { AdmittedForDispatch: true })
        {
            await recovery.ReleaseUndispatchedAsync(CancellationToken.None).ConfigureAwait(false);

            throw;
        }

        object? rawResult;

        try
        {
            rawResult = await InvokeToolCallAsync(fcc, chatOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested
            && workspaceCall is { ToolName: ToolRiskClassifier.WorkspaceCheckToolName, CheckCallerBound: false }
            && recovery is { AdmittedForDispatch: true })
        {
            // The exact local transport never bound this check, so no worker could enter it.
            await recovery.ReleaseUndispatchedAsync(CancellationToken.None).ConfigureAwait(false);

            throw;
        }

        if (rawResult is McpToolFailure failure)
        {
            return new(failure.ResultText, wardEvents, Denied: failure.Outcome.Denied, Failed: true)
            {
                ToolOutcome = failure.Outcome,
                OwnerProvedNoDispatch = failure.OwnerProvedNoDispatch,
            };
        }

        if (rawResult is Tools.MemoryRecallToolResult recall)
        {
            return new(recall.Text, wardEvents) { Sensitivity = recall.Sensitivity };
        }

        if (rawResult is MemoryDelegationToolResult delegated)
        {
            string text = toolResultMaterializer is null ? delegated.Text
                : MaterializeToolResultForModel(fcc.Name ?? string.Empty, delegated.Text, toolResultMaterializer);

            return new(text, wardEvents) { Sensitivity = delegated.Sensitivity };
        }

        if (rawResult is TrustedStructuredToolResult
            {
                Kind: TrustedStructuredToolResultKind.WorkspacePatch,
            } exactPatchResult
            && (exactPatchResult.ReceiptHandled
                || ApplyPatchInvocationAmbient.Current?.ReceiptHandled == true))
        {
            return new(exactPatchResult.Text, wardEvents)
            {
                FailureEvidence = exactPatchResult.FailureEvidence,
                CommittedWorkspaceMutations = exactPatchResult.CommittedWorkspaceMutations,
            };
        }

        TrustedStructuredToolResult? ownerResult = rawResult as TrustedStructuredToolResult;

        bool? completedWorkspaceCheckPassed = ownerResult is { Kind: TrustedStructuredToolResultKind.WorkspaceCheck }
            ? ReadWorkspaceCheckResult(ownerResult.Text) switch
            {
                { Status: "ok", ExitCode: not null, EvidenceComplete: not false } => true,
                { Status: "failed", ExitCode: not null, EvidenceComplete: not false } => false,
                _ => null,
            }
            : null;

        if (toolResultMaterializer is not null)
        {
            string toolName = fcc.Name ?? string.Empty;
            string materialized = MaterializeToolResultForModel(
                toolName,
                rawResult,
                toolResultMaterializer);

            return new(materialized, wardEvents)
            {
                FailureEvidence = ownerResult?.FailureEvidence,
                CompletedWorkspaceCheckPassed = completedWorkspaceCheckPassed,
                CommittedWorkspaceMutations = ownerResult is { } kept && string.Equals(kept.Text, materialized, StringComparison.Ordinal)
                    ? kept.CommittedWorkspaceMutations
                    : null,
            };
        }

        return new(rawResult?.ToString() ?? string.Empty, wardEvents)
        {
            FailureEvidence = ownerResult?.FailureEvidence,
            CommittedWorkspaceMutations = ownerResult?.CommittedWorkspaceMutations,
            CompletedWorkspaceCheckPassed = completedWorkspaceCheckPassed,
        };
    }

    private static TurnFailureEvidence? ReadCompletedWorkspaceCheckFailure(string serializedResult)
    {
        WorkspaceCheckToolResultEnvelope? result = ReadWorkspaceCheckResult(serializedResult);

        return result is { Status: "failed" or "incomplete", ExitCode: not null }
            or { Status: "canceled", Code: "workspace_check_canceled" }
            ? ArcanumInternalToolServer.ObserveWorkspaceCheckFailure(result)
            : null;
    }

    private static string? CompactFailedWorkspaceCheckResult(string serializedResult, TurnFailureOutput ownerOutput)
    {
        var check = ReadWorkspaceCheckResult(serializedResult);

        if (check is not { Status: "failed", ExitCode: not null, Output: { } output }
            || output.ToolName != ownerOutput.ToolName || output.Handle != ownerOutput.Handle
            || !output.Streams.SequenceEqual(ownerOutput.Streams, StringComparer.Ordinal)
            || !check.Diagnostics.Any(static item => item.Severity == "error" && !string.IsNullOrWhiteSpace(item.Message)))
        {
            return null;
        }

        return check.StandardOutput is null && check.StandardError is null
            ? serializedResult
            : JsonSerializer.Serialize(check with { StandardOutput = null, StandardError = null },
                McpJsonSerializerContext.Default.WorkspaceCheckToolResultEnvelope);
    }

    private static WorkspaceCheckToolResultEnvelope? ReadWorkspaceCheckResult(string serializedResult)
    {
        try
        {
            return JsonSerializer.Deserialize(serializedResult, McpJsonSerializerContext.Default.WorkspaceCheckToolResultEnvelope);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal sealed class GrimoirePendingReceiptSink(
        GrimoireTurnWriter writer) : IApplyPatchPendingReceiptSink
    {
        public ValueTask<ApplyPatchReceiptProbeResult> ProbeAsync(
            ApplyPatchReceiptProbe probe,
            CancellationToken cancellationToken) =>
            writer.ProbeApplyPatchReceiptAsync(
                probe,
                cancellationToken);

        public ValueTask<ApplyPatchReceiptPreflightResult> PreflightAsync(
            ApplyPatchReceiptPreflight preflight,
            CancellationToken cancellationToken) =>
            writer.PreflightApplyPatchReceiptAsync(
                preflight,
                cancellationToken);

        public ValueTask<MandatoryToolInteractionAppendOutcome>
            PersistRecoveryReceiptAsync(
                ApplyPatchRecoveryReceipt receipt,
                CancellationToken cancellationToken) =>
            writer.PersistApplyPatchRecoveryReceiptAsync(
                receipt,
                cancellationToken);

        public ValueTask<ApplyPatchPendingReceiptHandoffResult> HandoffAsync(
            PendingApplyPatchReceipt receipt,
            CancellationToken cancellationToken) =>
            writer.HandlePendingApplyPatchReceiptAsync(
                receipt,
                cancellationToken);
    }

    /// <summary>
    /// Reduces one tool result to the text the model is shown, under the one budget production has.
    /// </summary>
    /// <remarks>
    /// No budget parameter. It carried an optional one that the single production call site never
    /// passed and that nothing under <c>src</c> ever constructed, so every shipped turn materialized
    /// under the materializer's own default and the override existed only for suites that wanted to
    /// see truncation without producing enough output to earn it. A test budget nobody ships is a test
    /// that proves the truncation arithmetic and says nothing about whether the shipped ceiling is
    /// ever reached.
    /// </remarks>
    internal static string MaterializeToolResultForModel(
        string toolName,
        object? rawResult,
        IToolResultMaterializer materializer)
    {
        ArgumentNullException.ThrowIfNull(materializer);

        if (rawResult is TrustedStructuredToolResult
            {
                Kind: TrustedStructuredToolResultKind.WorkspacePatch,
                ReceiptHandled: true,
            } exactPatchResult)
        {
            return exactPatchResult.Text;
        }

        string rawText = rawResult?.ToString() ?? string.Empty;

        if (rawResult is TrustedStructuredToolResult trustedResult)
        {
            string? materialized = trustedResult.Kind switch
            {
                TrustedStructuredToolResultKind.WorkspaceSearch =>
                    TryMaterializeStructured(
                        toolName,
                        rawText,
                        materializer,
                        McpJsonSerializerContext.Default
                            .WorkspaceSearchToolResultEnvelope),
                TrustedStructuredToolResultKind.WorkspacePatch =>
                    TryMaterializeStructured(
                        toolName,
                        rawText,
                        materializer,
                        McpJsonSerializerContext.Default
                            .WorkspacePatchToolResultEnvelope),
                TrustedStructuredToolResultKind.WorkspaceCheck =>
                    TryMaterializeStructured(
                        toolName,
                        rawText,
                        materializer,
                        McpJsonSerializerContext.Default
                            .WorkspaceCheckToolResultEnvelope),
                _ => null,
            };

            if (materialized is not null)
            {
                return materialized;
            }
        }

        return materializer.Materialize(toolName, rawText).TextForModel;
    }

    private static string? TryMaterializeStructured<T>(
        string toolName,
        string rawText,
        IToolResultMaterializer materializer,
        JsonTypeInfo<T> jsonTypeInfo)
        where T : class, IStructuredToolResult<T>
    {
        try
        {
            T? structured = JsonSerializer.Deserialize(
                rawText,
                jsonTypeInfo);

            return structured is null
                ? null
                : materializer.MaterializeStructured(
                    toolName,
                    structured,
                    jsonTypeInfo).TextForModel;
        }
        catch (JsonException)
        {
            // A malformed trusted payload is treated as ordinary text.
            return null;
        }
    }

    private sealed record SanctumEnforcementOutcome(SanctumResult Result, SanctumMode Mode, bool Enabled);

    private static bool IsUnrestrictedForeground(TurnContext turnContext) =>
        HostProcessToolPolicy.AllowsUnrestrictedForegroundExecution
        && turnContext.GuildTools is null && GuildToolInvocationAmbient.Current is null;

    // An enabled Sanctum checks live tool policy at dispatch, so the bound Campaign cannot prove reader admission.
    private static bool CanDeferWorkspaceCheckOutput(TurnContext turnContext) =>
        IsUnrestrictedForeground(turnContext)
        || (!turnContext.SanctumPolicyUnreadable && (turnContext.Campaign is null || !turnContext.SanctumEnabled));

    private async Task<SanctumEnforcementOutcome> EnforceSanctumAsync(
        FunctionCallContent fcc,
        TurnContext turnContext,
        ParsedSpell? activeSpell,
        string argsSnapshot,
        CancellationToken cancellationToken)
    {
        SanctumResult allowed = new() { Allowed = true };

        if (IsUnrestrictedForeground(turnContext))
        {
            return new SanctumEnforcementOutcome(allowed, SanctumMode.Strict, false);
        }

        if (turnContext.SanctumPolicyUnreadable)
        {
            return new SanctumEnforcementOutcome(UnreadableSanctumDenial(turnContext.CampaignId), SanctumMode.Strict, true);
        }

        if (turnContext.Campaign is null)
        {
            return new SanctumEnforcementOutcome(allowed, SanctumMode.Strict, false);
        }

        if (!turnContext.SanctumEnabled)
        {
            return new SanctumEnforcementOutcome(allowed, turnContext.SanctumMode, false);
        }

        string campaignId = turnContext.CampaignId!;

        string toolName = fcc.Name ?? string.Empty;

        SanctumVerdicts verdicts = new(turnContext.SanctumMode);

        SanctumResult toolResult = await sanctumGuard
            .ValidateToolAsync(campaignId, toolName, cancellationToken)
            .ConfigureAwait(false);

        if (verdicts.Observe(toolResult))
        {
            return new SanctumEnforcementOutcome(verdicts.Refusal!, turnContext.SanctumMode, true);
        }

        using JsonDocument? argsDocument = TryParseToolArgumentsDocument(argsSnapshot);

        JsonElement argsRoot = argsDocument?.RootElement ?? default;

        string workspaceRoot = turnContext.WorkspaceRoot!;

        await ValidateToolPathsAndNetworkAsync(
            campaignId,
            toolName,
            workspaceRoot,
            activeSpell,
            turnContext.SpellScriptRoots,
            argsRoot,
            verdicts,
            cancellationToken).ConfigureAwait(false);

        return new SanctumEnforcementOutcome(verdicts.Refusal ?? allowed, turnContext.SanctumMode, true);
    }

    /// <summary>
    /// The verdicts one tool call collects as it is judged against the Sanctum. A strict Sanctum stops at the first refusal. An audit-only
    /// Sanctum keeps evaluating after a policy refusal, because its audit row is its only control and one call can break several rules
    /// (a disabled tool aimed at an off-list host, a patch that touches several paths, a script run from several roots): every breach of
    /// the call is recorded, not the first and silence about the rest. It stops early only at a verdict the mode cannot override (the guard
    /// could not evaluate the policy, or could not keep the row), which is then the verdict of the call.
    /// </summary>
    private sealed class SanctumVerdicts(SanctumMode mode)
    {
        /// <summary>The refusal the call is held to: the first one, or a later one the mode cannot override. Null when nothing was refused.</summary>
        public SanctumResult? Refusal { get; private set; }

        /// <summary>Takes one verdict into account. Returns true when evaluation must stop because the call cannot continue past it.</summary>
        public bool Observe(SanctumResult verdict)
        {
            if (verdict.Allowed)
            {
                return false;
            }

            if (!SanctumEnforcement.AllowsContinuation(verdict, mode))
            {
                Refusal = verdict;

                return true;
            }

            Refusal ??= verdict;

            return false;
        }
    }

    /// <summary>
    /// The refusal for a turn bound to a Campaign whose Sanctum cannot be read. Nothing was evaluated, so no breach is recorded (there may be
    /// no Campaign row to hold one) and no mode can override it.
    /// </summary>
    private static SanctumResult UnreadableSanctumDenial(string? campaignId) =>
        new()
        {
            Allowed = false,
            DenyReason = "The Sanctum policy of the Campaign this turn is bound to could not be read, so no tool call can be checked against it",
            DenialKind = SanctumDenialKind.PolicyUnavailable,
            Breach = new SanctumBreach
            {
                BreachId = Guid.NewGuid().ToString("N"),
                CampaignId = campaignId ?? string.Empty,
                BreachType = "PolicyUnavailable",
                Detail = "The Sanctum policy could not be read.",
                Timestamp = DateTimeOffset.UtcNow,
            },
        };

    /// <summary>
    /// Publishes a per-hop network ward for the native web tools when the turn runs inside an enabled
    /// Sanctum. The ward re-runs <see cref="ISanctumGuard.ValidateNetworkAsync"/>, so a redirect that
    /// leaves the campaign's allowed domains is both blocked and recorded as a breach, in every Sanctum mode: the initial target is a
    /// destination the model named and an audit-only Sanctum may let it go on once the breach is recorded
    /// (<see cref="SanctumEnforcement.AllowsContinuation"/>), but a redirect hop is a destination the remote server chose, so the ward asks
    /// no such question and fails closed.
    /// Returns <c>null</c> for every other tool and for unrestricted turns.
    /// </summary>
    private IDisposable? BeginSanctumEgressWard(FunctionCallContent fcc, TurnContext turnContext)
    {
        if (IsUnrestrictedForeground(turnContext) || turnContext.Campaign is null || !turnContext.SanctumEnabled)
        {
            return null;
        }

        string toolName = fcc.Name ?? string.Empty;

        if (!string.Equals(toolName, "read_url", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(toolName, "browse_web", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string campaignId = turnContext.CampaignId!;

        return SanctumEgressWardAmbient.Begin(async (Uri target, CancellationToken token) =>
        {
            SanctumResult result = await sanctumGuard
                .ValidateNetworkAsync(campaignId, target.AbsoluteUri, toolName, token)
                .ConfigureAwait(false);

            return result.Allowed;
        });
    }

    private async Task ValidateToolPathsAndNetworkAsync(
        string campaignId,
        string toolName,
        string workspaceRoot,
        ParsedSpell? activeSpell,
        IReadOnlyList<string> spellScriptRoots,
        JsonElement argsRoot,
        SanctumVerdicts verdicts,
        CancellationToken cancellationToken)
    {
        switch (toolName.ToLowerInvariant())
        {
            case "execute_command":
                {
                    string cwd = workspaceRoot;

                    if (TryGetJsonStringProperty(argsRoot, "workingDirectory", out string? relativeCwd)
                        && !string.IsNullOrWhiteSpace(relativeCwd))
                    {
                        if (!TryResolvePathUnderWorkspace(workspaceRoot, relativeCwd, out string? resolvedCwd))
                        {
                            _ = verdicts.Observe(
                                await sanctumGuard.ValidatePathAsync(
                                    campaignId,
                                    AnchorToWorkspaceRoot(workspaceRoot, relativeCwd),
                                    "working directory",
                                    toolName,
                                    cancellationToken).ConfigureAwait(false));

                            return;
                        }

                        cwd = resolvedCwd;
                    }

                    _ = verdicts.Observe(
                        await sanctumGuard
                            .ValidatePathAsync(campaignId, cwd, "working directory", toolName, cancellationToken)
                            .ConfigureAwait(false));

                    break;
                }

            case ToolRiskClassifier.SearchWorkspaceToolName:
                {
                    if (!TryGetJsonStringProperty(argsRoot, "root", out string? relativeRoot)
                        || string.IsNullOrWhiteSpace(relativeRoot))
                    {
                        break;
                    }

                    if (!TryResolveSearchRootUnderWorkspace(
                            workspaceRoot,
                            relativeRoot,
                            out string? absoluteRoot))
                    {
                        _ = verdicts.Observe(
                            await sanctumGuard.ValidatePathAsync(
                                campaignId,
                                AnchorToWorkspaceRoot(workspaceRoot, relativeRoot),
                                "search root",
                                toolName,
                                cancellationToken).ConfigureAwait(false));

                        return;
                    }

                    _ = verdicts.Observe(
                        await sanctumGuard
                            .ValidatePathAsync(
                                campaignId,
                                absoluteRoot,
                                "search root",
                                toolName,
                                cancellationToken)
                            .ConfigureAwait(false));

                    break;
                }

            case ToolRiskClassifier.ApplyPatchToolName:
                {
                    WorkspacePatchSettings patchSettings =
                        settings.Value.ResolveCodingTools().Patch;

                    UnifiedDiffParseResult parsed = ParseApplyPatchManifest(argsRoot, patchSettings, cancellationToken);

                    if (!parsed.Success || parsed.Manifest is null)
                    {
                        _ = verdicts.Observe(UnparsablePatchDenial(parsed));

                        return;
                    }

                    foreach (string relativePath in parsed.Manifest.NormalizedPaths)
                    {
                        if (!WorkspaceRelativePath.TryResolve(
                                workspaceRoot,
                                relativePath,
                                out string? absolutePath,
                                out _))
                        {
                            if (verdicts.Observe(
                                    await sanctumGuard.ValidatePathAsync(
                                        campaignId,
                                        AnchorToWorkspaceRoot(workspaceRoot, relativePath),
                                        "patch path",
                                        toolName,
                                        cancellationToken).ConfigureAwait(false)))
                            {
                                return;
                            }

                            continue;
                        }

                        SanctumResult pathResult = await sanctumGuard
                            .ValidatePathAsync(
                                campaignId,
                                absolutePath,
                                "patch path",
                                toolName,
                                cancellationToken)
                            .ConfigureAwait(false);

                        if (verdicts.Observe(pathResult))
                        {
                            return;
                        }
                    }

                    break;
                }

            case "write_file":
            case "edit_file":
            case "read_file":
            case "list_directory":
                {
                    if (!TryGetJsonStringProperty(argsRoot, "relativePath", out string? relativePath)
                        || string.IsNullOrWhiteSpace(relativePath))
                    {
                        break;
                    }

                    string pathOperation = string.Equals(toolName, "list_directory", StringComparison.OrdinalIgnoreCase)
                        ? "directory path"
                        : "file path";

                    if (!TryResolvePathUnderWorkspace(workspaceRoot, relativePath, out string? absolutePath))
                    {
                        _ = verdicts.Observe(
                            await sanctumGuard.ValidatePathAsync(
                                campaignId,
                                AnchorToWorkspaceRoot(workspaceRoot, relativePath),
                                pathOperation,
                                toolName,
                                cancellationToken).ConfigureAwait(false));

                        return;
                    }

                    _ = verdicts.Observe(
                        await sanctumGuard
                            .ValidatePathAsync(campaignId, absolutePath, pathOperation, toolName, cancellationToken)
                            .ConfigureAwait(false));

                    break;
                }

            case "run_script":
                {
                    // W3.5: validate the script path under EVERY candidate root the tool will resolve
                    // against (active spell + Arcane Resonance dependencies), not just the active spell's
                    // scripts root — a script that exists only under a resonant dependency was previously
                    // executed without Sanctum pre-validating its path.
                    if (spellScriptRoots.Count == 0)
                    {
                        break;
                    }

                    if (!TryGetJsonStringProperty(argsRoot, "script_name", out string? scriptName)
                        || string.IsNullOrWhiteSpace(scriptName))
                    {
                        break;
                    }

                    scriptName = scriptName.Trim();

                    bool isPlainFileName = string.Equals(Path.GetFileName(scriptName), scriptName, StringComparison.Ordinal);

                    foreach (string scriptsRoot in spellScriptRoots)
                    {
                        string candidate = Path.GetFullPath(Path.Combine(scriptsRoot, scriptName));

                        SanctumResult scriptResult = await sanctumGuard
                            .ValidatePathAsync(campaignId, candidate, "script path", toolName, cancellationToken)
                            .ConfigureAwait(false);

                        if (verdicts.Observe(scriptResult))
                        {
                            return;
                        }

                        if (!isPlainFileName)
                        {
                            continue;
                        }

                        SanctumResult scriptsRootResult = await sanctumGuard
                            .ValidatePathAsync(campaignId, scriptsRoot, "working directory", toolName, cancellationToken)
                            .ConfigureAwait(false);

                        if (verdicts.Observe(scriptsRootResult))
                        {
                            return;
                        }
                    }

                    break;
                }

            case "browse_web":
            case "read_url":
                {
                    if (!TryGetJsonStringProperty(argsRoot, "url", out string? targetUrl)
                        || string.IsNullOrWhiteSpace(targetUrl))
                    {
                        break;
                    }

                    _ = verdicts.Observe(
                        await sanctumGuard
                            .ValidateNetworkAsync(campaignId, targetUrl, toolName, cancellationToken)
                            .ConfigureAwait(false));

                    break;
                }
        }
    }

    /// <summary>
    /// An invalid patch cannot identify the paths to check. Refuse it in every mode without inventing a policy breach;
    /// the model must repair its arguments before the same policy can evaluate those paths.
    /// </summary>
    internal static SanctumResult UnparsablePatchDenial(UnifiedDiffParseResult parsed) =>
        new()
        {
            Allowed = false,
            DenyReason = $"{parsed.Code}: {parsed.Message}",
            DenialKind = SanctumDenialKind.InvalidArguments,
        };

    /// <summary>
    /// Pure apply-patch preflight seam. It consumes only model arguments and operator limits;
    /// no workspace root or filesystem service is available to this method.
    /// </summary>
    internal static UnifiedDiffParseResult ParseApplyPatchManifest(
        JsonElement arguments,
        WorkspacePatchSettings settings,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty("patch", out JsonElement patchElement)
            || patchElement.ValueKind != JsonValueKind.String)
        {
            return new UnifiedDiffParseResult(false, null, "invalid_patch", "patch must be a string containing a unified diff.");
        }

        WorkspacePatchSettings normalizedSettings = ArcanumSettingClamps.NormalizeWorkspacePatchSettings(settings);

        return UnifiedDiffParser.Parse(patchElement.GetString(), normalizedSettings, cancellationToken);
    }

    /// <summary>
    /// Resolves an explicit search root under the workspace for campaign-scoped Sanctum
    /// defense-in-depth. The search handler independently revalidates containment.
    /// </summary>
    internal static bool TryResolveSearchRootUnderWorkspace(
        string workspaceRoot,
        string relativeRoot,
        out string absolutePath)
    {
        absolutePath = string.Empty;

        try
        {
            string root = Path.GetFullPath(workspaceRoot.Trim());
            string trimmed = relativeRoot.Trim();

            if (trimmed is "." or "./" or @".\")
            {
                absolutePath = root;

                return true;
            }

            if (!WorkspaceRelativePath.TryResolve(
                    root,
                    trimmed,
                    out string? resolved,
                    out _)
                || !WorkspacePathPolicy.IsPathUnderWorkspaceWithSymlinkCheck(
                    root,
                    resolved,
                    out string? finalPath))
            {
                return false;
            }

            absolutePath = finalPath ?? resolved;

            return true;
        }
        catch (Exception)
        {
            absolutePath = string.Empty;

            return false;
        }
    }

    /// <summary>
    /// Spells a path whose workspace resolution failed so the Sanctum guard judges it where the tool would
    /// act on it. The guard turns what it receives into a full path against the host process's current
    /// directory, so a workspace-relative spelling handed over as written would be judged against wherever
    /// the host happens to run: from a directory inside the campaign a lexical escape such as
    /// <c>../x</c> could read as inside it and record no <c>PathEscape</c> breach. Anchoring it to the
    /// workspace root first keeps an escape an escape whatever that directory is. An absolute path is
    /// returned normalized and otherwise unchanged.
    /// </summary>
    internal static string AnchorToWorkspaceRoot(string workspaceRoot, string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim(), Path.GetFullPath(workspaceRoot.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            // Handed over as written, the guard rejects it as an invalid path and records that breach.
            return path;
        }
    }

    /// <summary>
    /// Resolves <paramref name="relativePath"/> under <paramref name="workspaceRoot"/> and requires
    /// workspace containment (lexical + symlink walk). Defense-in-depth for Sanctum preflight;
    /// underlying tools still enforce their own sandbox checks.
    /// </summary>
    internal static bool TryResolvePathUnderWorkspace(string workspaceRoot, string relativePath, out string absolutePath)
    {
        absolutePath = string.Empty;

        try
        {
            string root = Path.GetFullPath(workspaceRoot.Trim());

            absolutePath = Path.IsPathRooted(relativePath)
                ? Path.GetFullPath(relativePath.Trim())
                : Path.GetFullPath(Path.Combine(root, relativePath.Trim()));

            if (!WorkspacePathPolicy.IsPathUnderWorkspaceWithSymlinkCheck(root, absolutePath, out string? resolved))
            {
                absolutePath = string.Empty;

                return false;
            }

            absolutePath = resolved ?? absolutePath;

            return true;
        }
        catch (Exception)
        {
            absolutePath = string.Empty;

            return false;
        }
    }

    private static bool TryGetJsonStringProperty(JsonElement root, string propertyName, out string? value)
    {
        value = null;

        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!root.TryGetProperty(propertyName, out JsonElement property))
        {
            return false;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString();

        return true;
    }

    private static string SanctumDenialMessage(SanctumResult result)
    {
        string breachType = result.Breach?.BreachType ?? "PolicyViolation";

        string reason = result.DenyReason ?? "This operation is not permitted in the current Sanctum.";

        return result.DenialKind switch
        {
            SanctumDenialKind.InvalidArguments => $"apply_patch request is invalid: {reason}\nCorrect the patch arguments and retry.",
            SanctumDenialKind.PolicyUnavailable => $"The Sanctum Guard has blocked this action: {breachType} — {reason}\nAsk the operator to restore the Campaign and its readable Sanctum configuration before retrying.",
            SanctumDenialKind.AuditRecordFailed => $"The Sanctum Guard has blocked this action: {breachType} — {reason}\nAsk the operator to restore Grimoire storage availability before retrying.",
            _ => $"The Sanctum Guard has blocked this action: {breachType} — {reason}\nChoose an operation allowed by the current policy, or ask the operator to review the Sanctum configuration.",
        };
    }

    private static async Task EmitWardEventAsync(
        IntelligenceEvent wardEvent,
        List<IntelligenceEvent>? buffered,
        Func<IntelligenceEvent, CancellationToken, Task>? liveWardEmit,
        CancellationToken cancellationToken)
    {
        if (liveWardEmit is not null)
        {
            await liveWardEmit(wardEvent, cancellationToken).ConfigureAwait(false);

            return;
        }

        (buffered ?? throw new InvalidOperationException(
            "Buffered Ward emission requires a buffer."))
            .Add(wardEvent);
    }

    private static IReadOnlyList<IntelligenceEvent> BufferedWardEventsOrEmpty(
        List<IntelligenceEvent>? buffered) =>
        (IReadOnlyList<IntelligenceEvent>?)buffered ?? Array.Empty<IntelligenceEvent>();

    private static JsonDocument? TryParseToolArgumentsDocument(string argsSnapshot)
    {
        if (string.IsNullOrWhiteSpace(argsSnapshot))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(argsSnapshot);
        }
        catch (JsonException)
        {
            string encoded = JsonSerializer.Serialize(argsSnapshot, ArcanumJsonContext.Default.String);

            return JsonDocument.Parse($"{{\"raw\":{encoded}}}");
        }
    }

    internal static JsonDocument BuildWardArgumentsDocument(
        string argsSnapshot,
        string disclosure)
    {
        if (string.IsNullOrWhiteSpace(argsSnapshot)
            && string.IsNullOrWhiteSpace(disclosure))
        {
            throw new ArgumentException(
                "Ward arguments require tool arguments or a risk disclosure.");
        }

        JsonDocument? original = TryParseToolArgumentsDocument(argsSnapshot);

        if (string.IsNullOrEmpty(disclosure))
        {
            return original ?? throw new InvalidOperationException(
                "Non-empty Ward arguments must produce a JSON document.");
        }

        using MemoryStream stream = new();

        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartObject();

            if (original?.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in original.RootElement
                             .EnumerateObject())
                {
                    if (!string.Equals(
                            property.Name,
                            "_arcanumRiskDisclosure",
                            StringComparison.Ordinal))
                    {
                        property.WriteTo(writer);
                    }
                }
            }
            else if (original is not null)
            {
                writer.WritePropertyName("arguments");
                original.RootElement.WriteTo(writer);
            }

            writer.WriteString(
                "_arcanumRiskDisclosure",
                disclosure);
            writer.WriteEndObject();
        }

        original?.Dispose();
        return JsonDocument.Parse(stream.ToArray());
    }
}
