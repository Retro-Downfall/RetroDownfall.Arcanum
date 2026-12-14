using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Core.Storage.Entities;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Infrastructure.Data.Covenant;

namespace RetroDownfall.Arcanum.Infrastructure.Repositories;

/// <summary>
/// The narrow turn-begin port: create a bound Session, or append one turn to an existing one.
/// </summary>
/// <remarks>
/// Two operations that used to be one. The legacy
/// <c>BeginAssistantReplyAsync(Guid?, string, string, CancellationToken)</c> created a Session whenever
/// the supplied ID did not resolve, which meant a stale or mistyped Session ID silently produced a new
/// conversation, and — once Campaign binding exists — a Campaign binding nobody resolved (§10.12).
///
/// <para>Here, begin requires an existing Session and rechecks Campaign existence and the immutable
/// binding <em>inside</em> the transaction that inserts the rows. Resolution happened earlier, so a
/// Campaign deleted in between must abort with zero Entry side effects rather than leave a placeholder
/// attached to something that no longer exists.</para>
/// </remarks>
public sealed partial class GrimoireRepository : ISessionTurnBeginStore
{
    public async ValueTask<Result<Guid>> CreateBoundSessionAsync(
        CanonicalCampaignContext campaign,
        string title,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(title);

        var created = await CreateBoundSessionCoreAsync(campaign, TruncateTitle(title), cancellationToken).ConfigureAwait(false);

        return created.IsFailure ? created.Error : Result<Guid>.Success(created.Value.Id);
    }

    public ValueTask<Result<Session>> CreateNamedSessionAsync(
        CanonicalCampaignContext campaign,
        string? title,
        CancellationToken cancellationToken) =>
        CreateBoundSessionCoreAsync(campaign, string.IsNullOrWhiteSpace(title) ? null : title.Trim(), cancellationToken);

    private async ValueTask<Result<Session>> CreateBoundSessionCoreAsync(
        CanonicalCampaignContext campaign,
        string? title,
        CancellationToken cancellationToken)
    {
        Guid sessionId = Guid.NewGuid();

        DateTimeOffset now = DateTimeOffset.UtcNow;

        await using IDbContextTransaction transaction = await _db.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        try
        {
            if (campaign.IsCampaignBound)
            {
                Result exists = await RequireCampaignAsync(campaign.CampaignId!.Value, cancellationToken)
                    .ConfigureAwait(false);

                if (exists.IsFailure)
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);

                    return exists.Error;
                }
            }

            Session session = new()
            {
                Id = sessionId,
                CampaignId = campaign.CampaignId,
                CreatedAt = now,
                UpdatedAt = now,
                Status = "active",
                Title = title,
                UnsummarizedEntryCount = 0,
            };

            _ = _db.Sessions.Add(session);

            await SqliteBusyRetry.ExecuteAsync(
                () => _db.SaveChangesAsync(cancellationToken),
                cancellationToken).ConfigureAwait(false);

            // The binding row and its Session commit together. A Session that briefly existed without
            // one would be readable by a concurrent turn as an integrity failure, and by the backfill
            // as a legacy Session needing resolution.
            await InsertBindingAsync(sessionId, campaign, now, cancellationToken).ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return Result<Session>.Success(session);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

            _logger.LogWarning(exception, "A bound Session could not be created.");

