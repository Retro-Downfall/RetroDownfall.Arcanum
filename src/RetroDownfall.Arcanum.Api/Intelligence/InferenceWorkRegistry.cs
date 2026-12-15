using Microsoft.Extensions.Logging;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Storage;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>Tracks and controls the exact native inference requests owned by this host.</summary>
internal sealed class InferenceWorkRegistry(TimeProvider clock, ILogger<InferenceWorkRegistry> logger)
{
    private readonly ILogger<InferenceWorkRegistry> _logger = logger;

    private const int RecentSettledCount = 128;

    private readonly Lock _gate = new();

    private readonly Dictionary<Guid, Work> _work = new();

    private readonly Queue<Guid> _settled = new();

    internal Work Begin(PingRequest request, bool supportsMessages = true, Guid? submissionId = null)
    {
        lock (_gate)
        {
            Guid id = Guid.NewGuid();

            Work work = new(this, new InferenceWorkStatusDto(id, null, clock.GetUtcNow(), "preparing", submissionId), request, supportsMessages);

            _work.Add(id, work);

            return work;
        }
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

            if (work.Status.State is "preparing" or "running")
            {
                work.Status = work.Status with { State = "stopRequested" };

                work.StopCallbacks = work.Cancellation.CancelAsync();
            }

            return work.Status;
        }
    }

    internal sealed class Work(InferenceWorkRegistry owner, InferenceWorkStatusDto status, PingRequest request, bool supportsMessages)
    {
        private string _terminalState = "interrupted";

        private readonly SemaphoreSlim _messageOrder = new(1);

        private InferenceWorkAttempt? _attempt;

        private IDisposable? _sessionLease;

        private Guid? _leasedSession;

        private bool _waiting;

        private bool _admissionClosed;

        private bool _hadInput;

        private bool _toolCleanupUnconfirmed;

        internal PingRequest Request { get; private set; } = request;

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
            lock (owner._gate) _waiting = hasMore;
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

        internal async Task SettleAsync(bool settlementConfirmed = true)
        {
            Task? callbacks;

            lock (owner._gate)
            {
                if (Status.State == "stopRequested")
                {
                    _terminalState = _toolCleanupUnconfirmed ? "interrupted" : "stopped";
                }
                else
                {
                    Status = Status with { State = "settling" };
                }

                if (!settlementConfirmed) _terminalState = "interrupted";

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

                StopCallbacks = null;

                Status = Status with { State = _terminalState };

                owner._settled.Enqueue(Id);

                if (owner._settled.Count > RecentSettledCount)
                {
                    owner._work.Remove(owner._settled.Dequeue());
                }
            }
        }
    }
}
