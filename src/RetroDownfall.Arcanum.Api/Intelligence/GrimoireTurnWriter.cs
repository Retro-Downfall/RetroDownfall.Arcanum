using RetroDownfall.Arcanum.Api.Intelligence.MemoryDelegation;
using System.Collections.Concurrent;
using System.Collections.Immutable;

using Microsoft.Extensions.Logging;

using RetroDownfall.Arcanum.Core.Covenant;

using RetroDownfall.Arcanum.Core.Intelligence;

using RetroDownfall.Arcanum.Core.Intelligence.Models;

using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Core.Weave;
using RetroDownfall.Arcanum.Core.Tower;

using RetroDownfall.Arcanum.Core.Storage.Entities;
using RetroDownfall.Arcanum.Core.Telemetry;

using RetroDownfall.Arcanum.Infrastructure.Hosting;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Infrastructure.Workspaces.CodingTools;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>
/// Grimoire begin/finalize/discard and interrupt-cleanup side-effects shared by buffered and
/// streaming inference paths in <see cref="WizardIntelligenceProvider"/>.
/// </summary>
public sealed class GrimoireTurnWriter(
    IGrimoireRepository grimoire,
    ISessionTurnBeginStore turnBeginStore,
    SessionEventHub sessionEventHub,
    ILogger<GrimoireTurnWriter> logger,
    IGrimoireTurnCommitter? turnCommitter = null,
    SessionTurnConcurrencyGate? sessionTurnGate = null,
    ISessionTurnClaimBeginStore? claimedBeginStore = null,
    ISessionTurnClaimCoordinator? claims = null) : IDisposable
{
    private readonly SessionTurnConcurrencyGate _sessionTurnGate =
        sessionTurnGate ?? new SessionTurnConcurrencyGate();

    private readonly ConcurrentDictionary<TurnHandle, byte> _ownedTurnHandles = new();

    public const string PublicFinalizeFailureMessage =
        "The conversation reply could not be saved. Please try again.";

    public sealed class TurnHandle
    {
        private IDisposable? _sessionTurnLease;

        public Guid? AssistantEntryId { get; internal set; }

        internal long? SagaExtractionThroughSequence { get; set; }

        internal long SagaExtractionAfterSequenceExclusive { get; set; }

        public Guid? SessionId { get; internal set; }

        public SessionTurnClaimLease? ClaimLease { get; internal set; }

        public bool IsFinalized { get; internal set; }

        internal bool PartialReplyDropped { get; set; }

        internal Func<MemoryDelegationProtection?>? OutputProtection { get; set; }

        internal ImmutableArray<SagaUseCoordinate> SagaUses { get; set; } = [];

        internal void AttachSessionTurnLease(IDisposable lease)
        {
            if (ClaimLease is { } claim)
            {
                SessionTurnClaimLease.ActiveExecution execution = new(claim, lease);

                ClaimLease = execution.Lease;

                lease = execution;
            }

            _sessionTurnLease = lease;
        }

        internal void ReleaseSessionTurnLease() =>
            Interlocked.Exchange(ref _sessionTurnLease, null)?.Dispose();
    }

    /// <summary>Replaces the exact Saga input set of the branch that may commit this turn.</summary>
    public void SetSagaUses(TurnHandle handle, ImmutableArray<SagaUseCoordinate> uses)
    {
        ArgumentNullException.ThrowIfNull(handle);

        handle.SagaUses = uses.IsDefault ? [] : [.. uses.Take(50)];
    }

    /// <summary>
    /// Begins a buffered turn, or reports exactly why it could not.
    /// </summary>
    /// <remarks>
    /// Returns a <see cref="Result{T}"/> rather than a best-effort handle. The old contract caught every
    /// begin failure and returned an empty handle, so a deleted Campaign, a missing Session, or a
    /// binding mismatch all produced an ordinary-looking turn that simply persisted nothing — and the
    /// operator saw a normal answer to a conversation that no longer existed (§10.12).
    /// </remarks>
    public Task<Result<TurnHandle>> BeginBufferedAssistantReplyAsync(
        PingRequest request,
        ArcanumInvocationContext invocationContext,
        string prompt,
        string targetModel,
        CancellationToken cancellationToken,
        SessionTurnClaimLease? claimLease = null) =>
        BeginAssistantReplyCoreAsync(
            request,
            invocationContext,
            prompt,
            targetModel,
            cancellationToken,
            claimLease);

    /// <inheritdoc cref="BeginBufferedAssistantReplyAsync"/>
    public Task<Result<TurnHandle>> BeginStreamedAssistantReplyAsync(
        PingRequest request,
        ArcanumInvocationContext invocationContext,
        string prompt,
        string targetModel,
        CancellationToken cancellationToken,
        SessionTurnClaimLease? claimLease = null) =>
        BeginAssistantReplyCoreAsync(
            request,
            invocationContext,
            prompt,
            targetModel,
            cancellationToken,
            claimLease);

    /// <summary>
    /// Persists the assistant entry, then publishes to the session event hub.
    /// Returns <see langword="false"/> when the database finalize fails (callers should emit failure).
    /// Hub publication failure after a successful DB write is warning-only.
    /// </summary>
    public async Task<bool> TryFinalizeBufferedAssistantEntryAsync(
        TurnHandle handle,
        string finalText,
        string targetModel,
        CancellationToken cancellationToken,
        ProviderCallSensitivity? sensitivity = null,
        CovenantTurnCommitBinding? covenantCommit = null,
        Action? onReplySaved = null)
    {
        return await TryFinalizeAssistantEntryCoreAsync(
            handle,
            finalText,
            targetModel,
            cancellationToken,
            sensitivity,
            covenantCommit,
            onReplySaved).ConfigureAwait(false);
    }

    /// <inheritdoc cref="TryFinalizeBufferedAssistantEntryAsync"/>
    public async Task<bool> TryFinalizeStreamedAssistantEntryAsync(
        TurnHandle handle,
        string finalText,
        string targetModel,
        CancellationToken cancellationToken,
        ProviderCallSensitivity? sensitivity = null,
        CovenantTurnCommitBinding? covenantCommit = null,
        Action? onReplySaved = null)
    {
        return await TryFinalizeAssistantEntryCoreAsync(
            handle,
            finalText,
            targetModel,
            cancellationToken,
            sensitivity,
            covenantCommit,
            onReplySaved).ConfigureAwait(false);
    }

    public async Task<bool> ResolveInterruptedAsync(
        TurnHandle handle,
        string? streamedContent,
        CancellationToken cancellationToken,
        ProviderCallSensitivity? sensitivity = null,
        CovenantTurnCommitBinding? covenantCommit = null,
        SessionTurnClaimOutcome? interruptionOutcome = null)
    {
        if (handle.IsFinalized)
        {
            return true;
        }

        if (handle.AssistantEntryId is not { } entryId)
        {
            return true;
        }

        // An interrupted turn publishes no staged batch: the answer the operator would have judged
        // the proposal against never finished. Persisting the partial reply anyway is the trap — this
        // arm also runs after the completed arm's atomic commit has already failed, and it would
        // then commit the answer alone, losing an acknowledgement the proposal tool had already
        // reported. A turn that staged something therefore persists it with its answer or persists
        // neither, so the content is dropped here rather than committed without its batch.
        string? resolvedContent = covenantCommit is null ? streamedContent : null;

        SessionTurnClaimOutcome interrupted = interruptionOutcome
            ?? SessionTurnClaimOutcome.RestoredInterrupted(ErrorCodes.Hub.SessionTurnRestoredInterrupted, 409, []);

        await using var publication = new MemoryDelegationPublication(cancellationToken);

        try
        {
            if (!string.IsNullOrEmpty(resolvedContent))
            {
                // An interrupted protected stream is the case most likely to lose its label: the reply
                // is partial, the turn is unwinding, and the obvious thing to do is persist what
                // arrived. Persisting it unlabelled would launder exactly the taint the completed path
                // is careful to record, so the partial content takes the same committed arm.
                Result<bool> committed = await TryCommitProtectedAsync(
                        handle,
                        entryId,
                        resolvedContent,
                        sensitivity,
                        covenantCommit: null,
                        cancellationToken,
                        interruptionOutcome: interrupted, publication: publication)
                    .ConfigureAwait(false);

                if (committed.IsFailure)
                {
                    logger.LogError(
                        "Session {SessionId} interrupted assistant entry {AssistantEntryId} could not be committed with its label ({ErrorCode}).",
                        handle.SessionId, entryId, TurnLifecycleDiagnostics.SafeCode(committed.Error.Code));

                    return false;
                }

                if (!committed.Value)
                {
                    await grimoire
                        .FinalizeAssistantEntryAsync(entryId, resolvedContent, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                if (handle.ClaimLease is not null)
                {
                    Result discarded = await DiscardClaimedReplyAsync(handle, entryId, cancellationToken).ConfigureAwait(false);

                    if (discarded.IsFailure)
                    {
                        logger.LogWarning("Session {SessionId} interrupted assistant entry {AssistantEntryId} could not be discarded atomically ({ErrorCode}).",
                            handle.SessionId, entryId, TurnLifecycleDiagnostics.SafeCode(discarded.Error.Code));

                        return false;
                    }
                }
                else
                {
                    await grimoire.DiscardAssistantEntryAsync(entryId, cancellationToken).ConfigureAwait(false);
                }

                // Record the disposition only after discard succeeds. The public failure frame can
                // then explain the missing reply without exposing any of its content or claiming a
                // failed cleanup removed it.
                handle.PartialReplyDropped = !string.IsNullOrEmpty(streamedContent);
            }

            publication.Token.ThrowIfCancellationRequested();

            if (handle.ClaimLease is not null)
            {
                handle.IsFinalized = true;

                ReleaseTurnHandle(handle);

                SessionTurnClaimOutcome outcome = !string.IsNullOrEmpty(resolvedContent)
                    ? interrupted
                    : SessionTurnClaimOutcome.Discarded(interrupted.TerminalErrorCode!, interrupted.TerminalHttpStatus!.Value, interrupted.TerminalParameterBytes);

                return await CompleteClaimAsync(handle, committed: false, terminalOutcome: outcome).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            logger.LogWarning(
                "Grimoire could not resolve Session {SessionId} interrupted assistant entry {AssistantEntryId} ({ErrorCode}).",
                handle.SessionId, entryId, ErrorCodes.Hub.Error);

            return false;
        }
    }

    public async Task<bool> ResolveInterruptedAndMarkFinalizedAsync(
        TurnHandle handle,
        string? streamedContent,
        CancellationToken cancellationToken,
        ProviderCallSensitivity? sensitivity = null,
        CovenantTurnCommitBinding? covenantCommit = null,
        SessionTurnClaimOutcome? interruptionOutcome = null)
    {
        if (handle.IsFinalized)
        {
            return true;
        }

        bool resolved = await ResolveInterruptedAsync(
            handle,
            streamedContent,
            cancellationToken,
            sensitivity,
            covenantCommit,
            interruptionOutcome).ConfigureAwait(false);

        if (resolved)
        {
            handle.IsFinalized = true;

            ReleaseTurnHandle(handle);
        }

        return resolved;
    }

    public async Task TryResolveInterruptedOnStreamExitAsync(
        TurnHandle handle,
        string? streamedContent,
        ProviderCallSensitivity? sensitivity = null,
        CovenantTurnCommitBinding? covenantCommit = null,
        SessionTurnClaimOutcome? interruptionOutcome = null)
    {
        if (handle.IsFinalized || handle.AssistantEntryId is null)
        {
            return;
        }

        try
        {
            bool resolved = await ResolveInterruptedAndMarkFinalizedAsync(
                handle,
                streamedContent,
                CancellationToken.None,
                sensitivity,
                covenantCommit,
                interruptionOutcome).ConfigureAwait(false);

            if (!resolved) InferenceWorkAttempt.Current?.BlockContinuation();
        }
        catch (Exception)
        {
            InferenceWorkAttempt.Current?.BlockContinuation();

            logger.LogWarning(
                "Grimoire could not resolve Session {SessionId} interrupted streamed assistant entry {AssistantEntryId} during cleanup ({ErrorCode}).",
                handle.SessionId, handle.AssistantEntryId, ErrorCodes.Hub.Error);
        }
    }

    public Task TryAppendToolInteractionAsync(
        Guid? sessionId,
        string toolName,
        string arguments,
        string result,
        string modelUsed,
        CancellationToken cancellationToken,
        ProviderCallSensitivity? sensitivity = null,
        TurnHandle? handle = null) =>
        TryAppendToolInteractionAsync(sessionId, toolName, arguments, result, modelUsed, cancellationToken, sensitivity, handle, null);

    internal async Task TryAppendToolInteractionAsync(
        Guid? sessionId,
        string toolName,
        string arguments,
        string result,
        string modelUsed,
        CancellationToken cancellationToken,
        ProviderCallSensitivity? sensitivity,
        TurnHandle? handle,
        ToolInvocationCompletion? invocationCompletion)
    {
        if (!sessionId.HasValue)
        {
            return;
        }

        if (sensitivity is not null)
        {
            if (turnCommitter is null || handle?.ClaimLease is not { } claim || claim.Claim.SessionId != sessionId.Value)
                throw new InvalidOperationException("Protected tool persistence is unavailable.");

            var committed = await turnCommitter.AppendProtectedToolInteractionAsync(
                new(claim, toolName, arguments, result, modelUsed, sensitivity)
                {
                    InvocationCompletion = invocationCompletion,
                }, cancellationToken).ConfigureAwait(false);

            if (committed.IsFailure) throw new InvalidOperationException("The protected tool interaction could not be committed.");

            try
            {
                await PublishSavedEntryByIdAsync(sessionId.Value, committed.Value.CallEntryId, cancellationToken).ConfigureAwait(false);

                await PublishSavedEntryByIdAsync(sessionId.Value, committed.Value.ResultEntryId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                logger.LogWarning(
                    "Session {SessionId} committed tool entries {CallEntryId}/{ResultEntryId} could not be published ({ErrorCode}).",
                    sessionId, committed.Value.CallEntryId, committed.Value.ResultEntryId, ErrorCodes.Hub.Error);
            }

            return;
        }

        try
        {
            await grimoire
                .AppendToolInteractionAsync(
                    sessionId.Value,
                    toolName,
                    arguments,
                    result,
                    modelUsed,
                    cancellationToken)
                .ConfigureAwait(false);

            try
            {
                await PublishLatestSavedEntriesAsync(sessionId.Value, 2, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                logger.LogWarning(
                    "Session event hub could not publish tool interaction for Session {SessionId} ({ErrorCode}).",
                    sessionId, ErrorCodes.Hub.Error);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            InferenceWorkAttempt.Current?.BlockContinuation();

            logger.LogWarning("Grimoire could not append tool interaction for Session {SessionId} ({ErrorCode}).",
                sessionId, ErrorCodes.Hub.Error);
        }
    }

    internal Task<MandatoryToolInteractionProbeResult> ProbeToolInvocationReceiptAsync(
        MandatoryToolInteractionProbe probe, CancellationToken ct) =>
        grimoire.ProbeMandatoryToolInteractionAsync(probe, ct);

    internal async Task<MandatoryToolInteractionAppendResult> PersistToolInvocationReceiptAsync(
        MandatoryToolInteraction interaction, CancellationToken ct)
    {
        var append = await grimoire.AppendMandatoryToolInteractionAsync(interaction, ct).ConfigureAwait(false);

        if (append.Outcome is MandatoryToolInteractionAppendOutcome.NewlyCommitted or MandatoryToolInteractionAppendOutcome.RecoveredCommitted)
            await TryPublishMandatoryToolInteractionAsync(interaction.SessionId, interaction.Receipt, ct).ConfigureAwait(false);

        return append;
    }

    internal async ValueTask<ApplyPatchReceiptProbeResult>
        ProbeApplyPatchReceiptAsync(
            ApplyPatchReceiptProbe probe,
            CancellationToken cancellationToken)
    {
        MandatoryToolInteractionProbeResult result = await grimoire
            .ProbeMandatoryToolInteractionAsync(
                new MandatoryToolInteractionProbe(
                    probe.SessionId,
                    probe.Receipt,
                    probe.ToolCallId,
                    probe.ToolName,
                    probe.SerializedArguments,
                    probe.ModelUsed,
                    probe.CreatedAt),
                cancellationToken)
            .ConfigureAwait(false);

        if (result.Outcome
            == MandatoryToolInteractionProbeOutcome.Replayed)
        {
            try
            {
                await PublishSavedEntryByIdAsync(
                    probe.SessionId,
                    probe.Receipt.CallEntryId,
                    cancellationToken).ConfigureAwait(false);
                await PublishSavedEntryByIdAsync(
                    probe.SessionId,
                    probe.Receipt.ResultEntryId,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception,
                    "Session event hub could not publish recovered mandatory apply_patch receipt {ReceiptId}.",
                    probe.Receipt.Id);
            }
        }

        return new ApplyPatchReceiptProbeResult(
            result.Outcome switch
            {
                MandatoryToolInteractionProbeOutcome.NotFound =>
                    ApplyPatchReceiptProbeOutcome.NotFound,
                MandatoryToolInteractionProbeOutcome.Replayed =>
                    ApplyPatchReceiptProbeOutcome.Replayed,
                MandatoryToolInteractionProbeOutcome.Mismatched =>
                    ApplyPatchReceiptProbeOutcome.Mismatched,
                _ =>
                    ApplyPatchReceiptProbeOutcome.Unavailable,
            },
            result.Result);
    }

    internal async ValueTask<ApplyPatchReceiptPreflightResult>
        PreflightApplyPatchReceiptAsync(
            ApplyPatchReceiptPreflight preflight,
            CancellationToken cancellationToken)
    {
        MandatoryToolInteractionPreflightResult result = await grimoire
            .PreflightMandatoryToolInteractionAsync(
                new MandatoryToolInteraction(
                    preflight.SessionId,
                    preflight.Receipt,
                    preflight.ToolCallId,
                    preflight.ToolName,
                    preflight.SerializedArguments,
                    preflight.SerializedResult,
                    preflight.ModelUsed,
                    preflight.CreatedAt),
                cancellationToken)
            .ConfigureAwait(false);

        return new ApplyPatchReceiptPreflightResult(
            result.Outcome switch
            {
                MandatoryToolInteractionPreflightOutcome.Admitted =>
                    ApplyPatchReceiptPreflightOutcome.Admitted,
                MandatoryToolInteractionPreflightOutcome.Replayed =>
                    ApplyPatchReceiptPreflightOutcome.Replayed,
                MandatoryToolInteractionPreflightOutcome.Rejected =>
                    ApplyPatchReceiptPreflightOutcome.Rejected,
                MandatoryToolInteractionPreflightOutcome.Mismatched =>
                    ApplyPatchReceiptPreflightOutcome.Mismatched,
                _ =>
                    ApplyPatchReceiptPreflightOutcome.Unavailable,
            },
            result.Result);
    }

    internal async ValueTask<MandatoryToolInteractionAppendOutcome>
        PersistApplyPatchRecoveryReceiptAsync(
            ApplyPatchRecoveryReceipt receipt,
            CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);

        MandatoryToolInteraction interaction = new(
            receipt.SessionId,
            receipt.Receipt,
            receipt.ToolCallId,
            receipt.ToolName,
            receipt.SerializedArguments,
            receipt.SerializedResult,
            receipt.ModelUsed,
            receipt.CreatedAt);

        MandatoryToolInteractionAppendOutcome outcome;

        try
        {
            MandatoryToolInteractionAppendResult append = await grimoire
                .AppendMandatoryToolInteractionAsync(
                    interaction,
                    cancellationToken)
                .ConfigureAwait(false);

            outcome = append.Outcome;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Mandatory apply_patch recovery receipt {ReceiptId} could not be classified.",
                receipt.Receipt.Id);
            return MandatoryToolInteractionAppendOutcome.Ambiguous;
        }

        if (outcome is MandatoryToolInteractionAppendOutcome.NewlyCommitted
            or MandatoryToolInteractionAppendOutcome.RecoveredCommitted)
        {
            try
            {
                await TryPublishMandatoryToolInteractionAsync(
                    receipt.SessionId,
                    receipt.Receipt,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException cancellation)
            {
                cancellation.Data[
                    nameof(MandatoryToolInteractionAppendOutcome)] = outcome;
                throw;
            }
        }

        return outcome;
    }

    internal async ValueTask<ApplyPatchPendingReceiptHandoffResult>
        HandlePendingApplyPatchReceiptAsync(
            PendingApplyPatchReceipt pending,
            CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pending);

        MandatoryToolInteraction interaction = new(
            pending.SessionId,
            pending.Receipt,
            pending.ToolCallId,
            pending.ToolName,
            pending.SerializedArguments,
            pending.SerializedResult,
            pending.ModelUsed,
            pending.CreatedAt);

        MandatoryToolInteractionAppendOutcome outcome;

        try
        {
            MandatoryToolInteractionAppendResult append = await grimoire
                .AppendMandatoryToolInteractionAsync(
                    interaction,
                    cancellationToken)
                .ConfigureAwait(false);

            outcome = append.Outcome;
        }
        catch (OperationCanceledException cancellation)
        {
            outcome = ReadCancellationOutcome(cancellation)
                ?? MandatoryToolInteractionAppendOutcome.Ambiguous;

            ApplyPatchPendingReceiptHandoffResult resolved =
                await ResolvePendingReceiptOutcomeAsync(
                    pending,
                    outcome).ConfigureAwait(false);

            AttachRecovery(cancellation, resolved);
            cancellation.Data[nameof(MandatoryToolInteractionAppendOutcome)] =
                outcome;

            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Mandatory apply_patch receipt {ReceiptId} could not be classified; relative recovery artifacts were retained: {RecoveryArtifactPaths}.",
                pending.Receipt.Id,
                FormatRecoveryPaths(pending.Recovery?.ArtifactPaths));

            outcome = MandatoryToolInteractionAppendOutcome.Ambiguous;
        }

        ApplyPatchPendingReceiptHandoffResult result =
            await ResolvePendingReceiptOutcomeAsync(
                pending,
                outcome).ConfigureAwait(false);

        if (outcome is MandatoryToolInteractionAppendOutcome.NewlyCommitted
            or MandatoryToolInteractionAppendOutcome.RecoveredCommitted)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                OperationCanceledException cancellation =
                    new(cancellationToken);
                cancellation.Data[nameof(MandatoryToolInteractionAppendOutcome)] =
                    outcome;
                AttachRecovery(cancellation, result);
                throw cancellation;
            }

            try
            {
                await TryPublishMandatoryToolInteractionAsync(
                    pending,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException cancellation)
            {
                cancellation.Data[nameof(MandatoryToolInteractionAppendOutcome)] =
                    outcome;
                AttachRecovery(cancellation, result);
                throw;
            }
        }

        return result;
    }

    private async ValueTask<ApplyPatchPendingReceiptHandoffResult>
        ResolvePendingReceiptOutcomeAsync(
            PendingApplyPatchReceipt pending,
            MandatoryToolInteractionAppendOutcome outcome)
    {
        if (outcome is MandatoryToolInteractionAppendOutcome.NewlyCommitted
            or MandatoryToolInteractionAppendOutcome.RecoveredCommitted)
        {
            WorkspaceArtifactCleanupResult cleanup =
                await pending.MarkIrreversibleAsync(
                    CancellationToken.None).ConfigureAwait(false);

            ArcanumMetrics.ApplyPatchArtifactCleanupTotal.Add(
                1,
                new KeyValuePair<string, object?>(
                    "outcome",
                    cleanup.Complete ? "complete" : "retained"));

            if (!cleanup.Complete)
            {
                logger.LogWarning(
                    "Committed apply_patch receipt {ReceiptId} retained {ArtifactCount} recovery artifacts after bounded cleanup: {RecoveryArtifactPaths}.",
                    pending.Receipt.Id,
                    cleanup.RetainedArtifactPaths.Count,
                    FormatRecoveryPaths(cleanup.RetainedArtifactPaths));
            }

            return new ApplyPatchPendingReceiptHandoffResult(
                outcome,
                cleanup,
                Rollback: null);
        }

        if (outcome == MandatoryToolInteractionAppendOutcome.Failed)
        {
            WorkspaceRollbackResult rollback =
                await pending.RollbackAsync(
                    CancellationToken.None).ConfigureAwait(false);

            if (!rollback.Complete)
            {
                logger.LogWarning(
                    "Failed apply_patch receipt {ReceiptId} could not fully roll back; operator recovery is required for relative paths {AffectedPaths} using artifacts {RecoveryArtifactPaths}.",
                    pending.Receipt.Id,
                    FormatRecoveryPaths(rollback.Recovery?.AffectedPaths),
                    FormatRecoveryPaths(rollback.Recovery?.ArtifactPaths));

                await pending.AbandonAsync().ConfigureAwait(false);
            }

            return new ApplyPatchPendingReceiptHandoffResult(
                outcome,
                Cleanup: null,
                rollback);
        }

        await pending.AbandonAsync().ConfigureAwait(false);

        logger.LogError(
            "Ambiguous apply_patch receipt {ReceiptId} retained applied workspace changes; operator recovery artifacts: {RecoveryArtifactPaths}.",
            pending.Receipt.Id,
            FormatRecoveryPaths(pending.Recovery?.ArtifactPaths));

        return new ApplyPatchPendingReceiptHandoffResult(
            MandatoryToolInteractionAppendOutcome.Ambiguous,
            Cleanup: null,
            Rollback: null);
    }

    private Task TryPublishMandatoryToolInteractionAsync(
        PendingApplyPatchReceipt pending,
        CancellationToken cancellationToken) =>
        TryPublishMandatoryToolInteractionAsync(
            pending.SessionId,
            pending.Receipt,
            cancellationToken);

    private async Task TryPublishMandatoryToolInteractionAsync(
        Guid sessionId,
        ToolInteractionReceipt receipt,
        CancellationToken cancellationToken)
    {
        try
        {
            await PublishSavedEntryByIdAsync(
                sessionId,
                receipt.CallEntryId,
                cancellationToken).ConfigureAwait(false);
            await PublishSavedEntryByIdAsync(
                sessionId,
                receipt.ResultEntryId,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Session event hub could not publish durable tool receipt {ReceiptId}.",
                receipt.Id);
        }
    }

    private static MandatoryToolInteractionAppendOutcome?
        ReadCancellationOutcome(OperationCanceledException cancellation) =>
        cancellation.Data[nameof(MandatoryToolInteractionAppendOutcome)]
            is MandatoryToolInteractionAppendOutcome outcome
            ? outcome
            : null;

    private static void AttachRecovery(
        OperationCanceledException cancellation,
        ApplyPatchPendingReceiptHandoffResult result)
    {
        WorkspaceCommitRecovery? recovery =
            result.Rollback?.Recovery;

        if (recovery is not null)
        {
            cancellation.Data[nameof(WorkspaceCommitRecovery)] = recovery;
        }
    }

    private static string FormatRecoveryPaths(
        IReadOnlyList<string>? paths)
    {
        string[] normalized =
            WorkspaceRelativePath.NormalizeDistinctOrdered(paths);

        return normalized.Length == 0
            ? "[none]"
            : string.Join(", ", normalized);
    }

    private async Task<Result<TurnHandle>> BeginAssistantReplyCoreAsync(
        PingRequest request,
        ArcanumInvocationContext invocationContext,
        string prompt,
        string targetModel,
        CancellationToken cancellationToken,
        SessionTurnClaimLease? claimLease)
    {
        ArgumentNullException.ThrowIfNull(invocationContext);

        if (claimLease is not null
            && (claimedBeginStore is null || claims is null || turnCommitter is null
                || !claimLease.IsExecutable || IsStateless(request)
                || (request.SessionId is { } named && named != Guid.Empty && named != claimLease.Claim.SessionId)))
        {
            return new Error(ErrorCodes.Covenant.Unavailable,
                "The claimed Session reply cannot begin without its atomic persistence ports and exact reserved identity.");
        }

        if (request.RecoveryCheckpointId is { } checkpointId)
        {
            if (claimLease is null) return SessionRecoveryRequests.Conflict;

            claimLease = claimLease with { RecoveryCheckpointId = checkpointId };
        }

        // A stateless turn has no durable Session by construction, so there is nothing to begin and
        // nothing to fail. It is the one legitimate handle-free success.
        if (IsStateless(request))
        {
            return Result<TurnHandle>.Success(new TurnHandle());
        }

        CanonicalCampaignContext campaign = invocationContext.Campaign ?? CanonicalCampaignContext.GlobalOnly;

        // A request naming a Session must use that Session or fail; only a request naming none may
        // create one, and it creates it bound to the Campaign the resolver already decided.
        Result<Guid> sessionId = claimLease is not null
            ? Result<Guid>.Success(claimLease.Claim.SessionId)
            : request.SessionId is { } existing && existing != Guid.Empty
            ? Result<Guid>.Success(existing)
            : await turnBeginStore
                .CreateBoundSessionAsync(campaign, prompt, cancellationToken)
                .ConfigureAwait(false);

        if (sessionId.IsFailure)
        {
            logger.LogWarning("Grimoire could not begin Session {SessionId} assistant entry {AssistantEntryId} ({ErrorCode}).",
                request.SessionId, claimLease?.FutureAssistantEntryId, TurnLifecycleDiagnostics.SafeCode(sessionId.Error.Code));

            return sessionId.Error;
        }

        InferenceWorkAttempt? attempt = InferenceWorkAttempt.Current;

        bool acquired = attempt is null
            ? _sessionTurnGate.TryAcquire(sessionId.Value, out IDisposable? sessionTurnLease)
            : attempt.Work.TryHoldSession(_sessionTurnGate, sessionId.Value, out sessionTurnLease);

        if (!acquired)
        {
            return new Error(
                ErrorCodes.Hub.SessionTurnBusy,
                "This Session already has a turn in flight, so a second one cannot claim it.");
        }

        try
        {
            SessionInputConsumption? input = attempt?.Input is { } message
                ? new SessionInputConsumption(attempt.Work.Id, message.Receipt.MessageId, attempt.Id)
                : null;

            Result<AssistantReplyBeginReceipt> receipt;

            if (claimLease is not null)
            {
                if (input is not null) claimLease = claimLease with { InputConsumption = input };

                receipt = await claimedBeginStore!
                    .BeginClaimedAssistantReplyAsync(claimLease, campaign, prompt, targetModel, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (input is not null)
            {
                receipt = await turnBeginStore
                    .BeginAssistantReplyFromInputAsync(sessionId.Value, campaign, prompt, targetModel, input, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                receipt = await turnBeginStore.BeginAssistantReplyAsync(sessionId.Value, campaign, prompt, targetModel, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (receipt.IsFailure)
            {
                logger.LogWarning("Grimoire could not begin Session {SessionId} assistant entry {AssistantEntryId} ({ErrorCode}).",
                    sessionId.Value, claimLease?.FutureAssistantEntryId, TurnLifecycleDiagnostics.SafeCode(receipt.Error.Code));

                return receipt.Error;
            }

            if (claimLease is not null && (receipt.Value.AssistantEntryId != claimLease.FutureAssistantEntryId
                || receipt.Value.SessionId != claimLease.Claim.SessionId))
            {
                return new Error(ErrorCodes.Covenant.IntegrityFailure,
                    "The atomic begin did not return the identity this Session claim reserved.");
            }

            TurnHandle handle = new()
            {
                SessionId = receipt.Value.SessionId,
                AssistantEntryId = receipt.Value.AssistantEntryId,
                ClaimLease = claimLease,
                SagaExtractionAfterSequenceExclusive =
                    receipt.Value.Preflight.PreRequestHistoryRevision,
            };

            handle.AttachSessionTurnLease(sessionTurnLease!);

            _ownedTurnHandles.TryAdd(handle, 0);

            sessionTurnLease = null;

            if (input is not null) attempt!.MarkInputCommitted();

            try
            {
                await PublishLatestSavedEntriesAsync(receipt.Value.SessionId, 2, claimLease is null ? cancellationToken : CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Publication is best-effort on purpose: the rows are already committed, and failing the
                // turn here would discard a durable answer over an event nobody is required to receive.
                logger.LogWarning(
                    "Session event hub could not publish begin-assistant entry {AssistantEntryId} for Session {SessionId} ({ErrorCode}).",
                    handle.AssistantEntryId, handle.SessionId, ErrorCodes.Hub.Error);
            }

            return Result<TurnHandle>.Success(handle);
        }
        finally
        {
            sessionTurnLease?.Dispose();
        }
    }

    /// <summary>
    /// Commits a reply, its sensitivity label, and this turn's staged Covenant batch in one
    /// transaction.
    /// </summary>
    /// <remarks>
    /// Returns <see langword="false"/> — "not mine" — for the ordinary reply, which continues through the
    /// unchanged finalize path. A reply the turn proved Covenant-derived comes here because for that
    /// reply the label is not optional decoration: the next turn decides whether it owes a disclosure
    /// by reading exactly this row, so a response persisted without its label is a response that
    /// silently launders taint out of the Session. A reply carrying a staged batch comes here too,
    /// whatever its label, because the batch and the answer share a fate.
    ///
    /// <para>The turn's collector is sealed here rather than by the caller, because sealing and
    /// publishing have to share one failure envelope. A batch frozen earlier would be a sealed
    /// collector nobody was yet committed to publishing; a batch frozen later could not be inside the
    /// transaction that carries the answer. Sealed-then-refused is safe: the turn scope discards the
    /// collector on disposal, so a batch that did not commit is one nobody can publish afterwards.</para>
    ///
    /// <para>Failure is a refusal, not a downgrade. Writing the content without the label would be the
    /// one outcome worse than losing the reply, and so would writing it without the batch the proposal
    /// tool has already told the model was recorded.</para>
    /// </remarks>
    private async Task<Result<bool>> TryCommitProtectedAsync(
        TurnHandle handle,
        Guid finalizeId,
        string finalText,
        ProviderCallSensitivity? sensitivity,
        CovenantTurnCommitBinding? covenantCommit,
        CancellationToken cancellationToken,
        SessionTurnClaimOutcome? interruptionOutcome = null,
        MemoryDelegationPublication? publication = null)
    {
        // Two independent reasons to come here, and neither implies the other. A Covenant-derived
        // reply owes its label; a turn holding a staged batch owes an atomic publication. The first
        // proposal an agent ever authors has the second without the first — its Covenant was empty,
        // so the call that carried the proposal tool showed the provider no Covenant bytes at all —
        // and selecting the committer on the label alone refused exactly that turn.
        var protection = handle.OutputProtection?.Invoke();

        if (protection is not null) sensitivity = ProviderCallSensitivities.Merge(sensitivity, protection.Sensitivity);

        bool owesLabel = sensitivity is { Level: ContentSensitivity.CovenantDerived };

        if (turnCommitter is null
            || (!owesLabel && protection is null && covenantCommit is null && handle.ClaimLease is null && handle.SagaUses.IsEmpty)
            || handle.SessionId is not { } sessionId)
        {
            // The ordinary reply has nothing to lose on this arm. A turn holding a staged batch does:
            // "not mine" hands it to a finalize path that writes content alone, so a turn that cannot
            // reach the atomic committer refuses rather than publishing half of what it owes.
            return !owesLabel && protection is null && covenantCommit is null && handle.ClaimLease is null
                ? Result<bool>.Success(false)
                : Result<bool>.Failure(new Error(
                    ErrorCodes.Covenant.Unavailable,
                    "This turn staged a Covenant mutation that its finalization cannot publish atomically."));
        }

        ImmutableArray<CovenantMutationIntent> mutations = [];

        CovenantMutationBatchBinding? mutationBinding = null;

        if (covenantCommit is { } staged)
        {
            Result<ImmutableArray<CovenantMutationIntent>> frozen = staged.Collector.Seal(
                staged.CommittedBranchId,
                staged.FinalBranchOrdinal);

            if (frozen.IsFailure)
            {
                return Result<bool>.Failure(frozen.Error);
            }

            mutations = frozen.Value;

            // An empty seal is an ordinary outcome, not a defect: every intent this turn staged
            // belonged to a branch the provider abandoned. It publishes nothing and binds nothing.
            mutationBinding = mutations.IsEmpty
                ? null
                : new CovenantMutationBatchBinding(
                    staged.DatasetGeneration,
                    staged.ExpectedKeyReclamationEpoch,
                    ExpectedCampaignRegistryEpoch: null);
        }

        if (protection is not null)
        {
            // A nonempty source mutation revokes every consumed root. Its atomic answer cannot be
            // published under that root, and holding an effect across its writer would self-drain.
            if (!mutations.IsEmpty || publication is null)
                return new Error(ErrorCodes.MemoryDelegation.StaleSource, "Protected publication cannot accompany a source mutation.");

            var admitted = await publication.AdmitAsync(protection).ConfigureAwait(false);

            if (admitted.IsFailure) return admitted.Error;

            cancellationToken = publication.Token;
        }

        Result<TurnCommitReceipt> committed = await turnCommitter
            .CommitTurnAsync(
                new TurnCommitRequest(
                    finalizeId,
                    sessionId,
                    AssistantFinalizationOutcome.Committed,
                    finalText,
                    handle.ClaimLease?.Claim.RequestDigest ?? RequestIdentity(sessionId, finalizeId),

                    // An unlabelled staging turn commits its batch under the label it actually
                    // earned. Borrowing CovenantDerived to reach this committer would taint a reply
                    // that carries no Covenant bytes, and every later turn in the Session with it.
                    sensitivity?.Level ?? ContentSensitivity.None,
                    sensitivity?.Provenance ?? GenerationProvenance.CreateExact([]),
                    finalReceiptDigest: null,
                    mutations,
                    mutationBinding,
                    claimInterruption: interruptionOutcome is not null && handle.ClaimLease is { } interruptedLease
                        ? new SessionTurnClaimInterruption(interruptedLease, interruptionOutcome)
                        : null,
                    sagaUses: interruptionOutcome is null ? handle.SagaUses : []),
                cancellationToken)
            .ConfigureAwait(false);

        if (committed.IsSuccess && handle.ClaimLease is not null
            && (committed.Value.AssistantEntryId != finalizeId || committed.Value.Outcome is not AssistantFinalizationOutcome.Committed))
        {
            return new Error(ErrorCodes.Covenant.IntegrityFailure, "The atomic finalizer returned a different claimed assistant outcome.");
        }

        if (committed.IsSuccess
            && committed.Value.ThroughEntrySequence is { } throughEntrySequence)
        {
            handle.SagaExtractionThroughSequence = throughEntrySequence;
        }

        return committed.IsFailure
            ? Result<bool>.Failure(committed.Error)
            : Result<bool>.Success(true);
    }

    private async Task<bool> CompleteClaimAsync(TurnHandle handle, bool committed, SessionTurnClaimOutcome? terminalOutcome = null)
    {
        if (handle.ClaimLease is not { } claimLease)
        {
            return true;
        }

        try
        {
            SessionTurnClaimOutcome outcome = terminalOutcome ?? (committed
                ? SessionTurnClaimOutcome.Committed()
                : SessionTurnClaimOutcome.Discarded(ErrorCodes.Hub.SessionTurnRestoredInterrupted, 409, []));

            Result<SessionTurnClaim> result = await claims!.CompleteAsync(
                claimLease, outcome, CancellationToken.None).ConfigureAwait(false);

            if (result.IsFailure)
            {
                logger.LogWarning("Session {SessionId} saved assistant entry {AssistantEntryId} could not settle claim {ClaimId} ({ErrorCode}).",
                    handle.SessionId, handle.AssistantEntryId, claimLease.Claim.ClaimId, TurnLifecycleDiagnostics.SafeCode(result.Error.Code));
            }

            return result.IsSuccess;
        }
        catch (Exception)
        {
            logger.LogWarning("Session {SessionId} saved assistant entry {AssistantEntryId} could not settle claim {ClaimId} ({ErrorCode}).",
                handle.SessionId, handle.AssistantEntryId, claimLease.Claim.ClaimId, ErrorCodes.Hub.Error);

            return false;
        }
    }

    private async Task<Result> DiscardClaimedReplyAsync(TurnHandle handle, Guid entryId, CancellationToken cancellationToken)
    {
        if (handle.ClaimLease is not { } claimLease || handle.SessionId is not { } sessionId || turnCommitter is null)
        {
            return new Error(ErrorCodes.Covenant.Unavailable, "The claimed reply cannot be discarded without its atomic finalizer.");
        }

        Result<TurnCommitReceipt> discarded = await turnCommitter.CommitTurnAsync(
            new TurnCommitRequest(entryId, sessionId, AssistantFinalizationOutcome.Discarded, string.Empty,
                claimLease.Claim.RequestDigest, ContentSensitivity.None, GenerationProvenance.CreateExact([]),
                finalReceiptDigest: null, []), cancellationToken).ConfigureAwait(false);

        if (discarded.IsFailure)
        {
            return discarded.Error;
        }

        return discarded.Value.AssistantEntryId == entryId && discarded.Value.Outcome is AssistantFinalizationOutcome.Discarded
            ? Result.Success()
            : Result.Failure(new Error(ErrorCodes.Covenant.IntegrityFailure, "The atomic finalizer returned a different claimed assistant outcome."));
    }

    /// <summary>The content-free identity of an unclaimed legacy finalization.</summary>
    /// <remarks>Claimed public turns use the accepted request digest persisted on their claim.</remarks>
    private static CovenantDigest RequestIdentity(Guid sessionId, Guid assistantEntryId) =>
        new(System.Security.Cryptography.SHA256.HashData(
        [
            .. System.Text.Encoding.ASCII.GetBytes("Arcanum.Covenant.TurnCommitRequestIdentity.v1"),
            0x00,
            .. sessionId.ToByteArray(),
            .. assistantEntryId.ToByteArray(),
        ]));

    private async Task<bool> TryFinalizeAssistantEntryCoreAsync(
        TurnHandle handle,
        string finalText,
        string targetModel,
        CancellationToken cancellationToken,
        ProviderCallSensitivity? sensitivity,
        CovenantTurnCommitBinding? covenantCommit,
        Action? onReplySaved)
    {
        if (handle.AssistantEntryId is not { } finalizeId)
        {
            return true;
        }

        await using var publication = new MemoryDelegationPublication(cancellationToken);

        try
        {
            Result<bool> committed = await TryCommitProtectedAsync(
                    handle,
                    finalizeId,
                    finalText,
                    sensitivity,
                    covenantCommit,
                    cancellationToken, publication: publication)
                .ConfigureAwait(false);

            if (committed.IsFailure)
            {
                logger.LogError(
                    "Session {SessionId} assistant entry {AssistantEntryId} could not be committed with its label ({ErrorCode}).",
                    handle.SessionId, finalizeId, TurnLifecycleDiagnostics.SafeCode(committed.Error.Code));

                return false;
            }

            if (!committed.Value)
            {
                long? throughEntrySequence = await grimoire
                    .FinalizeAssistantEntryWithFrontierAsync(
                        finalizeId,
                        finalText,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (throughEntrySequence is not null)
                {
                    handle.SagaExtractionThroughSequence = throughEntrySequence;
                }
            }

            // Once the answer is durable, cancellation may end its delivery but cannot undo the save.
            handle.IsFinalized = true;

            onReplySaved?.Invoke();

            publication.Token.ThrowIfCancellationRequested();

            // The matching durable receipt already proved the reply saved. Claim settlement is
            // recoverable from that receipt on exact-key acquisition; it cannot reverse commit truth.
            _ = await CompleteClaimAsync(handle, committed: true).ConfigureAwait(false);

            if (handle.SessionId is { } publishSessionId)
            {
                try
                {
                    await PublishSavedEntryByIdAsync(
                            publishSessionId,
                            finalizeId,
                            publication.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (publication.Token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    logger.LogWarning(
                        "Session event hub could not publish finalized assistant entry {AssistantEntryId} for Session {SessionId} ({ErrorCode}).",
                        finalizeId, handle.SessionId, ErrorCodes.Hub.Error);
                }
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            logger.LogWarning("Grimoire could not finalize Session {SessionId} assistant entry {AssistantEntryId} ({ErrorCode}).",
                handle.SessionId, finalizeId, ErrorCodes.Hub.Error);

            try
            {
                if (handle.ClaimLease is not null)
                {
                    Result discarded = await DiscardClaimedReplyAsync(handle, finalizeId, CancellationToken.None).ConfigureAwait(false);

                    if (discarded.IsSuccess)
                    {
                        handle.PartialReplyDropped = !string.IsNullOrEmpty(finalText);

                        _ = await CompleteClaimAsync(handle, committed: false).ConfigureAwait(false);
                    }
                }
                else
                {
                    await grimoire.DiscardAssistantEntryAsync(finalizeId, CancellationToken.None).ConfigureAwait(false);

                    handle.PartialReplyDropped = !string.IsNullOrEmpty(finalText);
                }
            }
            catch (Exception)
            {
                logger.LogWarning(
                    "Grimoire could not resolve Session {SessionId} interrupted assistant entry {AssistantEntryId} after finalize failure ({ErrorCode}).",
                    handle.SessionId, finalizeId, ErrorCodes.Hub.Error);
            }

            handle.IsFinalized = true;

            ReleaseTurnHandle(handle);

            return false;
        }
    }

    /// <summary>
    /// Releases this turn's process-local Session ownership after its Saga request has been handed to
    /// the extraction queue.
    /// </summary>
    /// <remarks>
    /// Successful database finalization deliberately does not release the lease. The request's
    /// attachment provenance and inclusive entry frontier are enqueued immediately afterwards by the
    /// Wizard; admitting the next same-Session turn in between would let its wider frontier reach the
    /// queue first and classify both turns under the later turn's provenance.
    /// </remarks>
    internal void CompleteSagaExtractionHandoff(TurnHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);

        ReleaseTurnHandle(handle);
    }

    private void ReleaseTurnHandle(TurnHandle handle)
    {
        _ = _ownedTurnHandles.TryRemove(handle, out _);

        handle.ReleaseSessionTurnLease();
    }

    public void Dispose()
    {
        foreach (TurnHandle handle in _ownedTurnHandles.Keys)
        {
            ReleaseTurnHandle(handle);
        }
    }

    private async Task PublishLatestSavedEntriesAsync(Guid sessionId, int takeLast, CancellationToken cancellationToken)
    {
        List<GrimoireEntryDto>? entries = await grimoire
            .GetRecentSessionEntriesAsync(sessionId, takeLast, cancellationToken)
            .ConfigureAwait(false);

        if (entries is null || entries.Count == 0)
        {
            return;
        }

        foreach (GrimoireEntryDto dto in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            sessionEventHub.Publish(sessionId, ToEntry(dto, sessionId));
        }
    }

    private async Task PublishSavedEntryByIdAsync(Guid sessionId, Guid entryId, CancellationToken cancellationToken)
    {
        GrimoireEntryDto? dto = await grimoire
            .GetEntryByIdAsync(sessionId, entryId, cancellationToken)
            .ConfigureAwait(false);

        if (dto is null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        sessionEventHub.Publish(sessionId, ToEntry(dto, sessionId));
    }

    private static Entry ToEntry(GrimoireEntryDto dto, Guid sessionId) =>
        new()
        {
            Id = dto.Id,

            SessionId = sessionId,

            Role = dto.Role,

            Content = dto.Content,

            ModelUsed = dto.ModelUsed,

            CreatedAt = dto.CreatedAt,
        };

    private static bool IsStateless(PingRequest request) =>
        request.StatelessMessages is { Count: > 0 };
}

/// <summary>Only declared lifecycle codes belong beside content-free turn identities in diagnostics.</summary>
internal static class TurnLifecycleDiagnostics
{
    internal static string SafeCode(string code) => code switch
    {
        ErrorCodes.Covenant.Unavailable or ErrorCodes.Covenant.StaleSnapshot
            or ErrorCodes.Covenant.IntegrityFailure or ErrorCodes.Covenant.LifecycleConflict
            or ErrorCodes.Covenant.CapacityExceeded or ErrorCodes.Covenant.ForbiddenAuthority
            or ErrorCodes.Covenant.RevisionConflict
            or ErrorCodes.Covenant.OperatorAuthorityUnavailable or ErrorCodes.Covenant.CampaignBindingConflict
            or ErrorCodes.Covenant.NotFound or ErrorCodes.Covenant.InvalidScope
            or ErrorCodes.Covenant.InvalidContent or ErrorCodes.Covenant.MaintenanceFailed
            or ErrorCodes.Session.NotFound or ErrorCodes.Session.CampaignBindingRequired or ErrorCodes.Campaign.NotFound
            or ErrorCodes.Grimoire.WriteFailed or ErrorCodes.Grimoire.MaintenanceUnavailable or ErrorCodes.Hub.SessionTurnBusy
            or ErrorCodes.Hub.SessionTurnRestoredInterrupted or ErrorCodes.Security.IdempotencyConflict
            or ErrorCodes.MemoryDelegation.StaleSource or ErrorCodes.MemoryDelegation.Unavailable => code,
        _ => ErrorCodes.Hub.Error,
    };
}
