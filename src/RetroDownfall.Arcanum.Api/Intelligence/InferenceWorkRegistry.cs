using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Storage;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>Tracks and controls the exact native inference requests owned by this host.</summary>
internal sealed class InferenceWorkRegistry(TimeProvider clock, ILogger<InferenceWorkRegistry> logger, IConfiguration? configuration = null)
{
    private readonly ILogger<InferenceWorkRegistry> _logger = logger;

    private readonly bool _observeTools = MetamagicSelection.ObserveOrdinaryTools(configuration);

    private const int RecentSettledCount = 128;

    private readonly Lock _gate = new();

    private readonly Dictionary<Guid, Work> _work = new();

    private readonly Queue<Guid> _settled = new();

    internal Work Begin(PingRequest request, bool supportsMessages = true, Guid? submissionId = null,
        MetamagicSelection? pinned = null)
    {
        MetamagicSelection? selected = pinned ?? MetamagicSelection.Capture(configuration, request);

        if (selected is null)
            _logger.LogInformation("Metamagic decision {Outcome}", MetamagicDisposition.NoSelectedRevision);

        selected = Applicable(selected, request);

        lock (_gate)
        {
            Guid id = Guid.NewGuid();

            Work work = new(this, new InferenceWorkStatusDto(id, null, clock.GetUtcNow(), "preparing", submissionId), request, supportsMessages, selected);

            _work.Add(id, work);

            return work;
        }
    }

    private MetamagicSelection? Applicable(MetamagicSelection? selected, PingRequest request)
    {
        if (selected?.Harness is { Manifest: not null } candidate)
        {
            long start = Stopwatch.GetTimestamp();

            bool applies = candidate.AppliesTo(request.Prompt, request.ParallelToolCalls != false);

            _logger.LogInformation("Metamagic applicability {Revision} {Outcome} {Microseconds}",
                candidate.Digest, applies ? "applied" : "ordinary", (long)Stopwatch.GetElapsedTime(start).TotalMicroseconds);

            if (!applies)
            {
                _logger.LogInformation("Metamagic decision {Outcome}", MetamagicDisposition.UnsupportedRequest);

                return null;
            }
        }

        return selected;
    }

    internal InferenceWorkStatusDto[] ListActive()
    {
        lock (_gate)
        {
            return _work.Values.Where(work => !work.IsSettled)
                .Select(work => work.Status)
                .OrderBy(status => status.StartedAt)
                .ThenBy(status => status.WorkId)
                .ToArray();
        }
    }

    internal InferenceWorkStatusDto? Get(Guid id)
    {
        lock (_gate)
        {
            return _work.GetValueOrDefault(id)?.Status;
        }
    }

    internal Work? Find(Guid id)
    {
        lock (_gate)
        {
            return _work.GetValueOrDefault(id);
        }
    }

    internal InferenceWorkStatusDto? Stop(Guid id)
    {
        lock (_gate)
        {
            if (!_work.TryGetValue(id, out Work? work))
            {
                return null;
            }

            if (work.Status.State is ("preparing" or "running") && !work.TryCompleteSavedReplyUnderLock())
            {
                work.Status = work.Status with { State = "stopRequested" };

                work.StopCallbacks = work.Cancellation.CancelAsync();
            }

            return work.Status;
        }
    }

