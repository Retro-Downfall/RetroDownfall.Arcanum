using System.ClientModel.Primitives;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Core.Configuration;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>Last synchronous validation before the SDK enters its transport; never waits for admission.</summary>
internal sealed class ProviderWorkDispatchPolicy(ProviderWorkClientIdentity identity, IOptionsMonitor<ArcanumSettings>? settings) : PipelinePolicy
{
    private readonly AsyncLocal<Scope?> _current = new();

    internal MetamagicSelector.Admission? Selector { get; set; }

    // The lease may already be disposed by the time the host reserves or consumes the choice.
    // Only the captured route and current settings are needed, never the live chat client.
    internal bool SelectorCurrent()
    {
        try
        {
            var current = settings?.CurrentValue;

            return identity.IsCurrent(current) && Selector?.Current(current) == true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal Scope CreateCall() => new(this, null);

    internal Scope Enter()
    {
        Scope scope = new(this, _current.Value);

        _current.Value = scope;

        return scope;
    }

    internal IDisposable Enter(Scope scope)
    {
        Scope? previous = _current.Value;

        _current.Value = scope;

        return new Restore(this, previous);
    }

    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        Validate(message);

        ProcessNext(message, pipeline, currentIndex);
    }

    public override ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        Validate(message);

        return ProcessNextAsync(message, pipeline, currentIndex);
    }

    private void Validate(PipelineMessage message)
    {
        message.CancellationToken.ThrowIfCancellationRequested();

        var current = settings?.CurrentValue;

        if (!identity.IsCurrent(current) || Selector?.Admit(message, current) == false)
        {
            throw _current.Value?.Refuse() ?? new RouteRefusal();
        }

        // Once the next transport stage has been entered, a later refusal cannot establish no-send.
        _current.Value?.EnterTransport();

        Selector?.Sent();
    }

    private sealed class RouteRefusal() : Exception("The configured provider route changed before transport.");

    internal sealed class Scope(ProviderWorkDispatchPolicy owner, Scope? previous) : IDisposable
    {
        private readonly InferenceWorkRegistry.Work? _work = InferenceWorkAttempt.Current?.Work;

        private readonly CancellationToken _operatorStopToken = InferenceWorkAttempt.OperatorStopToken;

        private Exception? _refusal;

        private bool _transportEntered;

        private bool _remoteDispatchOpen;

        internal Exception Refuse() => _refusal = new RouteRefusal();

        internal void EnterTransport()
        {
            _operatorStopToken.ThrowIfCancellationRequested();

            if (_transportEntered) return;

            _work?.BeginRemoteDispatch();

            _remoteDispatchOpen = _work is not null;

            _transportEntered = true;
        }

        internal void FinishRemoteDispatch(bool confirmed)
        {
            if (!_remoteDispatchOpen) return;

            _remoteDispatchOpen = false;

            _work!.FinishRemoteDispatch(confirmed);
        }

        internal bool IsNoSend(Exception exception) => !_transportEntered && ReferenceEquals(_refusal, exception);

        public void Dispose()
        {
            owner._current.Value = previous;

            FinishRemoteDispatch(confirmed: false);
        }
    }

    private sealed class Restore(ProviderWorkDispatchPolicy owner, Scope? previous) : IDisposable
    {
        public void Dispose() => owner._current.Value = previous;
    }
}
