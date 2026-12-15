using System.Threading.Channels;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace RetroDownfall.Arcanum.Infrastructure.Mcp;

/// <summary>Associates an exact tool invocation with external SDK transport admission and completion.</summary>
internal static class McpToolDispatchObserver
{
    private static readonly AsyncLocal<Observation?> Current = new();

    internal static IDisposable Enter(CancellationToken operatorStopToken, Action begin, Action<bool> finish)
    {
        Observation? previous = Current.Value;

        Current.Value = new Observation(operatorStopToken, begin, finish);

        return new Restore(previous);
    }

    internal sealed record Observation(CancellationToken OperatorStopToken, Action Begin, Action<bool> Finish);

    private sealed class Restore(Observation? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }

    // Preserve the external transport's lifecycle and only observe dispatch of the calling
    // SDK tools/call. Cancellation notifications and other connection traffic are unaffected.
    internal sealed class Transport(IClientTransport inner) : IClientTransport, IAsyncDisposable
    {
        private readonly AsyncLocal<Call?> _current = new();

        public string Name => inner.Name;

        public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default) =>
            new Session(await inner.ConnectAsync(cancellationToken).ConfigureAwait(false), this);

        public ValueTask DisposeAsync() => inner is IAsyncDisposable owned ? owned.DisposeAsync() : ValueTask.CompletedTask;

        internal Call? ObserveCall()
        {
            if (Current.Value is not { } observation) return null;

            Call call = new(this, _current.Value, observation);

            _current.Value = call;

            return call;
        }

        internal sealed class Call(Transport owner, Call? previous, Observation observation) : IDisposable
        {
            private readonly Lock _gate = new();

            private bool _admitted;

            private bool _finished;

            internal void EnterTransport(CancellationToken cancellationToken)
            {
                lock (_gate)
                {
                    observation.OperatorStopToken.ThrowIfCancellationRequested();

                    cancellationToken.ThrowIfCancellationRequested();

                    if (_finished) throw new OperationCanceledException(cancellationToken);

                    if (_admitted) return;

                    observation.Begin();

                    _admitted = true;
                }
            }

            internal void Finish(bool confirmed)
            {
                lock (_gate)
                {
                    if (_finished) return;

                    _finished = true;

                    if (_admitted) observation.Finish(confirmed);
                }
            }

            public void Dispose()
            {
                owner._current.Value = previous;

                Finish(confirmed: false);
            }
        }

        private sealed class Session(ITransport inner, Transport owner) : ITransport
        {
            public string? SessionId => inner.SessionId;

            public ChannelReader<JsonRpcMessage> MessageReader => inner.MessageReader;

            public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
            {
                if (message is JsonRpcRequest { Method: "tools/call" }) owner._current.Value?.EnterTransport(cancellationToken);

                return inner.SendMessageAsync(message, cancellationToken);
            }

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
