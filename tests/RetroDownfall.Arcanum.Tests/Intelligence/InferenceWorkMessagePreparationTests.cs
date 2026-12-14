using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Pattern.Entities;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Tests.Fixtures;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class InferenceWorkMessagePreparationTests
{
    private static readonly Guid Session = Guid.Parse("6fd0ffc0-9b85-49c9-bdc0-cc4ce3e606f4");
    private static readonly Guid Attachment = Guid.Parse("ab43a194-fb08-492f-8594-3bb4e521b02a");

    [Fact]
    public async Task Preparing_work_freezes_inline_input_and_context_without_reusing_the_original_payload()
    {
        NoOpSessionAttachmentStore store = new();
        InferenceWorkMessagePreparation preparation = Create(store);
        PingRequest original = new("original", Model: "original-model", DisableAllTools: true,
            AttachedFiles: [new("original.txt", "original bytes")]);
        string[] threads = ["README.md"];
        PingRequest submission = new("correction",
            ContextSnapshot: new(default, Path.TrimEndingDirectorySeparator(Path.GetTempPath()), threads),
            AttachedFiles: [new("correction.txt", "frozen bytes")]);

        var accepted = await preparation.FreezeAsync(original, null, submission, CancellationToken.None);

        Assert.True(accepted.IsSuccess, accepted.Error.Message);
        Assert.Null(accepted.Value.Input.SessionId);
        Assert.Null(accepted.Value.Input.Model);
        Assert.Empty(accepted.Value.Attachments);
        submission.AttachedFiles![0] = new("correction.txt", "changed input");
        threads[0] = "changed context";

        var result = await preparation.ResolveAsync(original, Session, accepted.Value, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error.Message);
        Assert.Equal(Session, result.Value.SessionId);
        Assert.Equal("correction", result.Value.Prompt);
        Assert.Equal("original-model", result.Value.Model);
        Assert.True(result.Value.DisableAllTools);
        Assert.Equal("frozen bytes", Assert.Single(result.Value.AttachedFiles!).Content);
        Assert.Equal("README.md", Assert.Single(result.Value.ContextSnapshot!.Threads));
        Assert.Equal(0, store.PersistNewCallCount);
    }

    [Fact]
    public async Task Exact_attachment_version_is_required_at_delivery_and_a_stale_draft_is_unchanged()
    {
        SessionAttachmentRecord record = Record(Session);
        Dictionary<Guid, SessionAttachmentRecord> rows = new() { [Attachment] = record };
        InferenceWorkMessagePreparation preparation = Create(new NoOpSessionAttachmentStore(records: rows));
        PingRequest original = new("original", SessionId: Session);
        PingRequest submission = new("keep this correction", AttachmentReferences: [Attachment]);

        var accepted = await preparation.FreezeAsync(original, Session, submission, CancellationToken.None);

        Assert.True(accepted.IsSuccess, accepted.Error.Message);
        Assert.Equal(new FrozenSessionInputAttachment(Session, Attachment, 7, record.ContentSha256),
            Assert.Single(accepted.Value.Attachments));

        var valid = await preparation.ResolveAsync(original, Session, accepted.Value, CancellationToken.None);
        Assert.True(valid.IsSuccess, valid.Error.Message);
        Assert.Equal(Attachment, Assert.Single(valid.Value.AttachmentReferences!));

        rows[Attachment] = record with { Version = 8, ContentSha256 = new string('b', 64) };
        var stale = await preparation.ResolveAsync(original, Session, accepted.Value, CancellationToken.None);

        Assert.True(stale.IsFailure);
        Assert.Equal(ErrorCodes.Attachment.InvalidReference, stale.Error.Code);
        Assert.Equal("keep this correction", accepted.Value.Input.Prompt);
        Assert.Equal(7, Assert.Single(accepted.Value.Attachments).Version);
    }

    [Fact]
    public async Task Preparing_work_without_an_authorized_session_refuses_existing_references()
    {
        InferenceWorkMessagePreparation preparation = Create(new NoOpSessionAttachmentStore(record: Record(Session)));

        var result = await preparation.FreezeAsync(new("original"), null, new("draft", AttachmentReferences: [Attachment]), CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorCodes.Attachment.InvalidReference, result.Error.Code);
    }

    [Fact]
    public async Task Existing_reference_cannot_cross_the_authorized_session()
    {
        var preparation = Create(new NoOpSessionAttachmentStore(record: Record(Guid.NewGuid())));

        var result = await preparation.FreezeAsync(new("original", SessionId: Session), Session,
            new("draft", AttachmentReferences: [Attachment]), CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorCodes.Attachment.InvalidReference, result.Error.Code);
    }

    [Fact]
    public async Task Invalid_inline_file_uses_normal_preflight_and_never_writes_a_snapshot()
    {
        NoOpSessionAttachmentStore store = new();
        InferenceWorkMessagePreparation preparation = Create(store);

        var result = await preparation.FreezeAsync(new("original"), null, new("draft", AttachedFiles: [new("", "file body")]), CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorCodes.Validation.AttachedFiles, result.Error.Code);
        Assert.Equal(0, store.PersistNewCallCount);
    }

    [Fact]
    public async Task Client_cannot_use_correction_to_change_model_or_session()
    {
        InferenceWorkMessagePreparation preparation = Create(new NoOpSessionAttachmentStore());
        PingRequest original = new("original", Model: "route", SessionId: Session);

        var route = await preparation.FreezeAsync(original, Session, new("draft", Model: "other"), CancellationToken.None);
        var session = await preparation.FreezeAsync(original, Session, new("draft", SessionId: Guid.NewGuid()), CancellationToken.None);

        Assert.True(route.IsFailure);
        Assert.True(session.IsFailure);
    }

    [Fact]
    public async Task Erased_snapshot_cannot_be_used_when_erasure_races_the_content_read()
    {
        SessionAttachmentRecord record = Record(Session);
        Dictionary<Guid, SessionAttachmentRecord> rows = new() { [Attachment] = record };
        NoOpSessionAttachmentStore store = new(records: rows, openRead: (_, _) =>
        {
            rows.Remove(Attachment);

            return Task.FromResult<Stream>(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("frozen text!")));
        });
        FrozenSessionInputAttachment frozen = new(Session, Attachment, record.Version, record.ContentSha256);

        var result = await SessionAttachmentTurnService.MaterializeReferenceAsync(
            record, store, new ArcanumSettings(), "model", CancellationToken.None, frozenReference: frozen);

        Assert.Empty(result.Contents);
        Assert.Equal(InferenceWorkMessagePreparation.UnavailableAttachment.Message, result.ErrorMessage);
    }

    [Fact]
    public async Task Preparation_refuses_a_replaced_attachment_before_persisting_new_inline_content()
    {
        SessionAttachmentRecord record = Record(Session);
        NoOpSessionAttachmentStore store = new(record: record with { Version = record.Version + 1 });
        FrozenSessionInputAttachment frozen = new(Session, Attachment, record.Version, record.ContentSha256);
        PingRequest input = new("draft", SessionId: Session, AttachmentReferences: [Attachment],
            AttachedFiles: [new("inline.txt", "keep with draft")]);

        var result = await SessionAttachmentTurnService.PrepareAsync(
            input, store, new ArcanumSettings(), Session, Guid.NewGuid(), pendingTurnId: null,
            CancellationToken.None, logger: null, frozenAttachments: [frozen]);

        Assert.Equal(ErrorCodes.Attachment.InvalidReference, result.ErrorCode);
        Assert.Equal(InferenceWorkMessagePreparation.UnavailableAttachment.Message, result.ErrorMessage);
        Assert.Equal(0, store.PersistNewCallCount);
    }

    private static InferenceWorkMessagePreparation Create(NoOpSessionAttachmentStore store) =>
        new(store, new TestOptionsMonitor<ArcanumSettings>(new ArcanumSettings { Features = new FeatureSettings { Attachments = true } }));

    private static SessionAttachmentRecord Record(Guid sessionId) => new(
        Attachment, sessionId, null, null, SessionAttachmentState.Bound, "notes.txt", "notes.txt", 7,
        "protected-path", new string('a', 64), "text/plain", 12, SessionAttachmentKind.Text, DateTimeOffset.UnixEpoch);
}
