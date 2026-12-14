using System.Text.Json;
using Microsoft.Data.Sqlite;
using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Serialization;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Infrastructure.Data.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Guild;

namespace RetroDownfall.Arcanum.Infrastructure.Repositories;

internal sealed class SessionInputStore(IGrimoireOrdinaryConnectionFactory connections, CovenantProcessBootIdentity boot) : ISessionInputStore
{
    private enum MessageState
    {
        Pending = 1,
        Consumed = 2,
        Held = 3,
        Interrupted = 4,
        Failed = 5,
    }

    private sealed record Inbox(Guid? SessionId, Guid OwnerBootId, bool CanAccept);

    private sealed record MessageRow(StoredSessionInput Input, CovenantDigest SubmittedDigest);

    private static readonly Error Invalid =
        new(ErrorCodes.Hub.InferenceWorkInputInvalid, "The work message has missing or invalid input.");

    internal static readonly Error Conflict =
        new(ErrorCodes.Hub.InferenceWorkInputConflict, "The work message or its Session binding changed, or is no longer pending.");

    private static readonly Error Closed =
        new(ErrorCodes.Hub.InferenceWorkInputClosed, "This work no longer accepts new messages.");

    private static readonly Error Unavailable =
        new(ErrorCodes.Grimoire.WriteFailed, "The durable work message inbox is unavailable.");

    public Task<Result<InferenceWorkMessageReceiptDto>> AcceptAsync(
        SessionInputTarget target, Guid messageId, CovenantDigest submittedDigest, SessionInputPayload payload, CancellationToken cancellationToken)
    {
        if (!ValidTarget(target) || messageId == Guid.Empty || !submittedDigest.IsValid)
        {
            return Task.FromResult(Result<InferenceWorkMessageReceiptDto>.Failure(Invalid));
        }

        return InWriteAsync<InferenceWorkMessageReceiptDto>(async (connection, transaction, ct) =>
        {
            Inbox? inbox = await ReadInboxAsync(connection, transaction, target.WorkId, ct).ConfigureAwait(false);

            if (inbox?.SessionId is { } bound && target.SessionId is { } expected && bound != expected)
            {
                return Conflict;
            }

            MessageRow? saved = (await ReadMessagesAsync(connection, transaction, target.WorkId, messageId,
                pendingOnly: false, includePayload: false, boot.BootId, ct).ConfigureAwait(false)).SingleOrDefault();

            if (saved is not null)
            {
                return saved.SubmittedDigest == submittedDigest ? saved.Input.Receipt : Conflict;
            }

            if (inbox is { CanAccept: false } || inbox is not null && inbox.OwnerBootId != boot.BootId)
            {
                return Closed;
            }

            if (inbox?.SessionId is not null && target.SessionId is null)
            {
                return Conflict;
            }

            if (payload?.Input is not { } input || string.IsNullOrWhiteSpace(input.Prompt)
                || input.SessionId is { } named && named != target.SessionId)
            {
                return Invalid;
            }

            Result boundInbox = await EnsureInboxAsync(connection, transaction, target, boot.BootId, ct)
                .ConfigureAwait(false);

            if (boundInbox.IsFailure)
            {
                return boundInbox.Error;
            }

            byte[] frozenPayload = JsonSerializer.SerializeToUtf8Bytes(payload, SessionInputJsonContext.Default.SessionInputPayload);

            await using SqliteCommand insert = Command(connection, transaction,
                """
                INSERT INTO inference_work_messages (WorkId, MessageId, MessageOrder, SubmittedDigest, StoredPayload, StateCode)
                SELECT $work, $message, COALESCE(MAX(MessageOrder), 0) + 1, $digest, $payload, $pending
                FROM inference_work_messages WHERE WorkId=$work
                RETURNING MessageOrder;
                """, ("$work", Id(target.WorkId)), ("$message", Id(messageId)), ("$digest", submittedDigest.Bytes),
                ("$payload", frozenPayload), ("$pending", (int)MessageState.Pending));

            long order = (long)(await insert.ExecuteScalarAsync(ct).ConfigureAwait(false))!;

            return new InferenceWorkMessageReceiptDto(target.WorkId, messageId, order, InferenceWorkMessageStates.Pending, target.SessionId);
        }, cancellationToken);
    }

