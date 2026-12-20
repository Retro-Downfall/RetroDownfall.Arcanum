using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Storage;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>Owns the interruption signal for one attempt of a native streaming work item.</summary>
internal sealed class InferenceWorkAttempt : IAsyncDisposable
{
    private static readonly AsyncLocal<InferenceWorkAttempt?> Ambient = new();

    private readonly CancellationToken _operatorStopToken;

    private readonly CancellationTokenSource _execution;

    private readonly CancellationTokenSource _promptRetirement = new();

    private readonly Lock _gate = new();

    private readonly bool _hasExplicitContext;

    private bool _providerObserved;

    private bool _ready;

    private bool _steer;

    private bool _toolActive;

    private bool _safe = true;

    private bool _closed;

    private int _inputCommitted;

    private Task? _cancellation;

    private Task? _retirement;

    internal InferenceWorkAttempt(InferenceWorkRegistry.Work work, StoredSessionInput? input, CancellationToken cancellationToken)
    {
        Work = work;

        _operatorStopToken = work.StopToken;

        Input = input;

        _hasExplicitContext = input?.Payload?.Input is
        {
            AttachedFiles.Count: > 0,
        } or { ScryingFoci.Count: > 0 } or { AttachmentReferences.Count: > 0 }
          or { ContextSnapshot: not null } or { ChronosyncDelta: not null } or { DataStreams.Count: > 0 };

        _execution = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    internal static InferenceWorkAttempt? Current => Ambient.Value;

    internal static CancellationToken OperatorStopToken => Current?._operatorStopToken ?? CancellationToken.None;

    internal static bool IsCancellationRequested(CancellationToken token) =>
        token.IsCancellationRequested || OperatorStopToken.IsCancellationRequested;

    internal static void ThrowIfDispatchCancelled(CancellationToken token)
    {
        // The work token is signalled when Stop is accepted. Its linked callbacks can run later.
        OperatorStopToken.ThrowIfCancellationRequested();

        token.ThrowIfCancellationRequested();
    }

    internal InferenceWorkRegistry.Work Work { get; }

    internal StoredSessionInput? Input { get; }

    internal Guid Id { get; } = Guid.NewGuid();

    internal CancellationToken Token => _execution.Token;

    internal CancellationToken PromptRetirementToken => _promptRetirement.Token;

    internal bool InputCommitted => Volatile.Read(ref _inputCommitted) == 1;

    internal void MarkInputCommitted() => Volatile.Write(ref _inputCommitted, 1);

    internal bool WasSteered
    {
        get
        {
            lock (_gate) return _cancellation is not null;
        }
    }

    internal bool CanContinue
    {
        get
        {
            lock (_gate) return _safe && !_toolActive;
        }
    }

    internal void Arm()
    {
        lock (_gate)
        {
            _ready = true;

            SignalAtSafeBoundary();
        }
    }

    internal void ObserveProvider()
    {
        lock (_gate)
        {
            if (_providerObserved) return;

            _providerObserved = true;

            SignalAtSafeBoundary();
        }
    }

    internal void RequestSteering()
    {
        lock (_gate)
        {
            _steer = true;

            _retirement ??= _promptRetirement.CancelAsync();

            SignalAtSafeBoundary();
        }
    }

    internal void BlockContinuation()
    {
        lock (_gate) _safe = false;
    }

    internal bool HasLiveToolEffect
    {
        get
        {
            lock (_gate)
                return _toolActive && !_closed && !_steer && !_operatorStopToken.IsCancellationRequested
                    && !_execution.IsCancellationRequested;
        }
    }

    internal ToolEffect BeginToolEffect()
    {
        lock (_gate)
        {
            _operatorStopToken.ThrowIfCancellationRequested();

            Token.ThrowIfCancellationRequested();

            _toolActive = true;

            return new ToolEffect(this);
        }
    }

    private void EndToolEffect(bool settled)
    {
        lock (_gate)
        {
            _toolActive = false;

            _safe &= settled;

            SignalAtSafeBoundary();
        }
    }

    private void SignalAtSafeBoundary()
    {
        // Plain text already in the Session can flow into the next attempt. Explicit input must
        // reach a provider before a later queued message replaces this attempt's context.
        if (_steer && _ready && (!_hasExplicitContext || _providerObserved)
            && _safe && !_toolActive && !_closed && !_execution.IsCancellationRequested)
        {
            _cancellation = _execution.CancelAsync();
        }
    }

    internal IDisposable Enter()
    {
        InferenceWorkAttempt? previous = Ambient.Value;

        Ambient.Value = this;

        return new AmbientLease(previous);
    }

    public async ValueTask DisposeAsync()
    {
        Work.EndAttempt(this);

        Task? cancellation;
        Task? retirement;

        lock (_gate)
        {
            _closed = true;

            cancellation = _cancellation;

            retirement = _retirement;
        }

        if (cancellation is not null) await cancellation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        if (retirement is not null) await retirement.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        _promptRetirement.Dispose();

        _execution.Dispose();
    }

    private sealed class AmbientLease(InferenceWorkAttempt? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }

    internal sealed class ToolEffect(InferenceWorkAttempt owner) : IDisposable
    {
        private bool _settled;

        internal void MarkSettled() => _settled = true;

        public void Dispose() => owner.EndToolEffect(_settled);
    }
}
