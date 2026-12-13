using RetroDownfall.Arcanum.Infrastructure.Data.MemoryEvaluation;
using RetroDownfall.Arcanum.Core.Intelligence.MemoryDelegation;
using RetroDownfall.Arcanum.Core.ProvingGrounds.MemoryEvaluation;
using System.Data;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.DataLifecycle;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Sanctum;
using RetroDownfall.Arcanum.Core.Serialization;
using RetroDownfall.Arcanum.Core.Workspaces;
using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Infrastructure.Data.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Data.LongRest;
using RetroDownfall.Arcanum.Infrastructure.Tower;

namespace RetroDownfall.Arcanum.Infrastructure.Repositories;

public sealed class CampaignRepository : ICampaignRepository
{
    private readonly IMemoryDelegationMutationBarrier? _memoryDelegation;

    private readonly CampaignRootRegistration? _rootRegistration;

    private const int DefaultListLimit = 100;

    private const int ImmediateTransactionTimeoutSeconds = 1;

    private const int ImmediateTransactionBusyTimeoutMilliseconds =
        ImmediateTransactionTimeoutSeconds * 1000;

    private readonly ArcanumDbContext _db;

    private readonly ILogger<CampaignRepository> _logger;

    private readonly IOptionsSnapshot<ArcanumSettings> _arcOptions;

    private readonly ICovenantLabeledArtifactTransactionGuard _labeledArtifactGuard;

    internal Func<CancellationToken, Task>? AfterImmediateTransactionBeganForTesting { get; set; }

    internal Func<int, Exception, CancellationToken, ValueTask>? RetryingForTesting { get; set; }

    public CampaignRepository(
        ArcanumDbContext db,
        ILogger<CampaignRepository> logger,
        IOptionsSnapshot<ArcanumSettings> arcOptions,
        ICovenantLabeledArtifactGuard labeledArtifactGuard,
        IMemoryDelegationMutationBarrier? memoryDelegation = null)
        : this(db, logger, arcOptions, labeledArtifactGuard, memoryDelegation, rootRegistration: null)
    {
    }

    internal CampaignRepository(
        ArcanumDbContext db,
        ILogger<CampaignRepository> logger,
        IOptionsSnapshot<ArcanumSettings> arcOptions,
        ICovenantLabeledArtifactGuard labeledArtifactGuard,
        IMemoryDelegationMutationBarrier? memoryDelegation,
        CampaignRootRegistration? rootRegistration)
    {
        _memoryDelegation = memoryDelegation;

        _rootRegistration = rootRegistration;

        _db = db;

        _logger = logger;

        _arcOptions = arcOptions;

        _labeledArtifactGuard = labeledArtifactGuard as ICovenantLabeledArtifactTransactionGuard
            ?? throw new ArgumentException("Campaign deletion requires the transaction-bound labelled-artifact guard.", nameof(labeledArtifactGuard));
    }

