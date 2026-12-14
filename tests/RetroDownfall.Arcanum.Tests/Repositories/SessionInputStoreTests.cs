using Microsoft.Data.Sqlite;
using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Infrastructure.Data.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Repositories;
using RetroDownfall.Arcanum.Tests.Fixtures;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Repositories;

public sealed class SessionInputStoreTests
{
    [Fact]
    public async Task Bound_ordered_receipts_survive_an_unacknowledged_submission_and_restart()
    {
        using var file = EvolutionScratchDatabase.Create();

        Guid session = await InstallSessionAsync(file);

        CovenantProcessBootIdentity boot = new();

        var store = NewStore(file, boot);

        SessionInputTarget work = new(Guid.NewGuid(), null);

        Guid firstId = Guid.NewGuid();

        Guid secondId = Guid.NewGuid();

        SessionInputPayload first = new(new PingRequest("  keep the whole draft\n"), []);

        Assert.Equal(1, (await store.AcceptAsync(work, firstId, Digest(1), first, default)).Value.Order);

        SessionInputTarget bound = work with { SessionId = session };

        Assert.True((await store.BindAsync(bound, default)).IsSuccess);

        FrozenSessionInputAttachment attachment = new(session, Guid.NewGuid(), 3, new string('a', 64));

        SessionInputPayload second = new(new PingRequest("use version three", SessionId: session, AttachmentReferences: [attachment.AttachmentId]), [attachment]);

        Assert.Equal(2, (await store.AcceptAsync(bound, secondId, Digest(2), second, default)).Value.Order);

        var retry = await store.AcceptAsync(work, firstId, Digest(1), new SessionInputPayload(new PingRequest("new normalization"), []), default);

        Assert.Equal(firstId, retry.Value.MessageId);

        Assert.Equal(session, retry.Value.SessionId);

        Assert.Equal(ErrorCodes.Hub.InferenceWorkInputConflict,
            (await store.AcceptAsync(bound, secondId, Digest(3), second, default)).Error.Code);

        Assert.False((await store.TryCloseAsync(work.WorkId, default)).Value);

        var reopened = NewStore(file, new CovenantProcessBootIdentity());

        IReadOnlyList<StoredSessionInput> messages = (await reopened.ListAsync(work.WorkId, default)).Value;

        Assert.Equal([firstId, secondId], messages.Select(item => item.Receipt.MessageId));

        Assert.All(messages, item => Assert.Equal(InferenceWorkMessageStates.Interrupted, item.Receipt.State));

        Assert.Equal(first.Input.Prompt, messages[0].Payload?.Input.Prompt);

        Assert.Equal(attachment, Assert.Single(messages[1].Payload!.Attachments));

        Assert.Equal(messages[0].Receipt, (await reopened.ReplayAsync(work.WorkId, firstId, Digest(1), default)).Value);

        Assert.Equal(messages[1].Receipt, (await reopened.ReadStatusAsync(work.WorkId, secondId, default)).Value);

        Assert.Equal(ErrorCodes.Hub.InferenceWorkInputClosed,
            (await reopened.AcceptAsync(bound, Guid.NewGuid(), Digest(4), second, default)).Error.Code);

        Assert.Equal(0L, await CountEntriesAsync(file));
    }

    [Fact]
    public async Task Stop_holds_exact_pending_messages_and_new_admission_cannot_restart_the_work()
    {
        using var file = EvolutionScratchDatabase.Create();

        Guid session = await InstallSessionAsync(file);

        var store = NewStore(file, new CovenantProcessBootIdentity());

        SessionInputTarget work = new(Guid.NewGuid(), session);

        SessionInputPayload payload = new(new PingRequest("keep the draft", SessionId: session), []);

        Guid message = Guid.NewGuid();

        Assert.True((await store.AcceptAsync(work, message, Digest(1), payload, default)).IsSuccess);

        InferenceWorkMessageReceiptDto held = Assert.Single((await store.HoldPendingAsync(work.WorkId, default)).Value);

        Assert.Equal(InferenceWorkMessageStates.Held, held.State);

        Assert.Equal(held, (await store.AcceptAsync(work, message, Digest(1), payload, default)).Value);

        Assert.Equal(ErrorCodes.Hub.InferenceWorkInputClosed,
            (await store.AcceptAsync(work, Guid.NewGuid(), Digest(2), payload, default)).Error.Code);

        Assert.Equal(payload.Input.Prompt, (await store.FindAsync(work.WorkId, message, default)).Value?.Payload?.Input.Prompt);

        Assert.True((await store.TryCloseAsync(Guid.NewGuid(), default)).Value);
    }