            return new Error(ErrorCodes.Grimoire.WriteFailed, "The session could not be created.");
        }
    }

    public ValueTask<Result<AssistantReplyBeginReceipt>> BeginAssistantReplyAsync(
        Guid existingSessionId,
        CanonicalCampaignContext campaign,
        string prompt,
        string model,
        CancellationToken cancellationToken) =>
        BeginAssistantReplyCoreAsync(existingSessionId, campaign, prompt, model, null, cancellationToken);

    public ValueTask<Result<AssistantReplyBeginReceipt>> BeginAssistantReplyFromInputAsync(
        Guid existingSessionId,
        CanonicalCampaignContext campaign,
        string prompt,
        string model,
        SessionInputConsumption input,
        CancellationToken cancellationToken) =>
        BeginAssistantReplyCoreAsync(existingSessionId, campaign, prompt, model, input, cancellationToken);

    private async ValueTask<Result<AssistantReplyBeginReceipt>> BeginAssistantReplyCoreAsync(
        Guid existingSessionId,
        CanonicalCampaignContext campaign,
        string prompt,
        string model,
        SessionInputConsumption? input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        ArgumentNullException.ThrowIfNull(model);

        if (existingSessionId == Guid.Empty)
        {
            return new Error(ErrorCodes.Session.NotFound, "Session not found.");
        }

        using IDisposable writeLock = await SessionEntryPersistence
            .AcquireWriteLockAsync(existingSessionId, cancellationToken)
            .ConfigureAwait(false);

        await using IDbContextTransaction transaction = await _db.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        try
        {
            Result<SessionCampaignBinding> binding = await RequireMatchingBindingAsync(
                existingSessionId,
                campaign,
                cancellationToken).ConfigureAwait(false);

            if (binding.IsFailure)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);

                return binding.Error;
            }

            int entryCount = await _entryPersistence
                .GetEntryCountAsync(existingSessionId, cancellationToken)
                .ConfigureAwait(false);

            Error? limit = SessionEntryPersistence.CheckEntryLimits(
                entryCount,
                entriesToAdd: 2,
                GetSessionSettings(),
                prompt,
                string.Empty);

            if (limit is { } exceeded)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);

                return exceeded;
            }

            Guid userEntryId = Guid.NewGuid();

            Guid assistantEntryId = Guid.NewGuid();

            DateTimeOffset now = DateTimeOffset.UtcNow;

            long turnSequence = await _entryPersistence
                .ReserveSequenceRangeAsync(existingSessionId, count: 2, cancellationToken)
                .ConfigureAwait(false);

            await _entryPersistence.InsertEntriesAsync(
                [
                    new Entry
                    {
                        Id = userEntryId,
                        SessionId = existingSessionId,
                        Role = MessageRole.User,
                        Content = prompt,
                        ModelUsed = model,
                        CreatedAt = now,
                        Sequence = turnSequence,
                    },
                    new Entry
                    {
                        Id = assistantEntryId,
                        SessionId = existingSessionId,
                        Role = MessageRole.Assistant,
                        Content = string.Empty,
                        ModelUsed = model,
                        CreatedAt = now,
                        Sequence = turnSequence + 1L,
                    },
                ],
                cancellationToken).ConfigureAwait(false);

            if (input is not null)
            {
                var sqlite = (SqliteTransaction)transaction.GetDbTransaction();

                Result consumed = await ConsumeSessionInputWithinAsync(sqlite.Connection!, sqlite, input, existingSessionId,
                    userEntryId, prompt, cancellationToken).ConfigureAwait(false);

                if (consumed.IsFailure)
                {
                    return consumed.Error;
                }
            }

            await _entryPersistence
                .BumpSessionUpdatedAtAsync(existingSessionId, now, cancellationToken)
                .ConfigureAwait(false);

            await _entryPersistence
                .IncrementUnsummarizedEntryCountIfKnownAsync(existingSessionId, 2, cancellationToken)
                .ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return Result<AssistantReplyBeginReceipt>.Success(
                new AssistantReplyBeginReceipt(
                    existingSessionId,
                    userEntryId,
                    assistantEntryId,
                    new SessionTurnInputPreflight(
                        existingSessionId,
                        binding.Value,
                        // The watermark the turn planned against. Inserting the two rows above advances
                        // the live count immediately, so this echoed value is the only record of it.
                        turnSequence - 1,
                        TaintedArtifactCount: 0)));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

            _logger.LogWarning(
                exception,
                "Assistant begin failed for session {SessionId}; no entries were written.",
                existingSessionId);

            return new Error(ErrorCodes.Grimoire.WriteFailed, "The conversation turn could not be started.");
        }
    }

    private Task<Result> ConsumeSessionInputWithinAsync(SqliteConnection connection, SqliteTransaction transaction,
        SessionInputConsumption input, Guid sessionId, Guid userEntryId, string prompt, CancellationToken cancellationToken) =>
        SessionInputStore.ConsumeWithinAsync(connection, transaction, input, sessionId, userEntryId, prompt,
            _inputBoot.BootId, cancellationToken);

    /// <summary>
    /// Proves the Session exists, its binding matches the canonical context, and the Campaign is live.
    /// </summary>
    private async Task<Result<SessionCampaignBinding>> RequireMatchingBindingAsync(
        Guid sessionId,
        CanonicalCampaignContext campaign,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = await GrimoireSqlCommandFactory.CreateAsync(
            _db,
            """
            SELECT b.BindingKindCode,
                   b.CampaignId
            FROM session_campaign_bindings AS b
            WHERE b.SessionId = $sessionId;
            """,
            cancellationToken).ConfigureAwait(false);

        // session_campaign_bindings.SessionId is declared REFERENCES "Sessions"("Id") and foreign keys
        // are set and verified on every connection this context opens, so the column holds exactly what
        // the parent holds - and the parent is written by the object-relational writer, which the SQLite
        // value binder renders uppercase unconditionally. A bare ToString() here was refused by the
        // foreign key outright.
        _ = command.Parameters.AddWithValue("$sessionId", sessionId.ToString("D").ToUpperInvariant());

        SessionCampaignBinding? stored = null;

        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                stored = null;
            }
            else
            {
                long kindCode = reader.GetInt64(0);

                if (kindCode is < 1 or > 3)
                {
                    return new Error(
                        ErrorCodes.Covenant.IntegrityFailure,
                        "This Session's Campaign binding is malformed.");
                }

                stored = SessionCampaignBinding.Create(
                    (SessionCampaignBindingKind)kindCode,
                    reader.IsDBNull(1) ? null : Guid.Parse(reader.GetString(1)));
            }
        }

        if (stored is null)
        {
            bool exists = await SessionExistsCoreAsync(sessionId, cancellationToken).ConfigureAwait(false);

            return exists
                ? SessionCampaignBindingErrors.NoBinding
                : new Error(ErrorCodes.Session.NotFound, "Session not found.");
        }

        SessionCampaignBinding required = stored.Value;

        if (required.Kind is SessionCampaignBindingKind.LegacyUnresolved)
        {
            return new Error(
                ErrorCodes.Session.CampaignBindingRequired,
                "This Session predates immutable Campaign binding and must be resolved before it can be used.");
        }

        if (required.Kind != campaign.Binding.Kind || required.CampaignId != campaign.CampaignId)
        {
            return new Error(
                ErrorCodes.Covenant.CampaignBindingConflict,
                "This Session's immutable Campaign binding does not match the resolved Campaign.");
        }

        if (campaign.IsCampaignBound)
        {
            Result live = await RequireCampaignAsync(campaign.CampaignId!.Value, cancellationToken)
                .ConfigureAwait(false);

            if (live.IsFailure)
            {
                return live.Error;
            }
        }

        return Result<SessionCampaignBinding>.Success(required);
    }

    private async Task<Result> RequireCampaignAsync(Guid campaignId, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = await GrimoireSqlCommandFactory.CreateAsync(
            _db,
            """
            SELECT 1
            FROM "Campaigns"
            WHERE "Id" = $campaignId
            LIMIT 1;
            """,
            cancellationToken).ConfigureAwait(false);

        GrimoireEntitySql.AddParameter(
            command,
            "$campaignId",
            GrimoireEntitySql.Format(campaignId));

        object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

        bool live = value is not null and not DBNull;

        return live
            ? Result.Success()
            : Result.Failure(
                new Error(ErrorCodes.Campaign.NotFound, "No campaign exists with that identifier."));
    }

    private async Task InsertBindingAsync(
        Guid sessionId,
        CanonicalCampaignContext campaign,
        DateTimeOffset boundAtUtc,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = await GrimoireSqlCommandFactory.CreateAsync(
            _db,
            """
            INSERT INTO session_campaign_bindings (SessionId, BindingKindCode, CampaignId, BoundAtUtc)
            VALUES ($sessionId, $kindCode, $campaignId, $boundAtUtc);
            """,
            cancellationToken).ConfigureAwait(false);

        // The narrow, false-by-default authority session_campaign_bindings_guard_insert demands, and the
        // same one CoreGrimoireSchemaDataInitializer opens for its own writes to this table. It begins
        // FALSE on every connection so that direct SQL cannot fabricate Campaign authority for a Session;
        // this method is the writer the schema means to allow, and it was refused with the rest because
        // it never opened the scope. That is a separate defect from the spelling below - it would have
        // refused a canonical write just as firmly - and both had to be true for a Session to be created.
        using CovenantSqliteAuthorizationScope scope = CovenantSqliteConnectionInitializer.Instance
            .Authorize(command.Connection!, CovenantSqliteAuthorizationKind.SessionBindingWrite);

        // session_campaign_bindings.SessionId is declared REFERENCES "Sessions"("Id") and foreign keys
        // are set and verified on every connection this context opens, so the column holds exactly what
        // the parent holds - and the parent is written by the object-relational writer, which the SQLite
        // value binder renders uppercase unconditionally. A bare ToString() here was refused by the
        // foreign key outright.
        _ = command.Parameters.AddWithValue("$sessionId", sessionId.ToString("D").ToUpperInvariant());

        _ = command.Parameters.AddWithValue("$kindCode", (long)campaign.Binding.Kind);

        // session_campaign_bindings.CampaignId carries no foreign key by design - it is the historical
        // authority identity, so a Campaign deletion can clear its own row without rewriting the durable
        // fact that this Session was bound to that Campaign - and nothing therefore forced this writer to
        // agree with CoreGrimoireSchemaDataInitializer, which canonicalizes the same column. A bare
        // ToString() here made the table hold two spellings of one Campaign, and SagaMemoryScopeClassifier
        // copied whichever it found straight into saga_memories.CampaignId, so Campaign-scoped recall
        // returned only the rows whose binding came from this writer. Recall no longer depends on this
        // line - the classifier canonicalizes the identity it hands on - but this column has an exact
        // reader of its own: a Campaign memory reset selects the Sessions whose extraction watermarks it
        // must clear by comparing it, and a minority-spelled binding is omitted from that selection.
        _ = command.Parameters.AddWithValue(
            "$campaignId",
            campaign.CampaignId is { } id ? id.ToString("D").ToUpperInvariant() : DBNull.Value);

        _ = command.Parameters.AddWithValue(
            "$boundAtUtc",
            UtcInstantText.Format(boundAtUtc));

        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