    public async Task<Campaign?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await ReadSingleAsync(
            $"SELECT {GrimoireEntitySql.CampaignColumns} FROM \"Campaigns\" WHERE \"Id\" = $id LIMIT 1;",
            command => GrimoireEntitySql.AddParameter(command, "$id", GrimoireEntitySql.Format(id)),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The Campaign registered at <paramref name="path"/>: the row holding exactly that spelling when there is one, otherwise the row that
    /// names the same path under another spelling (a trailing separator, or the case of the name on a platform whose file systems fold
    /// case). The same registration spelled two ways is one registration, which is what makes this the duplicate check registration asks.
    /// </summary>
    public async Task<Campaign?> GetByPathAsync(string path, CancellationToken cancellationToken = default)
    {
        string normalized;

        try
        {
            normalized = Path.GetFullPath(path.Trim());
        }
        catch (Exception)
        {
            return null;
        }

        Campaign? exact = await ReadSingleAsync(
            $"SELECT {GrimoireEntitySql.CampaignColumns} FROM \"Campaigns\" WHERE \"Path\" = $path LIMIT 1;",
            command => GrimoireEntitySql.AddParameter(command, "$path", normalized),
            cancellationToken).ConfigureAwait(false);

        if (exact is not null)
        {
            return exact;
        }

        List<Guid> equivalent = await FindEquivalentPathIdsAsync(normalized, cancellationToken).ConfigureAwait(false);

        return await ReadGoverningAsync(equivalent, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The registered Campaign whose root is <paramref name="path"/> or one of its ancestors; the deepest wins, and when several rows name
    /// the same directory the one whose Sanctum is strictest governs it.
    /// </summary>
    /// <remarks>
    /// Containment is decided by <see cref="CampaignRootContainment"/> over the registered roots, not by SQL text matching, because the
    /// directory the operating system reports and the root an operator typed can be one directory spelled differently (a symbolic link, a
    /// case variant, another Unicode normalisation form). There is no prefix predicate, no limit on how many components deep the directory
    /// is, and the Campaign table is small enough that reading each registered root costs less than a missed Sanctum.
    /// </remarks>
    public Task<Campaign?> GetByContainedPathAsync(string path, CancellationToken cancellationToken = default) =>
        ReadContainingAsync(CampaignRootContainment.TryCreate(path), cancellationToken);

    /// <summary>
    /// The registered Campaign whose root the text of <paramref name="path"/> places it under: the same rule as
    /// <see cref="GetByContainedPathAsync"/> (the deepest root wins, the strictest Sanctum governs a directory registered more than once), over
    /// the path as it is spelled, so no link in the path is followed.
    /// </summary>
    public Task<Campaign?> GetBySpelledPathAsync(string path, CancellationToken cancellationToken = default) =>
        ReadContainingAsync(CampaignRootContainment.TryCreate(path, followLinks: false), cancellationToken);

    private async Task<Campaign?> ReadContainingAsync(CampaignRootContainment? containment, CancellationToken cancellationToken)
    {
        if (containment is null)
        {
            return null;
        }

        List<RegisteredRoot> roots = await ReadRegisteredRootsAsync(cancellationToken).ConfigureAwait(false);

        int deepest = int.MaxValue;

        List<Guid> governing = [];

        foreach (RegisteredRoot root in roots)
        {
            if (containment.DepthBelow(root.Path) is not { } depth || depth > deepest)
            {
                continue;
            }

            if (depth < deepest)
            {
                deepest = depth;

                governing.Clear();
            }

            governing.Add(root.Id);
        }

        return await ReadGoverningAsync(governing, cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct RegisteredRoot(Guid Id, string Path);

    private async Task<List<RegisteredRoot>> ReadRegisteredRootsAsync(CancellationToken cancellationToken)
    {
        await using SqliteCommand command = await GrimoireSqlCommandFactory.CreateAsync(
            _db,
            "SELECT \"Id\", \"Path\" FROM \"Campaigns\";",
            cancellationToken).ConfigureAwait(false);

        await using SqliteDataReader reader = await command
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);

        List<RegisteredRoot> roots = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            roots.Add(new RegisteredRoot(Guid.Parse(reader.GetString(0)), reader.GetString(1)));
        }

        return roots;
    }

    private async Task<List<Guid>> FindEquivalentPathIdsAsync(string path, CancellationToken cancellationToken)
    {
        List<RegisteredRoot> roots = await ReadRegisteredRootsAsync(cancellationToken).ConfigureAwait(false);

        return
        [
            .. roots
                .Where(root => CampaignRootContainment.SameText(root.Path, path))
                .Select(static root => root.Id),
        ];
    }

    /// <summary>
    /// The Campaign among <paramref name="ids"/> whose Sanctum is strictest, a Sanctum that cannot be read ranking above all others so
    /// the caller refuses rather than guesses. Equal rows are ordered by identifier so the choice never depends on table order.
    /// </summary>
    private async Task<Campaign?> ReadGoverningAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return null;
        }

        if (ids.Count == 1)
        {
            return await GetByIdAsync(ids[0], cancellationToken).ConfigureAwait(false);
        }

        Campaign? best = null;

        SanctumStrictness bestStrictness = SanctumStrictness.Disabled;

        foreach (Guid id in ids.Order())
        {
            Campaign? candidate = await GetByIdAsync(id, cancellationToken).ConfigureAwait(false);

            if (candidate is null)
            {
                continue;
            }

            SanctumStrictness strictness = GetSanctumStrictness(candidate);

            if (best is null || strictness > bestStrictness)
            {
                best = candidate;

                bestStrictness = strictness;
            }
        }

        return best;
    }

    public async Task<Campaign?> GetByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        string nameLower = name.Trim().ToLowerInvariant();

        return await ReadSingleAsync(
            $"SELECT {GrimoireEntitySql.CampaignColumns} FROM \"Campaigns\" WHERE \"NameLower\" = $name LIMIT 1;",
            command => GrimoireEntitySql.AddParameter(command, "$name", nameLower),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ListPageResult<Campaign>> ListAsync(
        WorkspaceType? typeFilter,
        int? limit = null,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        int pageSize = ArcanumSettingClamps.ListQueryLimit(limit ?? DefaultListLimit);

        int skip = Math.Max(0, offset);

        List<Campaign> page;

        if (typeFilter is { } type)
        {
            page = await ReadManyAsync(
                $"""
                SELECT {GrimoireEntitySql.CampaignColumns}
                FROM "Campaigns"
                WHERE "Type" = $type
                ORDER BY "Name"
                LIMIT $take OFFSET $skip;
                """,
                command =>
                {
                    GrimoireEntitySql.AddParameter(command, "$type", (int)type);
                    GrimoireEntitySql.AddParameter(command, "$take", pageSize + 1);
                    GrimoireEntitySql.AddParameter(command, "$skip", skip);
                },
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            page = await ReadManyAsync(
                $"""
                SELECT {GrimoireEntitySql.CampaignColumns}
                FROM "Campaigns"
                ORDER BY "Name"
                LIMIT $take OFFSET $skip;
                """,
                command =>
                {
                    GrimoireEntitySql.AddParameter(command, "$take", pageSize + 1);
                    GrimoireEntitySql.AddParameter(command, "$skip", skip);
                },
                cancellationToken).ConfigureAwait(false);
        }

        bool hasMore = page.Count > pageSize;

        if (hasMore)
        {
            page = page.Take(pageSize).ToList();
        }

        int? nextOffset = hasMore ? skip + pageSize : null;

        return new ListPageResult<Campaign>(page.ToArray(), hasMore, nextOffset);
    }

    public Task<Result<Campaign>> AddAsync(
        Campaign campaign,
        CancellationToken cancellationToken = default) =>
        WriteRegistrationAsync(campaign, recoverLegacyRoot: false, cancellationToken);

    internal Task<Result<Campaign>> RegisterLegacyRootAsync(Campaign campaign, CancellationToken cancellationToken) =>
        _rootRegistration is null
            ? Task.FromResult(Result<Campaign>.Failure(CampaignRootRegistration.ExistingCampaign))
            : WriteRegistrationAsync(campaign, recoverLegacyRoot: true, cancellationToken);

    private async Task<Result<Campaign>> WriteRegistrationAsync(
        Campaign campaign,
        bool recoverLegacyRoot,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        int rootDepth = 0;

        using SafeFileHandle? root = _rootRegistration is null
            ? null
            : PhysicalCampaignRootOpener.OpenDirectory(campaign.Path, out rootDepth);

        if (_rootRegistration is not null && root is null)
        {
            return CampaignRootRegistration.InvalidRoot;
        }

        if (_db.Database.GetDbConnection() is not SqliteConnection connection)
        {
            throw new InvalidOperationException("Campaign persistence requires a SQLite connection.");
        }

        bool openedHere = connection.State != ConnectionState.Open;

        int originalTimeout = connection.DefaultTimeout;

        connection.DefaultTimeout = originalTimeout <= 0
            ? ImmediateTransactionTimeoutSeconds
            : Math.Min(originalTimeout, ImmediateTransactionTimeoutSeconds);

        int? originalBusyTimeout = null;

        try
        {
            return await SqliteBusyRetry.ExecuteAsync(
                async () =>
                {
                    if (connection.State == ConnectionState.Broken)
                    {
                        await connection.CloseAsync().ConfigureAwait(false);
                    }

                    if (connection.State != ConnectionState.Open)
                    {
                        await _db.Database
                            .OpenConnectionAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (originalBusyTimeout is null)
                    {
                        originalBusyTimeout = ReadBusyTimeout(connection, cancellationToken);

                        SetBusyTimeout(
                            connection,
                            ImmediateTransactionBusyTimeoutMilliseconds,
                            cancellationToken);
                    }

                    if (_rootRegistration is not null)
                    {
                        if (recoverLegacyRoot)
                        {
                            Result eligible = await CampaignRootRegistration
                                .CheckLegacyRootAsync(connection, transaction: null, campaign, cancellationToken)
                                .ConfigureAwait(false);

                            if (eligible.IsFailure)
                            {
                                return Result<Campaign>.Failure(eligible.Error);
                            }
                        }

                        Result key = await _rootRegistration
                            .EnsureKeyAsync(connection, cancellationToken)
                            .ConfigureAwait(false);

                        if (key.IsFailure)
                        {
                            return Result<Campaign>.Failure(key.Error);
                        }
                    }

                    return await AddWithinImmediateTransactionAsync(
                        connection,
                        campaign,
                        root,
                        rootDepth,
                        recoverLegacyRoot,
                        cancellationToken).ConfigureAwait(false);
                },
                cancellationToken,
                RetryingForTesting).ConfigureAwait(false);
        }
        finally
        {
            if (originalBusyTimeout is { } busyTimeout
                && connection.State == ConnectionState.Open)
            {
                SetBusyTimeout(connection, busyTimeout, CancellationToken.None);
            }

            connection.DefaultTimeout = originalTimeout;

            if (openedHere && connection.State != ConnectionState.Closed)
            {
                await _db.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<Result<Campaign>> AddWithinImmediateTransactionAsync(
        SqliteConnection connection,
        Campaign campaign,
        SafeFileHandle? root,
        int rootDepth,
        bool recoverLegacyRoot,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await using SqliteTransaction sqliteTransaction =
            connection.BeginTransaction(deferred: false);

        await using IDbContextTransaction efTransaction =
            await _db.Database
                .UseTransactionAsync(sqliteTransaction, cancellationToken)
                .ConfigureAwait(false)
            ?? throw new InvalidOperationException("EF could not attach the SQLite campaign transaction.");

        bool committed = false;

        bool commitStarted = false;

        try
        {
            if (AfterImmediateTransactionBeganForTesting is { } afterTransactionBegan)
            {
                await afterTransactionBegan(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (recoverLegacyRoot)
            {
                Result eligible = await CampaignRootRegistration
                    .CheckLegacyRootAsync(connection, sqliteTransaction, campaign, cancellationToken)
                    .ConfigureAwait(false);

                if (eligible.IsFailure)
                {
                    return Result<Campaign>.Failure(eligible.Error);
                }
            }
            else
            {
                campaign.NameLower = campaign.Name.Trim().ToLowerInvariant();

                // The unique index on Path compares bytes, so it cannot see alternate spellings of the same
                // directory. Preserve name-conflict precedence for an attempt that reuses both name and path.
                if (!await ExistsAsync(
                        "SELECT 1 FROM \"Campaigns\" WHERE \"NameLower\" = $value LIMIT 1;",
                        campaign.NameLower,
                        cancellationToken).ConfigureAwait(false)
                    && (await FindEquivalentPathIdsAsync(campaign.Path, cancellationToken).ConfigureAwait(false)).Count > 0)
                {
                    return Result<Campaign>.Failure(
                        new Error(ErrorCodes.Campaign.DuplicatePath, "A campaign with this path already exists."));
                }

                _db.Campaigns.Add(campaign);

                _ = await EfSaveChangesRetry
                    .ExecuteOnceAsync(_db, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (root is not null && _rootRegistration is not null)
            {
                Result registered = await _rootRegistration
                    .InsertAsync(connection, sqliteTransaction, campaign, root, rootDepth, recoverLegacyRoot, cancellationToken)
                    .ConfigureAwait(false);

                if (registered.IsFailure)
                {
                    await efTransaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

                    return Result<Campaign>.Failure(registered.Error);
                }
            }

            commitStarted = true;

            await efTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            committed = true;

            return Result<Campaign>.Success(campaign);
        }
        catch (Exception exception)
        {
            bool rolledBack = await TryRollbackAsync(efTransaction).ConfigureAwait(false);

            if (!rolledBack)
            {
                throw new InvalidOperationException(
                    commitStarted
                        ? "The campaign insert outcome is ambiguous because commit and rollback both failed."
                        : "The campaign insert outcome is ambiguous because the failed transaction could not be rolled back.",
                    exception);
            }

            // The unique indexes on NameLower and Path are the authority: the endpoint's pre-check is
            // check-then-act, so the loser of a concurrent registration lands here. That is an
            // ordinary domain outcome, not an infrastructure fault, and must not surface as a 500.
            if (IsUniqueConstraintViolation(exception))
            {
                if (_db.Entry(campaign).State != EntityState.Detached)
                {
                    _db.Entry(campaign).State = EntityState.Detached;
                }

                await efTransaction.DisposeAsync().ConfigureAwait(false);

                return await MapDuplicateCampaignAsync(campaign, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            if (!committed && _db.Entry(campaign).State != EntityState.Detached)
            {
                _db.Entry(campaign).State = EntityState.Detached;
            }
        }
    }

    public Task<Result<Campaign>> UpdateHeaderAsync(Campaign campaign, CancellationToken cancellationToken = default) =>
        UpdateFieldsAsync(
            campaign,
            $"""
            UPDATE "Campaigns" SET "Name" = $name, "NameLower" = $nameLower, "Type" = $type, "Description" = $description, "Settings" = $settings, "UpdatedAt" = $updatedAt
            WHERE "Id" = $id RETURNING {GrimoireEntitySql.CampaignColumns};
            """,
            command =>
            {
                GrimoireEntitySql.AddParameter(command, "$name", campaign.Name);

                GrimoireEntitySql.AddParameter(command, "$nameLower", campaign.Name.Trim().ToLowerInvariant());

                GrimoireEntitySql.AddParameter(command, "$type", (int)campaign.Type);

                GrimoireEntitySql.AddParameter(command, "$description", campaign.Description);

                GrimoireEntitySql.AddParameter(command, "$settings", campaign.Settings);
            },
            cancellationToken);

    public Task<Result<Campaign>> UpdateSettingsAsync(Campaign campaign, CancellationToken cancellationToken = default) =>
        UpdateFieldsAsync(
            campaign,
            $"""
            UPDATE "Campaigns" SET "Settings" = $settings, "UpdatedAt" = $updatedAt
            WHERE "Id" = $id RETURNING {GrimoireEntitySql.CampaignColumns};
            """,
            command =>
            {
                GrimoireEntitySql.AddParameter(command, "$settings", campaign.Settings);
            },
            cancellationToken);

    public Task<Result<Campaign>> UpdateSanctumAsync(Campaign campaign, CancellationToken cancellationToken = default) =>
        UpdateFieldsAsync(
            campaign,
            $"""
            UPDATE "Campaigns" SET "SanctumConfigJson" = $sanctumConfigJson, "UpdatedAt" = $updatedAt
            WHERE "Id" = $id RETURNING {GrimoireEntitySql.CampaignColumns};
            """,
            command =>
            {
                GrimoireEntitySql.AddParameter(command, "$sanctumConfigJson", campaign.SanctumConfigJson);
            },
            cancellationToken);

    public Task<Result<Campaign>> UpdateWorkspaceAsync(Campaign campaign, CancellationToken cancellationToken = default) =>
        UpdateFieldsAsync(
            campaign,
            $"""
            UPDATE "Campaigns" SET "Name" = $name, "NameLower" = $nameLower, "Type" = $type, "UpdatedAt" = $updatedAt
            WHERE "Id" = $id RETURNING {GrimoireEntitySql.CampaignColumns};
            """,
            command =>
            {
                GrimoireEntitySql.AddParameter(command, "$name", campaign.Name);

                GrimoireEntitySql.AddParameter(command, "$nameLower", campaign.Name.Trim().ToLowerInvariant());

                GrimoireEntitySql.AddParameter(command, "$type", (int)campaign.Type);
            },
            cancellationToken);

    private async Task<Result<Campaign>> UpdateFieldsAsync(
        Campaign campaign,
        string commandText,
        Action<SqliteCommand> bind,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SqliteBusyRetry.ExecuteAsync(
                async () =>
                {
                    await using SqliteCommand command = await GrimoireSqlCommandFactory.CreateAsync(
                        _db, commandText, cancellationToken).ConfigureAwait(false);

                    bind(command);

                    GrimoireEntitySql.AddParameter(command, "$id", GrimoireEntitySql.Format(campaign.Id));

                    GrimoireEntitySql.AddParameter(command, "$updatedAt", GrimoireEntitySql.Format(campaign.UpdatedAt));

                    await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                        ? Result<Campaign>.Success(GrimoireEntitySql.ReadCampaign(reader))
                        : Result<Campaign>.Failure(new Error(ErrorCodes.Campaign.NotFound, "Campaign was not found."));
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException exception) when (exception.SqliteExtendedErrorCode == 2067
            && exception.Message.Contains("Campaigns.NameLower", StringComparison.Ordinal))
        {
            return Result<Campaign>.Failure(
                new Error(ErrorCodes.Campaign.DuplicateName, "A campaign with this name already exists."));
        }
        finally
        {
            // A caller can pass an entity tracked by AddAsync. Do not let a later SaveChanges replay
            // its stale fields over this direct write, or retain a rejected rename as a pending write.
            foreach (var entry in _db.ChangeTracker.Entries<Campaign>().Where(entry => entry.Entity.Id == campaign.Id).ToArray())
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using MemoryDelegationMutation? memoryMutation = await _memoryDelegation.BeginOptionalAsync(cancellationToken).ConfigureAwait(false);

        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx =
            await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var transaction = tx.GetDbTransaction();

            Result unlabeled = await CampaignSummaryLifecycle.EnsureCampaignUnlabeledAsync(
                transaction.Connection!, transaction, id, _labeledArtifactGuard, cancellationToken).ConfigureAwait(false);

            if (unlabeled.IsFailure)
            {
                throw new LabeledArtifactRefusalException(unlabeled.Error);
            }

            using IDisposable ownerCleanup = CovenantSqliteConnectionInitializer.Instance.Authorize(
                (SqliteConnection)transaction.Connection!, CovenantSqliteAuthorizationKind.OwnerCleanup);

            _ = await MemoryEvaluationErasurePlan.ClearCampaignAsync(transaction.Connection!, transaction, id, cancellationToken).ConfigureAwait(false);

            _ = await LongRestLifecycle.ClearCampaignAsync(
                transaction.Connection!, transaction, id, cancellationToken).ConfigureAwait(false);

            _ = await CampaignSummaryLifecycle.ClearCampaignAsync(
                transaction.Connection!, transaction, id, removeOwner: true, cancellationToken).ConfigureAwait(false);

            await using SqliteCommand unbind = await GrimoireSqlCommandFactory.CreateAsync(
                _db,
                "UPDATE \"Sessions\" SET \"CampaignId\" = NULL WHERE \"CampaignId\" = $id;",
                cancellationToken).ConfigureAwait(false);
            GrimoireEntitySql.AddParameter(unbind, "$id", GrimoireEntitySql.Format(id));
            _ = await unbind.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await using SqliteCommand delete = await GrimoireSqlCommandFactory.CreateAsync(
                _db,
                "DELETE FROM \"Campaigns\" WHERE \"Id\" = $id;",
                cancellationToken).ConfigureAwait(false);
            GrimoireEntitySql.AddParameter(delete, "$id", GrimoireEntitySql.Format(id));
            int deleted = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

            return deleted > 0;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

            throw;
        }
    }

    public async Task<int> CountAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteCommand command = await GrimoireSqlCommandFactory.CreateAsync(
            _db,
            "SELECT COUNT(*) FROM \"Campaigns\";",
            cancellationToken).ConfigureAwait(false);
        object? count = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

        return Convert.ToInt32(count, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// True when <paramref name="exception"/> (or anything it wraps) is a SQLite uniqueness
    /// violation. <c>SqliteBusyRetry</c> deliberately matches only BUSY/LOCKED, so a constraint
    /// failure reaches the caller unretried.
    /// </summary>
    private static bool IsUniqueConstraintViolation(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite && sqlite.SqliteErrorCode == 19) // SQLITE_CONSTRAINT
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Re-reads the conflicting row after a uniqueness violation and returns the domain error the
    /// endpoint's pre-check would have produced had it won the race.
    /// </summary>
    private async Task<Result<Campaign>> MapDuplicateCampaignAsync(
        Campaign campaign,
        CancellationToken cancellationToken)
    {
        string nameLower = campaign.Name.Trim().ToLowerInvariant();

        bool nameTaken = await ExistsAsync(
            "SELECT 1 FROM \"Campaigns\" WHERE \"NameLower\" = $value LIMIT 1;",
            nameLower,
            cancellationToken).ConfigureAwait(false);

        if (nameTaken)
        {
            return Result<Campaign>.Failure(
                new Error("Campaign.DuplicateName", "A campaign with this name already exists."));
        }

        bool pathTaken = await ExistsAsync(
            "SELECT 1 FROM \"Campaigns\" WHERE \"Path\" = $value LIMIT 1;",
            campaign.Path,
            cancellationToken).ConfigureAwait(false);

        if (pathTaken)
        {
            return Result<Campaign>.Failure(
                new Error("Campaign.DuplicatePath", "A campaign with this path already exists."));
        }

        return Result<Campaign>.Failure(
            new Error("Campaign.DuplicateName", "A campaign with this name or path already exists."));
    }

    private async Task<bool> ExistsAsync(
        string commandText,
        object value,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = await GrimoireSqlCommandFactory.CreateAsync(
            _db,
            commandText,
            cancellationToken).ConfigureAwait(false);
        GrimoireEntitySql.AddParameter(command, "$value", value);

        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private async Task<Campaign?> ReadSingleAsync(
        string commandText,
        Action<SqliteCommand> bind,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = await GrimoireSqlCommandFactory.CreateAsync(
            _db,
            commandText,
            cancellationToken).ConfigureAwait(false);
        bind(command);
        await using SqliteDataReader reader = await command
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);

        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? GrimoireEntitySql.ReadCampaign(reader)
            : null;
    }

    private async Task<List<Campaign>> ReadManyAsync(
        string commandText,
        Action<SqliteCommand> bind,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = await GrimoireSqlCommandFactory.CreateAsync(
            _db,
            commandText,
            cancellationToken).ConfigureAwait(false);
        bind(command);
        await using SqliteDataReader reader = await command
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        List<Campaign> campaigns = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            campaigns.Add(GrimoireEntitySql.ReadCampaign(reader));
        }

        return campaigns;
    }

    private static async Task<bool> TryRollbackAsync(IDbContextTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

            return true;
        }
        catch (Exception exception) when (
            exception is SqliteException
                or InvalidOperationException
                or ObjectDisposedException)
        {
            return false;
        }
    }

    private static int ReadBusyTimeout(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using SqliteCommand command = connection.CreateCommand();

        command.CommandText = "PRAGMA busy_timeout;";

        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void SetBusyTimeout(
        SqliteConnection connection,
        int milliseconds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using SqliteCommand command = connection.CreateCommand();

        command.CommandText = SqlitePragmaStatementFactory.BusyTimeout(milliseconds);

        _ = command.ExecuteNonQuery();
    }

    public static CampaignSettings DeserializeSettings(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return CampaignSettings.CreateDefault();
        }

        return JsonSerializer.Deserialize(json, ArcanumCoreJsonContext.Default.CampaignSettings)
            ?? CampaignSettings.CreateDefault();
    }

    public static string SerializeSettings(CampaignSettings settings) =>
        JsonSerializer.Serialize(settings, ArcanumCoreJsonContext.Default.CampaignSettings);

    public static SanctumConfig GetSanctumConfig(Campaign campaign) =>
        DeserializeSanctumConfig(campaign.SanctumConfigJson);

    /// <summary>
    /// How tightly the Campaign's Sanctum binds. A configuration that cannot be read is <see cref="SanctumStrictness.Unreadable"/>, never
    /// disabled: whether it was switched on is unknowable, so a caller refuses instead of running without it.
    /// </summary>
    public static SanctumStrictness GetSanctumStrictness(Campaign campaign)
    {
        ArgumentNullException.ThrowIfNull(campaign);

        try
        {
            return SanctumStrictnessPolicy.Of(GetSanctumConfig(campaign));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return SanctumStrictness.Unreadable;
        }
    }

    public static void SetSanctumConfig(Campaign campaign, SanctumConfig config) =>
        campaign.SanctumConfigJson = SerializeSanctumConfig(config);

    public static SanctumConfig DefaultSanctumConfig() => new();

    public static SanctumConfig DeserializeSanctumConfig(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "{}")
        {
            return DefaultSanctumConfig();
        }

        return JsonSerializer.Deserialize(json, ArcanumCoreJsonContext.Default.SanctumConfig)
            ?? DefaultSanctumConfig();
    }

    public static string SerializeSanctumConfig(SanctumConfig config) =>
        JsonSerializer.Serialize(config, ArcanumCoreJsonContext.Default.SanctumConfig);
}
