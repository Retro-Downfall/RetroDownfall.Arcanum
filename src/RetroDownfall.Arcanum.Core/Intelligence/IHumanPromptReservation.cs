namespace RetroDownfall.Arcanum.Core.Intelligence;

/// <summary>
/// Host-owned handle for one admitted human-prompt waiter slot. Disposal or exact Stop of the
/// owning inference work releases capacity exactly once.
/// </summary>
public interface IHumanPromptReservation : IAsyncDisposable
{
    /// <summary>Host-generated correlation id for this reservation.</summary>
    string PromptId { get; }

    /// <summary>
    /// Waits for <see cref="IHumanPromptRegistry.TrySubmitResponse"/>, caller cancellation, or exact
    /// Stop. The owner must <see cref="IAsyncDisposable.DisposeAsync"/> even if the wait is cancelled.
    /// </summary>
    Task<string> WaitAsync(CancellationToken cancellationToken);
}
