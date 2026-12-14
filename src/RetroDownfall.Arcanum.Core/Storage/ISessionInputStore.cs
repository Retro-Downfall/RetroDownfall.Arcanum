using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;

namespace RetroDownfall.Arcanum.Core.Storage;

public sealed record SessionInputTarget(Guid WorkId, Guid? SessionId);

/// <summary>One ordered message being committed with a successor turn's first user Entry.</summary>
public sealed record SessionInputConsumption(Guid WorkId, Guid MessageId, Guid AttemptId);

/// <summary>Retained content is available until the exact message becomes a transcript Entry.</summary>
public sealed record StoredSessionInput(InferenceWorkMessageReceiptDto Receipt, SessionInputPayload? Payload);

public interface ISessionInputStore
{
    Task<Result<InferenceWorkMessageReceiptDto>> AcceptAsync(
        SessionInputTarget target, Guid messageId, CovenantDigest submittedDigest, SessionInputPayload payload, CancellationToken cancellationToken);

    Task<Result> BindAsync(SessionInputTarget target, CancellationToken cancellationToken);

    Task<Result<InferenceWorkMessageReceiptDto?>> ReplayAsync(
        Guid workId, Guid messageId, CovenantDigest submittedDigest, CancellationToken cancellationToken);

    Task<Result<StoredSessionInput?>> FindAsync(Guid workId, Guid messageId, CancellationToken cancellationToken);

    Task<Result<IReadOnlyList<StoredSessionInput>>> ListAsync(Guid workId, CancellationToken cancellationToken);

    Task<Result<InferenceWorkMessageReceiptDto?>> ReadStatusAsync(Guid workId, Guid messageId, CancellationToken cancellationToken);

    Task<Result<IReadOnlyList<InferenceWorkMessageReceiptDto>>> ListStatusAsync(Guid workId, CancellationToken cancellationToken);

    Task<Result<IReadOnlyList<InferenceWorkMessageReceiptDto>>> HoldPendingAsync(Guid workId, CancellationToken cancellationToken);

    Task<Result<IReadOnlyList<InferenceWorkMessageReceiptDto>>> InterruptPendingAsync(Guid workId, CancellationToken cancellationToken);

    Task<Result<InferenceWorkMessageReceiptDto>> FailPendingAsync(SessionInputTarget target, Guid messageId, CancellationToken cancellationToken);

    Task<Result<bool>> TryCloseAsync(Guid workId, CancellationToken cancellationToken);
}