    public async Task<Result> BindAsync(SessionInputTarget target, CancellationToken cancellationToken)
    {
        if (!ValidTarget(target) || target.SessionId is null)
        {
            return Invalid;
        }

        Result<bool> bound = await InWriteAsync<bool>(async (connection, transaction, ct) =>
        {
            if (await ReadInboxAsync(connection, transaction, target.WorkId, ct).ConfigureAwait(false) is null)
            {
                return Result<bool>.Success(true);
            }

            Result result = await EnsureInboxAsync(connection, transaction, target, boot.BootId, ct)
                .ConfigureAwait(false);

            return result.IsSuccess ? Result<bool>.Success(true) : result.Error;
        }, cancellationToken).ConfigureAwait(false);

        return bound.IsSuccess ? Result.Success() : bound.Error;
    }

    public async Task<Result<InferenceWorkMessageReceiptDto?>> ReplayAsync(
        Guid workId, Guid messageId, CovenantDigest submittedDigest, CancellationToken cancellationToken)
    {
        if (workId == Guid.Empty || messageId == Guid.Empty || !submittedDigest.IsValid)
        {
            return Invalid;
        }

        Result<MessageRow?> found = await InReadAsync<MessageRow?>(async (connection, ct) =>
            (await ReadMessagesAsync(connection, null, workId, messageId, pendingOnly: false, includePayload: false, boot.BootId, ct)
                .ConfigureAwait(false)).SingleOrDefault(), cancellationToken).ConfigureAwait(false);

        if (found.IsFailure)
        {
            return found.Error;
        }

        return found.Value is { } message && message.SubmittedDigest != submittedDigest
            ? Conflict
            : Result<InferenceWorkMessageReceiptDto?>.Success(found.Value?.Input.Receipt);
    }

    public Task<Result<StoredSessionInput?>> FindAsync(Guid workId, Guid messageId, CancellationToken cancellationToken) =>
        InReadAsync<StoredSessionInput?>(async (connection, ct) =>
            (await ReadMessagesAsync(connection, null, workId, messageId, pendingOnly: false, includePayload: true, boot.BootId, ct)
                .ConfigureAwait(false)).SingleOrDefault()?.Input, cancellationToken);

    public Task<Result<IReadOnlyList<StoredSessionInput>>> ListAsync(Guid workId, CancellationToken cancellationToken) =>
        InReadAsync<IReadOnlyList<StoredSessionInput>>(async (connection, ct) =>
            (await ReadMessagesAsync(connection, null, workId, null, pendingOnly: false, includePayload: true, boot.BootId, ct)
                .ConfigureAwait(false)).Select(static message => message.Input).ToArray(), cancellationToken);

    public Task<Result<InferenceWorkMessageReceiptDto?>> ReadStatusAsync(Guid workId, Guid messageId, CancellationToken cancellationToken) =>
        InReadAsync<InferenceWorkMessageReceiptDto?>(async (connection, ct) =>
            (await ReadMessagesAsync(connection, null, workId, messageId, pendingOnly: false, includePayload: false, boot.BootId, ct)
                .ConfigureAwait(false)).SingleOrDefault()?.Input.Receipt, cancellationToken);

    public Task<Result<IReadOnlyList<InferenceWorkMessageReceiptDto>>> ListStatusAsync(Guid workId, CancellationToken cancellationToken) =>
        InReadAsync<IReadOnlyList<InferenceWorkMessageReceiptDto>>(async (connection, ct) =>
            (await ReadMessagesAsync(connection, null, workId, null, pendingOnly: false, includePayload: false, boot.BootId, ct)
                .ConfigureAwait(false)).Select(static message => message.Input.Receipt).ToArray(), cancellationToken);

    public Task<Result<IReadOnlyList<InferenceWorkMessageReceiptDto>>> HoldPendingAsync(Guid workId, CancellationToken cancellationToken) =>
        StopAcceptingAsync(workId, MessageState.Held, cancellationToken);

    public Task<Result<IReadOnlyList<InferenceWorkMessageReceiptDto>>> InterruptPendingAsync(Guid workId, CancellationToken cancellationToken) =>
        StopAcceptingAsync(workId, MessageState.Interrupted, cancellationToken);