    internal sealed class Work(InferenceWorkRegistry owner, InferenceWorkStatusDto status, PingRequest request,
        bool supportsMessages, MetamagicSelection? metamagic)
    {
        internal bool ObserveOrdinaryTools => owner._observeTools;

        internal MetamagicSelection? Metamagic { get; private set; } = metamagic;

        // A correction can narrow the original admission. It cannot enable a policy on ordinary work.
        internal MetamagicSelection? ForAttempt(PingRequest current) =>
            Metamagic?.Harness.Manifest is null || (current.Prompt == InitialPrompt && current.ParallelToolCalls == Request.ParallelToolCalls)
                ? Metamagic : owner.Applicable(Metamagic, current);

        private string _terminalState = "interrupted";

        private readonly SemaphoreSlim _messageOrder = new(1);

        private InferenceWorkAttempt? _attempt;

        private IDisposable? _sessionLease;

        private Guid? _leasedSession;

        private bool _waiting;

        private bool _admissionClosed;

        private bool _hadInput;

        private bool _toolCleanupUnconfirmed;

        private bool _replySaved;

        private bool _currentReplySaved;

        private bool _correctionHeld;

        private int _activeRemoteDispatches;

        private bool _remoteStopUnconfirmed;

        internal PingRequest Request { get; private set; } = request;

        private string InitialPrompt { get; set; } = metamagic?.Harness.Manifest is null ? string.Empty : request.Prompt;

        internal Guid? SessionId
        {
            get
            {
                lock (owner._gate) return Status.SessionId;
            }
        }

        internal bool HadInput
        {
            get
            {
                lock (owner._gate) return _hadInput;
            }
        }

        // Read and set while holding the message-order lease.
        internal bool InboxSettlementConfirmed { get; set; }

        internal bool SupportsMessages { get; } = supportsMessages;

        internal bool CanAcceptInput
        {
            get
            {
                lock (owner._gate)
                {
                    return SupportsMessages && !_admissionClosed && Status.State is ("preparing" or "running")
                        && !Request.ForwardClientTools && !InferenceContextBuilder.HasStatelessMessages(Request);
                }
            }
        }

        internal async ValueTask<IDisposable> EnterMessageOrderAsync(CancellationToken cancellationToken)
        {
            await _messageOrder.WaitAsync(cancellationToken).ConfigureAwait(false);

            return new MessageLease(_messageOrder);
        }

        internal void CloseInputAdmission(string? terminalState = null)
        {
            lock (owner._gate)
            {
                _admissionClosed = true;

                if (terminalState is not null) SealOutcomeUnderLock(terminalState);
            }
        }

        internal void NotePendingInput()
        {
            lock (owner._gate)
            {
                _hadInput = true;

                _waiting = true;

                if (Status.State is "preparing" or "running") _attempt?.RequestSteering();
            }
        }

        internal T AdmitHumanPromptAction<T>(Func<T> action, T refused)
        {
            lock (owner._gate)
            {
                return Status.State is "preparing" or "running" ? action() : refused;
            }
        }

        internal void SelectPendingInput(bool hasMore)
        {
            lock (owner._gate)
            {
                _waiting = hasMore;

                // The selected correction is still work to do even when the inbox has no other items.
                _currentReplySaved = false;
            }
        }

        internal InferenceWorkAttempt BeginAttempt(StoredSessionInput? input, CancellationToken cancellationToken)
        {
            lock (owner._gate)
            {
                StopToken.ThrowIfCancellationRequested();

                cancellationToken.ThrowIfCancellationRequested();

                InferenceWorkAttempt attempt = new(this, input, cancellationToken);

                _attempt = attempt;

                if (_waiting) attempt.RequestSteering();

                return attempt;
            }
        }

        // The in-process MCP worker can outlive the request that first opened its transport.
        // Use the registered owner under the same lock as replacement, steering and stop.
        internal bool OwnsToolEffect(InferenceWorkAttempt attempt)
        {
            lock (owner._gate)
                return ReferenceEquals(_attempt, attempt) && Status.State == "running" && attempt.HasLiveToolEffect;
        }

        internal void EndAttempt(InferenceWorkAttempt attempt)
        {
            lock (owner._gate)
            {
                if (ReferenceEquals(_attempt, attempt)) _attempt = null;
            }
        }

        internal bool TryHoldSession(SessionTurnConcurrencyGate sessionGate, Guid sessionId, out IDisposable? borrowed)
        {
            lock (owner._gate)
            {
                borrowed = null;

                if (_leasedSession is { } existing)
                {
                    if (existing != sessionId) return false;
                }
                else
                {
                    if (!sessionGate.TryAcquire(sessionId, out _sessionLease)) return false;

                    _leasedSession = sessionId;

                    Status = Status with { SessionId = sessionId };
                }

                borrowed = BorrowedSessionLease.Instance;

                return true;
            }
        }

        private sealed class MessageLease(SemaphoreSlim semaphore) : IDisposable
        {
            public void Dispose() => semaphore.Release();
        }

        private sealed class BorrowedSessionLease : IDisposable
        {
            internal static readonly BorrowedSessionLease Instance = new();

            public void Dispose() { }
        }

        internal InferenceWorkStatusDto Status { get; set; } = status;

        internal bool IsSettled { get; private set; }

        internal CancellationTokenSource Cancellation { get; } = new();

        internal Task? StopCallbacks { get; set; }

        internal Guid Id => Status.WorkId;

        internal CancellationToken StopToken => Cancellation.Token;

        internal void MarkRunning(PingRequest resolved)
        {
            lock (owner._gate)
            {
                if (Status.State == "preparing")
                {
                    Request = resolved;

                    Status = Status with { SessionId = resolved.SessionId, State = "running" };
                }
            }
        }

        internal void BindSession(Guid sessionId)
        {
            lock (owner._gate)
            {
                if (Status.SessionId is { } bound && bound != sessionId)
                {
                    throw new InvalidOperationException("The inference work cannot change its bound Session.");
                }

                Status = Status with { SessionId = sessionId };
            }
        }

        internal void SealOutcome(string terminalState)
        {
            lock (owner._gate) SealOutcomeUnderLock(terminalState);
        }

        private void SealOutcomeUnderLock(string terminalState)
        {
            if (Status.State is "preparing" or "running")
            {
                _terminalState = terminalState;

                Status = Status with { State = "settling" };
            }
        }

        internal void MarkToolCleanupUnconfirmed()
        {
            lock (owner._gate) _toolCleanupUnconfirmed = true;
        }

        internal void MarkReplySaved()
        {
            lock (owner._gate)
            {
                _replySaved = true;

                _currentReplySaved = true;
            }
        }

        internal bool TryCompleteSavedReplyUnderLock()
        {
            if (!_currentReplySaved || _waiting || _toolCleanupUnconfirmed || IsRemoteStopPending || !_messageOrder.Wait(0))
            {
                return false;
            }

            try
            {
                // An in-flight inbox operation may already have earned durable admission.
                // With the lease held, settlement can close admission without racing that write.
                _admissionClosed = true;

                SealOutcomeUnderLock("completed");

                return true;
            }
            finally
            {
                _messageOrder.Release();
            }
        }

        internal void MarkCorrectionHeld()
        {
            lock (owner._gate) _correctionHeld = true;
        }

        internal void BeginRemoteDispatch()
        {
            lock (owner._gate)
            {
                if (Status.State is not ("preparing" or "running"))
                {
                    throw new OperationCanceledException("The inference work no longer accepts remote dispatch.");
                }

                _activeRemoteDispatches++;
            }
        }

        internal void FinishRemoteDispatch(bool confirmed)
        {
            lock (owner._gate)
            {
                _activeRemoteDispatches--;

                if (!confirmed && Status.State == "stopRequested") _remoteStopUnconfirmed = true;
            }
        }

        private bool IsRemoteStopPending => _remoteStopUnconfirmed || _activeRemoteDispatches != 0;

        private string? StopDetailUnderLock()
        {
            string? saved = _replySaved && _correctionHeld ? "Reply saved; correction held." : null;

            if (!IsRemoteStopPending) return saved;

            const string remote = "Remote termination is unconfirmed.";

            return saved is null ? remote : $"{remote} {saved}";
        }

        internal string? DescribeStop()
        {
            lock (owner._gate)
            {
                string? detail = StopDetailUnderLock();

                if (detail is null) return null;

                string outcome = IsRemoteStopPending ? "Stop pending."
                    : _toolCleanupUnconfirmed ? "Work was interrupted."
                    : "Work stopped.";

                return $"{outcome} {detail}";
            }
        }

        internal async Task SettleAsync(bool settlementConfirmed = true)
        {
            Task? callbacks;

            lock (owner._gate)
            {
                if (Status.State != "stopRequested") Status = Status with { State = "settling" };

                callbacks = StopCallbacks;
            }

            if (callbacks is not null)
            {
                try
                {
                    await callbacks.ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    // The operator's cancellation token has already been signalled.
                    owner._logger.LogWarning("Inference work {WorkId} reported a cancellation callback failure ({ExceptionType}).",
                        Id, exception.GetType().Name);
                }
            }

            Cancellation.Dispose();

            _sessionLease?.Dispose();

            lock (owner._gate)
            {
                IsSettled = true;

                Request = new PingRequest(string.Empty);

                Metamagic = null;

                InitialPrompt = string.Empty;

                StopCallbacks = null;

                bool stopped = Status.State == "stopRequested";

                string terminal = stopped && IsRemoteStopPending ? "pending"
                    : !settlementConfirmed || (stopped && _toolCleanupUnconfirmed) ? "interrupted"
                    : stopped ? "stopped"
                    : _terminalState;

                Status = Status with { State = terminal, StopDetail = stopped ? StopDetailUnderLock() : null };

                owner._settled.Enqueue(Id);

                if (owner._settled.Count > RecentSettledCount)
                {
                    owner._work.Remove(owner._settled.Dequeue());
                }
            }
        }
    }
}
