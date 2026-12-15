using System.Collections.Concurrent;
using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>
/// In-process registry: MCP <c>ask_human</c> and standard MCP elicitation await
/// <see cref="TrySubmitResponse"/> (HTTP or CLI) without blocking threads.
/// A reservation holds its admission slot until disposal or exact Stop of its owning work.
/// </summary>
public sealed class HumanPromptRegistry : IHumanPromptRegistry
{

    /// <summary>
    /// Active waiter capacity. Additional reservations wait cancellably for a slot.
    /// </summary>
    public const int MaxConcurrentWaiters = 64;

    private readonly SemaphoreSlim _admission = new(MaxConcurrentWaiters, MaxConcurrentWaiters);

    private readonly ConcurrentDictionary<string, PromptWaiter> _waiters =
        new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<IHumanPromptReservation> CreateReservationAsync(
        CancellationToken cancellationToken)
    {
        return CreateReservationCoreAsync(
            Guid.NewGuid().ToString("N"),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<string> AwaitReservedAsync(
        string promptId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(promptId);

        if (!_waiters.TryGetValue(promptId, out PromptWaiter? waiter))
        {
            InferenceWorkAttempt.ThrowIfDispatchCancelled(cancellationToken);

            throw new InvalidOperationException(
                $"No human prompt reservation exists for promptId '{promptId}'.");
        }

        return AwaitExistingAsync(promptId, waiter, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<string> WaitForResponseAsync(string promptId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(promptId);

        IHumanPromptReservation reservation = await CreateReservationCoreAsync(
                promptId,
                cancellationToken)
            .ConfigureAwait(false);

        await using (reservation.ConfigureAwait(false))
        {
            return await reservation.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public bool TrySubmitResponse(string promptId, string response)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(promptId);

        if (!_waiters.TryGetValue(promptId, out PromptWaiter? waiter))
        {
            return false;
        }

        // Submitting completes the waiter without releasing its admission slot.
        return waiter.TrySubmit(response);
    }

    /// <summary>Current waiter count for assertions in the test suite.</summary>
    internal int WaiterCountForTesting => _waiters.Count;

    /// <summary>Remaining admission slots for assertions in the test suite.</summary>
    internal int AvailableSlotsForTesting => _admission.CurrentCount;

    private async Task<IHumanPromptReservation> CreateReservationCoreAsync(
        string promptId,
        CancellationToken cancellationToken)
    {
        InferenceWorkAttempt.ThrowIfDispatchCancelled(cancellationToken);

        InferenceWorkRegistry.Work? work = InferenceWorkAttempt.Current?.Work;

        CancellationToken stop = InferenceWorkAttempt.OperatorStopToken;

        using CancellationTokenSource? admissionCancellation = stop.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop)
            : null;

        await _admission.WaitAsync(admissionCancellation?.Token ?? cancellationToken).ConfigureAwait(false);

        try
        {
            InferenceWorkAttempt.ThrowIfDispatchCancelled(cancellationToken);

            IHumanPromptReservation Install()
            {
                PromptWaiter waiter = new(work);

                if (!_waiters.TryAdd(promptId, waiter))
                {
                    throw new InvalidOperationException(
                        $"A human prompt is already registered for promptId '{promptId}'. Use a new UUID for each ask_human call.");
                }

                return new Reservation(this, promptId, waiter, stop);
            }

            // Publish the reservation and its cleanup callback together before Stop can be accepted.
            IHumanPromptReservation? reservation = work is null
                ? Install()
                : work.AdmitHumanPromptAction<IHumanPromptReservation?>(Install, refused: null);

            return reservation ?? throw new OperationCanceledException("The prompt's inference work has closed.", stop);
        }
        catch
        {
            _admission.Release();

            throw;
        }
    }

    private async Task<string> AwaitExistingAsync(
        string promptId,
        PromptWaiter waiter,
        CancellationToken cancellationToken)
    {
        using (cancellationToken.Register(
                   () =>
                   {
                       if (!_waiters.TryGetValue(promptId, out PromptWaiter? current)
                           || !ReferenceEquals(current, waiter))
                       {
                           return;
                       }

                       _ = waiter.Completion.TrySetCanceled(cancellationToken);
                   }))
        {
            return await waiter.Completion.Task.ConfigureAwait(false);
        }
    }

    private void ReleaseReservation(string promptId, PromptWaiter waiter)
    {
        if (_waiters.TryRemove(new KeyValuePair<string, PromptWaiter>(promptId, waiter)))
        {
            _ = waiter.Completion.TrySetCanceled(CancellationToken.None);

            _admission.Release();
        }
    }

    private sealed class PromptWaiter(InferenceWorkRegistry.Work? work)
    {
        internal TaskCompletionSource<string> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool TrySubmit(string response) => work is null
            ? Completion.TrySetResult(response)
            : work.AdmitHumanPromptAction(() => Completion.TrySetResult(response), refused: false);
    }

    private sealed class Reservation : IHumanPromptReservation
    {
        private readonly HumanPromptRegistry _registry;

        private readonly PromptWaiter _waiter;

        private readonly Lock _releaseGate = new();

        private readonly CancellationTokenRegistration _stopRegistration;

        public Reservation(
            HumanPromptRegistry registry,
            string promptId,
            PromptWaiter waiter,
            CancellationToken stop)
        {
            _registry = registry;
            PromptId = promptId;
            _waiter = waiter;

            _stopRegistration = stop.UnsafeRegister(static state => ((Reservation)state!).Release(), this);
        }

        public string PromptId { get; }

        public Task<string> WaitAsync(CancellationToken cancellationToken)
        {
            return _registry.AwaitExistingAsync(PromptId, _waiter, cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            Release();

            return _stopRegistration.DisposeAsync();
        }

        private void Release()
        {
            // If owner disposal races Stop, its release must finish before the Stop callback returns.
            lock (_releaseGate) _registry.ReleaseReservation(PromptId, _waiter);
        }
    }

}