    private Task<Result<IReadOnlyList<InferenceWorkMessageReceiptDto>>> StopAcceptingAsync(
        Guid workId, MessageState state, CancellationToken cancellationToken) =>
        InWriteAsync<IReadOnlyList<InferenceWorkMessageReceiptDto>>(async (connection, transaction, ct) =>
        {
            if (workId == Guid.Empty)
            {
                return Invalid;
            }

            await CloseInboxAsync(connection, transaction, workId, ct).ConfigureAwait(false);

            MessageState destination = state;

            Inbox? inbox = await ReadInboxAsync(connection, transaction, workId, ct).ConfigureAwait(false);

            if (inbox?.OwnerBootId != boot.BootId)
            {
                destination = MessageState.Interrupted;
            }

            List<MessageRow> pending = await ReadMessagesAsync(connection, transaction, workId, null,
                pendingOnly: true, includePayload: false, boot.BootId, ct).ConfigureAwait(false);

            await using SqliteCommand update = Command(connection, transaction,
                """
                UPDATE inference_work_messages SET StateCode=$state WHERE WorkId=$work AND StateCode=$pending;
                """, ("$work", Id(workId)), ("$state", (int)destination), ("$pending", (int)MessageState.Pending));

            int updated = await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            if (updated != pending.Count)
            {
                return Conflict;
            }

            return pending.Select(row => row.Input.Receipt with { State = WireState(destination) }).ToArray();
        }, cancellationToken);

    public Task<Result<bool>> TryCloseAsync(Guid workId, CancellationToken cancellationToken) =>
        InWriteAsync<bool>(async (connection, transaction, ct) =>
        {
            if (workId == Guid.Empty)
            {
                return Invalid;
            }

            await using SqliteCommand pending = Command(connection, transaction,
                "SELECT 1 FROM inference_work_messages WHERE WorkId=$work AND StateCode=$pending LIMIT 1;",
                ("$work", Id(workId)), ("$pending", (int)MessageState.Pending));

            if (await pending.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null)
            {
                return Result<bool>.Success(false);
            }

            if (await ReadInboxAsync(connection, transaction, workId, ct).ConfigureAwait(false) is not null)
            {
                await CloseInboxAsync(connection, transaction, workId, ct).ConfigureAwait(false);
            }

            return Result<bool>.Success(true);
        }, cancellationToken);

    public Task<Result<InferenceWorkMessageReceiptDto>> FailPendingAsync(
        SessionInputTarget target, Guid messageId, CancellationToken cancellationToken) =>
        InWriteAsync<InferenceWorkMessageReceiptDto>(async (connection, transaction, ct) =>
        {
            if (!ValidTarget(target) || messageId == Guid.Empty)
            {
                return Invalid;
            }

            Inbox? inbox = await ReadInboxAsync(connection, transaction, target.WorkId, ct).ConfigureAwait(false);

            if (inbox is null || inbox.OwnerBootId != boot.BootId || inbox.SessionId != target.SessionId)
            {
                return Conflict;
            }

            MessageRow? pending = (await ReadMessagesAsync(connection, transaction, target.WorkId, messageId,
                pendingOnly: true, includePayload: false, boot.BootId, ct).ConfigureAwait(false)).SingleOrDefault();

            if (pending is null)
            {
                return Conflict;
            }

            await using SqliteCommand update = Command(connection, transaction,
                "UPDATE inference_work_messages SET StateCode=$failed WHERE WorkId=$work AND MessageId=$message AND StateCode=$pending;",
                ("$work", Id(target.WorkId)), ("$message", Id(messageId)), ("$failed", (int)MessageState.Failed), ("$pending", (int)MessageState.Pending));

            return await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1
                ? pending.Input.Receipt with { State = InferenceWorkMessageStates.Failed }
                : Conflict;
        }, cancellationToken);

