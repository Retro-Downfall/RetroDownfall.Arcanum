using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Infrastructure.Tower;

namespace RetroDownfall.Arcanum.Infrastructure.Repositories;

internal sealed class CampaignRootRegistration(
    ICampaignRootIdentityKeyCreator keys,
    PhysicalCampaignRootOpener opener)
{
    internal static Error InvalidRoot => new(
        ErrorCodes.Campaign.InvalidPath,
        "The Campaign root must be an accessible physical directory with no symbolic links or reparse points in its path.");

    internal static Error ExistingCampaign => new(
        ErrorCodes.Campaign.DuplicateName, "A workspace with this name is already registered.");

    private static Error MarkerStateUnresolved => new(
        ErrorCodes.Campaign.PathIdentityRequired,
        "The Campaign has unresolved root marker evidence. Complete marker recovery before registering its root.");

    internal Task<Result> EnsureKeyAsync(SqliteConnection connection, CancellationToken cancellationToken) =>
        CampaignRootIdentityKeyRegistration.EnsureKeyForRegistrationAsync(connection, keys, cancellationToken);

    internal static async Task<Result> CheckLegacyRootAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Campaign campaign,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();

        command.Transaction = transaction;

        command.CommandText = """
            SELECT EXISTS (
                SELECT 1 FROM campaign_path_identities WHERE CampaignId = $campaignId),
                EXISTS (
                SELECT 1 FROM campaign_path_marker_intents
                WHERE (CampaignId IN ($campaignId, $markerCampaignId) OR TargetDisplayPath = $path)
                  AND (PhaseCode NOT IN (12, 13, 16) OR PriorRevision > 0
                       OR (IntentKindCode = 1 AND PhaseCode = 12)))
            FROM "Campaigns"
            WHERE "Id" = $campaignId AND "Name" = $name AND "Path" = $path AND "Type" = $type;
            """;

        _ = command.Parameters.AddWithValue("$campaignId", campaign.Id);

        _ = command.Parameters.AddWithValue("$markerCampaignId", campaign.Id.ToString("D"));

        _ = command.Parameters.AddWithValue("$name", campaign.Name);

        _ = command.Parameters.AddWithValue("$path", campaign.Path);

        _ = command.Parameters.AddWithValue("$type", (int)campaign.Type);

        await using SqliteDataReader row = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (!await row.ReadAsync(cancellationToken).ConfigureAwait(false) || row.GetBoolean(0))
        {
            return Result.Failure(ExistingCampaign);
        }

        return row.GetBoolean(1) ? Result.Failure(MarkerStateUnresolved) : Result.Success();
    }

    internal async Task<Result> InsertAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Campaign campaign,
        SafeFileHandle root,
        int depth,
        bool recoverLegacyRoot,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The request retains the directory it opened before waiting for the key and write lock.
        // Reopen the named path from its volume root before publishing its identity.
        using SafeFileHandle? current = PhysicalCampaignRootOpener.OpenDirectory(campaign.Path, out _);

        if (current is null
            || !FileHandleIdentityInterop.TryGetHandleMetadata(root, out FileHandleMetadata original)
            || !FileHandleIdentityInterop.TryGetHandleMetadata(current, out FileHandleMetadata reopened)
            || original.Identity != reopened.Identity)
        {
            return Result.Failure(InvalidRoot);
        }

        if (recoverLegacyRoot && !opener.IsMarkerAbsent(current))
        {
            return Result.Failure(MarkerStateUnresolved);
        }

        if (opener.IdentifyOpenedDirectory(root) is not { } digest)
        {
            return Result.Failure(CampaignRootIdentityKeyRegistration.KeyUnavailableError);
        }

        await using SqliteCommand command = connection.CreateCommand();

        command.Transaction = transaction;

        command.CommandText = """
            INSERT INTO campaign_path_identities (
                CampaignId, PolicyVersion, Revision, DisplayPath, Depth, PhysicalIdentityDigest, UpdatedAtUtc, MarkerExpected)
            VALUES ($campaignId, $policyVersion, 1, $displayPath, $depth, $digest, $updatedAt, 0)
            ON CONFLICT (PhysicalIdentityDigest) DO NOTHING;
            """;

        _ = command.Parameters.AddWithValue("$campaignId", campaign.Id);

        _ = command.Parameters.AddWithValue("$policyVersion", (long)CampaignPathIdentityPolicy.Version);

        _ = command.Parameters.AddWithValue("$displayPath", campaign.Path);

        _ = command.Parameters.AddWithValue("$depth", depth);

        _ = command.Parameters.AddWithValue("$digest", digest.Bytes);

        _ = command.Parameters.AddWithValue("$updatedAt", UtcInstantText.Format(campaign.UpdatedAt));

        int inserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return inserted == 1
            ? Result.Success()
            : Result.Failure(new Error(
                ErrorCodes.Campaign.DuplicatePath, "Another Campaign already owns this physical directory."));
    }
}
