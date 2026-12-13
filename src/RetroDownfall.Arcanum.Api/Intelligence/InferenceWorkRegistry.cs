using Microsoft.Extensions.Logging;
using RetroDownfall.Arcanum.Core.Intelligence.Models;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>Tracks and controls the exact native inference requests owned by this host.</summary>
internal sealed class InferenceWorkRegistry(TimeProvider clock, ILogger<InferenceWorkRegistry> logger)
{
    private readonly ILogger<InferenceWorkRegistry> _logger = logger;

    private const int RecentSettledCount = 128;

    private readonly Lock _gate = new();

    private readonly Dictionary<Guid, Work> _work = new();

    private readonly Queue<Guid> _settled = new();

    internal Work Begin()
    {
        lock (_gate)
        {
            Guid id = Guid.NewGuid();

            Work work = new(this, new InferenceWorkStatusDto(id, null, clock.GetUtcNow(), "preparing"));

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

    internal sealed class Work(InferenceWorkRegistry owner, InferenceWorkStatusDto status)
    {
        private string _terminalState = "interrupted";

        internal InferenceWorkStatusDto Status { get; set; } = status;

        internal bool IsSettled { get; private set; }

        internal CancellationTokenSource Cancellation { get; } = new();

        internal Task? StopCallbacks { get; set; }

        internal Guid Id => Status.WorkId;

        internal CancellationToken StopToken => Cancellation.Token;

        internal void MarkRunning(Guid? sessionId)
        {
            lock (owner._gate)
            {
                if (Status.State == "preparing")
                {
                    Status = Status with { SessionId = sessionId, State = "running" };
                }
            }
        }

        internal void BindSession(Guid sessionId)
        {
            lock (owner._gate)
            {
                Status = Status with { SessionId = sessionId };
            }
        }

        internal void SealOutcome(string terminalState)
        {
            lock (owner._gate)
            {
                if (Status.State is "preparing" or "running")
                {
                    _terminalState = terminalState;

                    Status = Status with { State = "settling" };
                }
            }
        }

        internal async Task SettleAsync()
        {
            Task? callbacks;

            lock (owner._gate)
            {
                if (Status.State == "stopRequested")
                {
                    _terminalState = "stopped";
                }
                else
                {
                    Status = Status with { State = "settling" };
                }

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

            lock (owner._gate)
            {
                IsSettled = true;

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
