using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Core.Intelligence.Models;

public sealed record InferenceWorkMessageRequest(Guid MessageId, PingRequest Input);

public sealed record InferenceWorkMessageReceiptDto(
    Guid WorkId,
    Guid MessageId,
    long Order,
    string State,
    Guid? SessionId = null,
    Guid? UserEntryId = null,
    Guid? AttemptId = null);

public static class InferenceWorkMessageStates
{
    public const string Pending = "pending";

    public const string Consumed = "consumed";

    public const string Held = "held";

    public const string Interrupted = "interrupted";

    public const string Failed = "failed";
}