    [Fact]
    public async Task Pruning_consumed_entry_preserves_receipt_order_and_exact_retry()
    {
        using var file = EvolutionScratchDatabase.Create();

        Guid session = await InstallSessionAsync(file);

        CovenantProcessBootIdentity boot = new();

        var store = NewStore(file, boot);

        SessionInputTarget target = new(Guid.NewGuid(), session);

        Guid message = Guid.NewGuid();

        SessionInputPayload input = new(new PingRequest("original correction", SessionId: session), []);

        Assert.True((await store.AcceptAsync(target, message, Digest(1), input, default)).IsSuccess);

        Guid entry = Guid.NewGuid();

        await using SqliteConnection connection = await file.OpenAsync(default);

        await using (SqliteTransaction transaction = connection.BeginTransaction(deferred: false))
        {
            await using SqliteCommand insert = connection.CreateCommand();

            insert.Transaction = transaction;

            insert.CommandText = """
                INSERT INTO Entries(Id,SessionId,Role,Content,ModelUsed,CreatedAt,Sequence)
                VALUES($entry,$session,1,$prompt,'fixture','2026-11-20T01:00:00.0000000Z',1);
                """;

            _ = insert.Parameters.AddWithValue("$entry", entry.ToString("D").ToUpperInvariant());

            _ = insert.Parameters.AddWithValue("$session", session.ToString("D").ToUpperInvariant());

            _ = insert.Parameters.AddWithValue("$prompt", input.Input.Prompt);

            _ = await insert.ExecuteNonQueryAsync();

            Result consumed = await SessionInputStore.ConsumeWithinAsync(connection, transaction,
                new SessionInputConsumption(target.WorkId, message, Guid.NewGuid()), session, entry, input.Input.Prompt, boot.BootId, default);

            Assert.True(consumed.IsSuccess, consumed.Error.Message);

            await transaction.CommitAsync();
        }

        await using SqliteCommand delete = connection.CreateCommand();

        delete.CommandText = "DELETE FROM Entries WHERE Id=$entry;";

        _ = delete.Parameters.AddWithValue("$entry", entry.ToString("D").ToUpperInvariant());

        using (CovenantSqliteConnectionInitializer.Instance.Authorize(connection, CovenantSqliteAuthorizationKind.SessionRetention))
        {
            Assert.Equal(1, await delete.ExecuteNonQueryAsync());
        }

        InferenceWorkMessageReceiptDto? replayed = (await store.ReplayAsync(target.WorkId, message, Digest(1), default)).Value;

        Assert.NotNull(replayed);

        Assert.Equal(InferenceWorkMessageStates.Consumed, replayed.State);

        Assert.Null((await store.FindAsync(target.WorkId, message, default)).Value?.Payload);

        Assert.Equal(2, (await store.AcceptAsync(target, Guid.NewGuid(), Digest(2), input, default)).Value.Order);
    }

    private static SessionInputStore NewStore(EvolutionScratchDatabase file, CovenantProcessBootIdentity boot) =>
        new(new FixtureOrdinaryConnectionFactory(file.ConnectionString), boot);

    private static CovenantDigest Digest(byte marker) => new(Enumerable.Repeat(marker, 32).ToArray());

    private static async Task<long> CountEntriesAsync(EvolutionScratchDatabase file)
    {
        await using SqliteConnection connection = await file.OpenAsync(default);

        await using SqliteCommand command = connection.CreateCommand();

        command.CommandText = "SELECT count(*) FROM Entries;";

        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<Guid> InstallSessionAsync(EvolutionScratchDatabase file)
    {
        await using SqliteConnection connection = await file.OpenAsync(default);

        await GrimoireSchemaTestInstaller.InstallAndDrainCoreAsync(connection, 64, default);

        Guid session = Guid.NewGuid();

        await using SqliteCommand command = connection.CreateCommand();

        command.CommandText = """
            INSERT INTO Sessions(Id,CreatedAt,UpdatedAt)
            VALUES($session,'2026-11-20T01:00:00.0000000Z','2026-11-20T01:00:00.0000000Z');
            """;

        _ = command.Parameters.AddWithValue("$session", session.ToString("D").ToUpperInvariant());

        _ = await command.ExecuteNonQueryAsync();

        return session;
    }
}
