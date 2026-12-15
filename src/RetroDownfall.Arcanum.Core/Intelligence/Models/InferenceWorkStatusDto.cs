using System.Text.Json.Serialization;

namespace RetroDownfall.Arcanum.Core.Intelligence.Models;

public sealed record InferenceWorkStatusDto(
    Guid WorkId,
    Guid? SessionId,
    DateTimeOffset StartedAt,
    string State,
    Guid? SubmissionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StopDetail = null);
