using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Core.Storage;

/// <summary>The submitted content and exact protected Session attachment versions accepted for delivery.</summary>
public sealed record SessionInputPayload(PingRequest Input, IReadOnlyList<FrozenSessionInputAttachment> Attachments);

public sealed record FrozenSessionInputAttachment(Guid SessionId, Guid AttachmentId, int Version, string ContentSha256)
{
    public bool Matches(SessionAttachmentRecord? record) =>
        record is { State: SessionAttachmentState.Bound }
        && record.Id == AttachmentId
        && record.SessionId == SessionId
        && record.Version == Version
        && string.Equals(record.ContentSha256, ContentSha256, StringComparison.Ordinal);
}