    // Invoked by the Session Entry writer inside its admitted transaction. A failed CAS rolls back that Entry.
    internal static async Task<Result> ConsumeWithinAsync(SqliteConnection connection, SqliteTransaction transaction,
        SessionInputConsumption input, Guid sessionId, Guid userEntryId, string prompt, Guid ownerBootId, CancellationToken ct)
    {
        if (sessionId == Guid.Empty || userEntryId == Guid.Empty || input.WorkId == Guid.Empty || input.MessageId == Guid.Empty
            || input.AttemptId == Guid.Empty)
        {
            return Invalid;
        }

        Inbox? inbox = await ReadInboxAsync(connection, transaction, input.WorkId, ct).ConfigureAwait(false);

        if (inbox is not { CanAccept: true } || inbox.SessionId != sessionId || inbox.OwnerBootId != ownerBootId)
        {
            return Conflict;
        }

        List<MessageRow> pending = await ReadMessagesAsync(connection, transaction, input.WorkId, input.MessageId,
            pendingOnly: true, includePayload: true, ownerBootId, ct).ConfigureAwait(false);

        if (pending.SingleOrDefault()?.Input.Payload?.Input.Prompt != prompt)
        {
            return Conflict;
        }

        await using SqliteCommand update = Command(connection, transaction,
            """
            UPDATE inference_work_messages
            SET StateCode=$consumed, UserEntryId=$entry, AttemptId=$attempt, StoredPayload=NULL
            WHERE WorkId=$work AND MessageId=$message AND StateCode=$pending
              AND MessageOrder=(SELECT MIN(MessageOrder) FROM inference_work_messages WHERE WorkId=$work AND StateCode=$pending)
              AND EXISTS (SELECT 1 FROM Entries WHERE Id=$entry AND SessionId=$session AND Role=$role AND Content=$prompt);
            """, ("$work", Id(input.WorkId)), ("$message", Id(input.MessageId)), ("$entry", Id(userEntryId)),
            ("$attempt", Id(input.AttemptId)), ("$session", Id(sessionId)), ("$prompt", prompt),
            ("$role", (int)RetroDownfall.Arcanum.Core.Storage.Entities.MessageRole.User),
            ("$consumed", (int)MessageState.Consumed), ("$pending", (int)MessageState.Pending));

        return await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1 ? Result.Success() : Conflict;
    }

    private async Task CloseInboxAsync(SqliteConnection connection, SqliteTransaction transaction, Guid workId, CancellationToken ct)
    {
        await using SqliteCommand close = Command(connection, transaction,
            """
            INSERT INTO inference_work_inboxes (WorkId, OwnerBootId, CanAccept) VALUES ($work, $boot, 0)
            ON CONFLICT(WorkId) DO UPDATE SET CanAccept=0;
            """, ("$work", Id(workId)), ("$boot", Id(boot.BootId)));

        _ = await close.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<Result> EnsureInboxAsync(SqliteConnection connection, SqliteTransaction transaction,
        SessionInputTarget target, Guid ownerBootId, CancellationToken ct)
    {
        await using SqliteCommand bind = Command(connection, transaction,
            """
            INSERT INTO inference_work_inboxes (WorkId, SessionId, OwnerBootId, CanAccept)
                SELECT $work, $session, $boot, 1 WHERE $session IS NULL OR EXISTS(SELECT 1 FROM Sessions WHERE Id=$session)
            ON CONFLICT(WorkId) DO UPDATE SET SessionId=excluded.SessionId
                WHERE inference_work_inboxes.OwnerBootId=$boot
                    AND inference_work_inboxes.SessionId IS NULL AND excluded.SessionId IS NOT NULL;
            """, ("$work", Id(target.WorkId)), ("$session", Id(target.SessionId)), ("$boot", Id(ownerBootId)));

        _ = await bind.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        Inbox? inbox = await ReadInboxAsync(connection, transaction, target.WorkId, ct).ConfigureAwait(false);

        return inbox is not null && inbox.OwnerBootId == ownerBootId && inbox.SessionId == target.SessionId
            ? Result.Success()
            : Conflict;
    }

    private static async Task<Inbox?> ReadInboxAsync(SqliteConnection connection, SqliteTransaction transaction,
        Guid workId, CancellationToken ct)
    {
        await using SqliteCommand select = Command(connection, transaction,
            "SELECT SessionId, OwnerBootId, CanAccept FROM inference_work_inboxes WHERE WorkId=$work;", ("$work", Id(workId)));

        await using SqliteDataReader row = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);

        return await row.ReadAsync(ct).ConfigureAwait(false)
            ? new Inbox(ReadGuid(row, 0), Guid.Parse(row.GetString(1)), row.GetBoolean(2))
            : null;
    }

