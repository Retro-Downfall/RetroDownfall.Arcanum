using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using RetroDownfall.Arcanum.Api.Tower;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Core.Tower;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>Joins each attempt before admitting another one under the same work and Session owner.</summary>
internal static class InferenceWorkStream
{
    internal static async IAsyncEnumerable<IntelligenceEvent> RunUnsteeredAsync(
        HttpContext context, InferenceWorkRegistry.Work work, IArcanumIntelligenceProvider intelligence,
        PingRequest request, CanonicalCampaignContext? campaign, InferenceAuditContext? audit,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using InferenceWorkAttempt attempt = work.BeginAttempt(null, cancellationToken);

        await using ScopedFrames frames = new(context, intelligence, request, campaign, audit, attempt);

        while (await frames.MoveNextAsync().ConfigureAwait(false))
        {
            yield return frames.Current;
        }
    }

    internal static async IAsyncEnumerable<IntelligenceEvent> RunAsync(
        HttpContext context, InferenceWorkRegistry.Work work, IArcanumIntelligenceProvider intelligence,
        PingRequest original, CanonicalCampaignContext? campaign, InferenceAuditContext? audit,
        ISessionInputStore store, InferenceWorkMessagePreparation preparation,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        PingRequest current = original;

        StoredSessionInput? input = null;

        while (true)
        {
            IntelligenceEvent? terminal = null;

            bool continuationPublished = false;

            await using (InferenceWorkAttempt attempt = work.BeginAttempt(input, cancellationToken))
            {
                await using (ScopedFrames frames = new(context, intelligence, current, campaign, audit, attempt))
                {
                    while (await frames.MoveNextAsync().ConfigureAwait(false))
                    {
                        IntelligenceEvent frame = frames.Current;

                        if (input is not null && !continuationPublished && attempt.InputCommitted)
                        {
                            continuationPublished = true;

                            yield return await ContinuationFrameAsync(store, input, attempt.Id, cancellationToken).ConfigureAwait(false);
                        }

                        if (frame.Type is IntelligenceEventType.Result or IntelligenceEventType.Error)
                        {
                            terminal = frame;
                        }
                        else if (input is null || continuationPublished)
                        {
                            yield return frame;
                        }
                    }
                }

                if (input is not null && !continuationPublished && attempt.InputCommitted)
                {
                    yield return await ContinuationFrameAsync(store, input, attempt.Id, cancellationToken).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();

                bool canContinue = attempt.CanContinue && (attempt.WasSteered || terminal?.Type == IntelligenceEventType.Result);

                string terminalState = terminal?.Type switch
                {
                    IntelligenceEventType.Result when !attempt.WasSteered => "completed",
                    IntelligenceEventType.Error when !attempt.WasSteered => "failed",
                    _ => "interrupted",
                };

                Selection decision = await SelectAsync(context, work, original, campaign, store, preparation, canContinue, terminalState, cancellationToken)
                    .ConfigureAwait(false);

                foreach (InferenceWorkMessageReceiptDto receipt in decision.Changed)
                {
                    yield return new IntelligenceEvent(IntelligenceEventType.WorkMessage, "Correction receipt updated.")
                    {
                        WorkMessage = receipt,
                    };
                }

                if (decision.Error is { } error)
                {
                    yield return new IntelligenceEvent(IntelligenceEventType.Error, error.Message, error.Code);

                    yield break;
                }

                if (decision.Next is null)
                {
                    if (terminal is not null && !attempt.WasSteered)
                    {
                        yield return terminal;
                    }
                    else if (attempt.WasSteered)
                    {
                        yield return new IntelligenceEvent(IntelligenceEventType.Error,
                            "The previous attempt could not settle safely. Your correction is still in the inbox.",
                            ErrorCodes.Hub.ToolReconciliationRequired);
                    }

                    yield break;
                }

                input = decision.Next;

                current = decision.Request!;
            }
        }
    }

    private static async Task<IntelligenceEvent> ContinuationFrameAsync(
        ISessionInputStore store, StoredSessionInput input, Guid attemptId, CancellationToken ct)
    {
        Result<InferenceWorkMessageReceiptDto?> recorded = await store.ReadStatusAsync(
            input.Receipt.WorkId, input.Receipt.MessageId, ct).ConfigureAwait(false);

        if (recorded.IsFailure || recorded.Value is not { State: InferenceWorkMessageStates.Consumed } receipt
            || receipt.AttemptId != attemptId)
        {
            throw new InvalidOperationException("The committed steering message has no matching receipt.");
        }

        return new IntelligenceEvent(IntelligenceEventType.WorkContinuation, "Continuing work with your correction.", input.Payload!.Input.Prompt)
        {
            WorkMessage = receipt,
        };
    }

    private static async Task<Selection> SelectAsync(
        HttpContext context, InferenceWorkRegistry.Work work, PingRequest original, CanonicalCampaignContext? campaign,
        ISessionInputStore store, InferenceWorkMessagePreparation preparation, bool canContinue,
        string terminalState, CancellationToken ct)
    {
        using IDisposable order = await work.EnterMessageOrderAsync(ct).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        async Task<Result<IReadOnlyList<InferenceWorkMessageReceiptDto>>> HoldPendingAsync()
        {
            Result<IReadOnlyList<InferenceWorkMessageReceiptDto>> held = await store.HoldPendingAsync(work.Id, ct).ConfigureAwait(false);

            if (held.IsSuccess && held.Value.Any(static receipt => receipt.State == InferenceWorkMessageStates.Held))
            {
                work.MarkCorrectionHeld();
            }

            return held;
        }

        Selection Finish(IReadOnlyList<InferenceWorkMessageReceiptDto> changed, Error? error = null)
        {
            work.CloseInputAdmission(error is null ? terminalState : "failed");

            return new(null, null, changed, error);
        }

        if (!work.HadInput)
        {
            return Finish([]);
        }

        if (!canContinue || work.SessionId is not { } sessionId)
        {
            Result<IReadOnlyList<InferenceWorkMessageReceiptDto>> held = await HoldPendingAsync().ConfigureAwait(false);

            return held.IsSuccess ? Finish(held.Value) : Finish([], held.Error);
        }

        SessionInputTarget target = new(work.Id, sessionId);

        Result bound = await store.BindAsync(target, ct).ConfigureAwait(false);

        if (bound.IsFailure)
        {
            return Finish([], bound.Error);
        }

        Result<IReadOnlyList<InferenceWorkMessageReceiptDto>> inbox = await store.ListStatusAsync(work.Id, ct)
            .ConfigureAwait(false);

        if (inbox.IsFailure)
        {
            return Finish([], inbox.Error);
        }

        List<InferenceWorkMessageReceiptDto> changed = [];

        InferenceWorkMessageReceiptDto[] pending = inbox.Value.Where(static message =>
            message.State == InferenceWorkMessageStates.Pending).ToArray();

        if (pending.FirstOrDefault() is { } first)
        {
            Result<StoredSessionInput?> pendingInput = await store.FindAsync(work.Id, first.MessageId, ct).ConfigureAwait(false);

            if (pendingInput.IsFailure) return Finish(changed, pendingInput.Error);

            if (pendingInput.Value is not { Payload: { } payload } next)
            {
                return Finish(changed, new Error(ErrorCodes.Grimoire.WriteFailed, "The accepted correction could not be read."));
            }

            Result<PingRequest> request = await preparation.ResolveAsync(original, sessionId, payload, ct).ConfigureAwait(false);

            if (request.IsSuccess)
            {
                Result<CanonicalPingTurn> verified = await CanonicalPingResolution.ResolveTurnAsync(request.Value, context, ct)
                    .ConfigureAwait(false);

                if (verified.IsFailure)
                {
                    request = verified.Error;
                }
                else if (verified.Value.Campaign != (campaign ?? CanonicalCampaignContext.GlobalOnly)
                    || verified.Value.Request.SessionId != sessionId
                    || !string.Equals(verified.Value.Request.WorkingDirectory, original.WorkingDirectory, StringComparison.Ordinal))
                {
                    request = new Error(ErrorCodes.Covenant.CampaignBindingConflict,
                        "The work's Session or workspace authority changed before the correction could run.");
                }
                else
                {
                    work.SelectPendingInput(pending.Length > 1);

                    return new(next, verified.Value.Request, changed);
                }
            }

            // Stop can close admission before its linked cancellation reaches this selection.
            work.StopToken.ThrowIfCancellationRequested();

            Result<InferenceWorkMessageReceiptDto> failed = await store.FailPendingAsync(target, next.Receipt.MessageId, ct).ConfigureAwait(false);

            if (failed.IsFailure) return Finish(changed, failed.Error);

            changed.Add(failed.Value);

            // Later instructions may depend on this one. Hold them for the operator.
            Result<IReadOnlyList<InferenceWorkMessageReceiptDto>> remaining = await HoldPendingAsync().ConfigureAwait(false);

            if (remaining.IsSuccess) changed.AddRange(remaining.Value);

            return Finish(changed, request.Error);
        }

        Result<bool> closed = await store.TryCloseAsync(work.Id, ct).ConfigureAwait(false);

        return closed.IsFailure ? Finish(changed, closed.Error)
            : closed.Value ? Finish(changed)
            : Finish(changed, new Error(ErrorCodes.Grimoire.WriteFailed, "The correction inbox changed while closing the work."));
    }

    private sealed record Selection(StoredSessionInput? Next, PingRequest? Request,
        IReadOnlyList<InferenceWorkMessageReceiptDto> Changed, Error? Error = null);

    private sealed class ScopedFrames : IAsyncDisposable
    {
        private readonly InferenceWorkAttempt _attempt;

        private readonly IAsyncEnumerator<IntelligenceEvent> _inner;

        internal ScopedFrames(HttpContext context, IArcanumIntelligenceProvider intelligence, PingRequest request,
            CanonicalCampaignContext? campaign, InferenceAuditContext? audit, InferenceWorkAttempt attempt)
        {
            _attempt = attempt;

            using IDisposable active = attempt.Enter();

            using IDisposable? identity = EnterIdentity();

            _inner = intelligence.StreamPromptAsync(request,
                ArcanumInvocationContexts.ForTurn(context, request, campaign), attempt.Token, audit)
                .GetAsyncEnumerator(attempt.Token);
        }

        internal IntelligenceEvent Current => _inner.Current;

        internal async ValueTask<bool> MoveNextAsync()
        {
            using IDisposable active = _attempt.Enter();

            using IDisposable? identity = EnterIdentity();

            try
            {
                return await _inner.MoveNextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_attempt.WasSteered)
            {
                return false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            using IDisposable active = _attempt.Enter();

            using IDisposable? identity = EnterIdentity();

            await _inner.DisposeAsync().ConfigureAwait(false);
        }

        private IDisposable? EnterIdentity() => _attempt.Input is null
            ? null : TurnIdempotencyAmbient.UseSteeringAttempt(_attempt.Id, _attempt.Input.Receipt.MessageId);
    }
}
