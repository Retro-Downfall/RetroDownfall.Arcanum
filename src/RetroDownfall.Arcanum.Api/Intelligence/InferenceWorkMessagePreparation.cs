using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Pattern;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>Freezes authorized user content without opening a Session writer or materializing attachment bytes.</summary>
internal sealed class InferenceWorkMessagePreparation(
    ISessionAttachmentStore attachments,
    IOptionsMonitor<ArcanumSettings> options)
{
    internal static readonly Error UnavailableAttachment = new(
        ErrorCodes.Attachment.InvalidReference,
        "A queued message attachment is unavailable for this session or its accepted version changed.");

    internal async Task<Result<SessionInputPayload>> FreezeAsync(
        PingRequest original, Guid? exactSessionId, PingRequest submitted, CancellationToken cancellationToken)
    {
        Result validation = ValidateIdentityAndShape(original, exactSessionId, submitted);

        if (validation.IsFailure)
        {
            return validation.Error;
        }

        PingRequest input = CopyContent(submitted) with { SessionId = exactSessionId };

        ArcanumSettings settings = options.CurrentValue;

        validation = ValidateContent(Compose(original, input, exactSessionId), settings);

        if (validation.IsFailure)
        {
            return validation.Error;
        }

        Result<IReadOnlyList<FrozenSessionInputAttachment>> references =
            await CaptureReferencesAsync(input, settings, cancellationToken).ConfigureAwait(false);

        return references.IsSuccess
            ? new SessionInputPayload(input, references.Value)
            : references.Error;
    }

    internal async Task<Result<PingRequest>> ResolveAsync(
        PingRequest original, Guid exactSessionId, SessionInputPayload draft, CancellationToken cancellationToken)
    {
        Result validation = ValidateIdentityAndShape(original, exactSessionId, draft.Input);

        if (validation.IsFailure)
        {
            return validation.Error;
        }

        PingRequest request = Compose(original, CopyContent(draft.Input), exactSessionId);

        ArcanumSettings settings = options.CurrentValue;

        validation = ValidateContent(request, settings);

        if (validation.IsFailure)
        {
            return validation.Error;
        }

        Result<IReadOnlyList<FrozenSessionInputAttachment>> references =
            await CaptureReferencesAsync(request, settings, cancellationToken).ConfigureAwait(false);

        if (references.IsFailure)
        {
            return references.Error;
        }

        return references.Value.SequenceEqual(draft.Attachments)
            ? request
            : UnavailableAttachment;
    }

    private static Result ValidateIdentityAndShape(PingRequest original, Guid? exactSessionId, PingRequest submitted)
    {
        if (exactSessionId == Guid.Empty
            || (submitted.SessionId is { } requested && requested != exactSessionId)
            || (exactSessionId is not null && original.SessionId is { } bound && bound != exactSessionId))
        {
            return new Error(ErrorCodes.Validation.InvalidBody, "The queued message must target the work's exact authorized session.");
        }

        PingRequest otherFields = submitted with
        {
            Prompt = string.Empty,
            SessionId = null,
            ContextSnapshot = null,
            ChronosyncDelta = null,
            DataStreams = null,
            AttachedFiles = null,
            ScryingFoci = null,
            AttachmentReferences = null,
        };

        return otherFields == new PingRequest(string.Empty)
            ? Result.Success()
            : new Error(ErrorCodes.Validation.InvalidBody, "A queued message can contain only a prompt, attachments, and user-provided context.");
    }

    private static Result ValidateContent(PingRequest request, ArcanumSettings settings)
    {
        Result preflight = PingRequestPreflightValidator.Validate(request, settings);

        if (preflight.IsFailure)
        {
            return preflight;
        }

        if (string.IsNullOrWhiteSpace(request.Prompt))
        {
            return new Error(ErrorCodes.Validation.InvalidPrompt, "Prompt is required.");
        }

        return request.ContextSnapshot is { } snapshot ? PatternSnapshotValidator.Validate(snapshot) : Result.Success();
    }

    private async Task<Result<IReadOnlyList<FrozenSessionInputAttachment>>> CaptureReferencesAsync(
        PingRequest request, ArcanumSettings settings, CancellationToken cancellationToken)
    {
        if (request.AttachmentReferences is not { Count: > 0 } references)
        {
            return Result<IReadOnlyList<FrozenSessionInputAttachment>>.Success([]);
        }

        if (request.SessionId is not { } sessionId)
        {
            return UnavailableAttachment;
        }

        AttachmentsSettings policy = settings.ResolveAttachments();

        if (!policy.Enabled)
        {
            return new Error(ErrorCodes.Attachment.Disabled, "Session attachments are disabled.");
        }

        string? validation = await SessionAttachmentRequestValidator
            .ValidateAsync(request, attachments, policy, cancellationToken).ConfigureAwait(false);

        if (validation is not null)
        {
            return new Error(ErrorCodes.Attachment.InvalidReference, validation);
        }

        FrozenSessionInputAttachment[] frozen = new FrozenSessionInputAttachment[references.Count];

        for (int index = 0; index < references.Count; index++)
        {
            Guid reference = references[index];

            SessionAttachmentRecord? record = await attachments.GetByIdAsync(reference, cancellationToken).ConfigureAwait(false);

            if (record is not { State: SessionAttachmentState.Bound } || record.Id != reference || record.SessionId != sessionId
                || (record.Kind is not (SessionAttachmentKind.Image or SessionAttachmentKind.Text)
                    && !SessionAttachmentComprehensionPolicy.IsEligibleDocument(record, settings)))
            {
                return UnavailableAttachment;
            }

            frozen[index] = new(sessionId, reference, record.Version, record.ContentSha256);
        }

        return Result<IReadOnlyList<FrozenSessionInputAttachment>>.Success(Array.AsReadOnly(frozen));
    }

    private static PingRequest CopyContent(PingRequest input) => new(
        input.Prompt,
        ContextSnapshot: input.ContextSnapshot is { } snapshot ? snapshot with { Threads = [.. snapshot.Threads] } : null,
        AttachedFiles: input.AttachedFiles?.ToList(),
        ChronosyncDelta: input.ChronosyncDelta is { } delta
            ? delta with { NewThreads = delta.NewThreads?.ToArray() ?? [], MissingThreads = delta.MissingThreads?.ToArray() ?? [] }
            : null,
        DataStreams: input.DataStreams?.ToList(),
        ScryingFoci: input.ScryingFoci?.ToList(),
        AttachmentReferences: input.AttachmentReferences?.ToList());

    private static PingRequest Compose(PingRequest original, PingRequest input, Guid? sessionId) => original with
    {
        Prompt = input.Prompt,
        SessionId = sessionId,
        ContextSnapshot = input.ContextSnapshot,
        ChronosyncDelta = input.ChronosyncDelta,
        DataStreams = input.DataStreams,
        AttachedFiles = input.AttachedFiles,
        ScryingFoci = input.ScryingFoci,
        AttachmentReferences = input.AttachmentReferences,
        RecoveryCheckpointId = null,
        ConfirmRecoveryRouteChange = false,
    };
}