    private static async Task<List<MessageRow>> ReadMessagesAsync(SqliteConnection connection, SqliteTransaction? transaction,
        Guid workId, Guid? messageId, bool pendingOnly, bool includePayload, Guid bootId, CancellationToken ct)
    {
        await using SqliteCommand select = Command(connection, transaction,
            """
            SELECT m.MessageId, m.MessageOrder, m.StateCode, w.SessionId, m.UserEntryId, m.AttemptId, w.OwnerBootId, m.SubmittedDigest,
                CASE WHEN $includePayload=1 THEN m.StoredPayload END
            FROM inference_work_messages m JOIN inference_work_inboxes w ON w.WorkId=m.WorkId
            WHERE m.WorkId=$work AND ($message IS NULL OR m.MessageId=$message) AND ($pendingOnly=0 OR m.StateCode=$pending)
            ORDER BY m.MessageOrder;
            """, ("$work", Id(workId)), ("$message", Id(messageId)), ("$pendingOnly", pendingOnly ? 1 : 0),
            ("$pending", (int)MessageState.Pending), ("$includePayload", includePayload ? 1 : 0));

        await using SqliteDataReader row = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);

        List<MessageRow> messages = [];

        while (await row.ReadAsync(ct).ConfigureAwait(false))
        {
            MessageState state = (MessageState)row.GetInt32(2);

            if (state == MessageState.Pending && Guid.Parse(row.GetString(6)) != bootId)
            {
                state = MessageState.Interrupted;
            }

            InferenceWorkMessageReceiptDto receipt = new(workId, Guid.Parse(row.GetString(0)), row.GetInt64(1), WireState(state),
                ReadGuid(row, 3), ReadGuid(row, 4), ReadGuid(row, 5));

            SessionInputPayload? payload = row.IsDBNull(8) ? null
                : JsonSerializer.Deserialize(row.GetFieldValue<byte[]>(8), SessionInputJsonContext.Default.SessionInputPayload);

            messages.Add(new MessageRow(new StoredSessionInput(receipt, payload), new CovenantDigest(row.GetFieldValue<byte[]>(7))));
        }

        return messages;
    }

    private async Task<Result<T>> InReadAsync<T>(Func<SqliteConnection, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        GuildMemoryAccess.DemandOperator();

        var opened = await connections.OpenFreshAsync(GrimoireOrdinaryFreshConnectionKind.ReadOnly, ct).ConfigureAwait(false);

        if (opened.IsFailure)
        {
            return opened.Error;
        }

        await using var lease = opened.Value;

        try
        {
            return Result<T>.Success(await read(lease.Connection, ct).ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is SqliteException or FormatException or JsonException)
        {
            return Unavailable;
        }
    }

    private async Task<Result<T>> InWriteAsync<T>(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<Result<T>>> write, CancellationToken ct)
    {
        GuildMemoryAccess.DemandOperator();

        var opened = await connections.OpenFreshAsync(GrimoireOrdinaryFreshConnectionKind.ReadWrite, ct).ConfigureAwait(false);

        if (opened.IsFailure)
        {
            return opened.Error;
        }

        await using var lease = opened.Value;

        try
        {
            return await SqliteBusyRetry.ExecuteAsync(async () =>
            {
                await using SqliteTransaction tx = lease.Connection.BeginTransaction(deferred: false);

                Result<T> result = await write(lease.Connection, tx, ct).ConfigureAwait(false);

                if (result.IsSuccess)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }

                return result;
            }, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SqliteException or FormatException or JsonException)
        {
            return Unavailable;
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        SqliteCommand command = connection.CreateCommand();

        command.Transaction = transaction;

        command.CommandText = sql;

        foreach ((string name, object? value) in parameters)
        {
            _ = command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static string WireState(MessageState state) => state switch
    {
        MessageState.Pending => InferenceWorkMessageStates.Pending,
        MessageState.Consumed => InferenceWorkMessageStates.Consumed,
        MessageState.Held => InferenceWorkMessageStates.Held,
        MessageState.Interrupted => InferenceWorkMessageStates.Interrupted,
        MessageState.Failed => InferenceWorkMessageStates.Failed,
        _ => throw new FormatException("Unknown work message state."),
    };

    private static bool ValidTarget(SessionInputTarget target) => target.WorkId != Guid.Empty && target.SessionId != Guid.Empty;

    private static string? Id(Guid? id) => id?.ToString("D").ToUpperInvariant();

    private static Guid? ReadGuid(SqliteDataReader row, int column) =>
        row.IsDBNull(column) ? null : Guid.Parse(row.GetString(column));
}
