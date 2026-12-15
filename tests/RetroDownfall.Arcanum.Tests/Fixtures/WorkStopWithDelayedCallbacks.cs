using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Tests.Fixtures;

/// <summary>Holds propagation into the attempt after the host has accepted Stop.</summary>
internal sealed class WorkStopWithDelayedCallbacks : IAsyncDisposable
{
    private readonly InferenceWorkRegistry _registry = new(TimeProvider.System, NullLogger<InferenceWorkRegistry>.Instance);

    private readonly CancellationTokenSource _linked;

    private readonly CancellationTokenRegistration _callback;

    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public WorkStopWithDelayedCallbacks()
    {
        Work = _registry.Begin(new PingRequest("hold cancellation propagation"));

        _linked = CancellationTokenSource.CreateLinkedTokenSource(Work.StopToken);

        Attempt = Work.BeginAttempt(null, _linked.Token);

        // Cancellation callbacks run in reverse registration order, so the linked token waits.
        _callback = Work.StopToken.Register(() =>
        {
            _entered.TrySetResult();

            _release.Task.GetAwaiter().GetResult();
        });
    }

    public InferenceWorkRegistry.Work Work { get; }

    public InferenceWorkAttempt Attempt { get; }

    public async Task StopAsync()
    {
        Assert.Equal("stopRequested", _registry.Stop(Work.Id)!.State);

        await _entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(Work.StopToken.IsCancellationRequested);

        Assert.False(Attempt.Token.IsCancellationRequested);
    }

    public async Task ReleaseCallbacksAsync()
    {
        _release.TrySetResult();

        if (Work.StopCallbacks is { } callbacks) await callbacks;
    }

    public async ValueTask DisposeAsync()
    {
        await ReleaseCallbacksAsync();

        await _callback.DisposeAsync();

        await Attempt.DisposeAsync();

        _linked.Dispose();

        await Work.SettleAsync();
    }
}
