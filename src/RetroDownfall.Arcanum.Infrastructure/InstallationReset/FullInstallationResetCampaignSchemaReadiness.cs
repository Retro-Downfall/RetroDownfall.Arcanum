using System.Data;

using Microsoft.Data.Sqlite;

using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.Data.Schema;

namespace RetroDownfall.Arcanum.Infrastructure.InstallationReset;

/// <summary>
/// Proves the core tier is the exact shape this binary declares before a full installation reset
/// journals a single Campaign cleanup child.
/// </summary>
/// <remarks>
/// A read-only adapter over <see cref="GrimoireSchemaManifestInspector"/> and nothing else. It runs
/// no DDL, no DML, no mutating <c>PRAGMA</c>, no <c>grimoire_feature_schemas</c> update, and no table
/// rebuild — it is a gate, not an installer.
///
/// <para>An installation that predates the cleanup objects must be brought forward through ordinary
/// schema upgrade before beginning a reset. Authenticated checkpoints may finish on the exact Core43
/// catalog, or on the exact Core42 catalog when they predate markerless registration.</para>
///
/// <para>Every rejection collapses to one content-free failure. Naming the object that was missing
/// or drifted would turn a refusal into an oracle over the installed catalog, readable by anyone who
/// can trigger a reset attempt.</para>
/// </remarks>
internal sealed class FullInstallationResetCampaignSchemaReadiness
    : IFullInstallationResetCampaignSchemaReadiness
{

    private static readonly string[] Core44InboxObjects =
    [
        "inference_work_inboxes",
        "inference_work_messages",
        "idx_inference_work_inboxes_session",
    ];

    private static readonly Lazy<GrimoireSchemaObject[]> Core44Objects = new(() =>
        [.. GrimoireSchemaCatalog.CoreObjects.Where(static item => item.Name != "metamagic_records")]);

    private static readonly Lazy<GrimoireSchemaManifest> Core44ResetManifest = new(() =>
        BuildLegacyResetManifest(44, GrimoireSchemaVersionChains.Core44SourceFingerprint, Core44Objects.Value));

    private static readonly Lazy<GrimoireSchemaObject[]> Core43Objects = new(() =>
        [.. Core44Objects.Value.Where(
            static definition => !Core44InboxObjects.Contains(definition.Name, StringComparer.Ordinal))]);

    private static readonly Lazy<GrimoireSchemaManifest> Core43ResetManifest = new(() =>
        BuildLegacyResetManifest(43, GrimoireSchemaVersionChains.Core43SourceFingerprint, Core43Objects.Value));

    private static readonly Lazy<GrimoireSchemaManifest> Core42ResetManifest = new(BuildCore42Manifest);

    private readonly GrimoireSchemaManifestInspector _inspector;

    internal FullInstallationResetCampaignSchemaReadiness(
        GrimoireSchemaManifestInspector inspector) =>
        _inspector = inspector ?? throw new ArgumentNullException(nameof(inspector));

    /// <summary>
    /// Inspects the caller's already-open core connection and succeeds only for the complete exact
    /// current manifest.
    /// </summary>
    /// <remarks>
    /// Deliberately transaction-free. The coordinator holds one non-pooled core connection for the
    /// whole operation and opens its own immediate transaction later; a snapshot begun here would
    /// either be committed by a gate that has no business committing anything, or left open across
    /// the effects that follow.
    /// </remarks>
    public Task<Result> RequireExactAsync(
        SqliteConnection liveCoreConnection,
        CancellationToken cancellationToken) =>
        InspectAsync(liveCoreConnection, authenticatedResumeHasRecordedMarkerAbsence: null, cancellationToken);

    public Task<Result> RequireExactForAuthenticatedResumeAsync(
        SqliteConnection liveCoreConnection,
        bool hasRecordedMarkerAbsence,
        CancellationToken cancellationToken) =>
        InspectAsync(liveCoreConnection, hasRecordedMarkerAbsence, cancellationToken);

    private async Task<Result> InspectAsync(
        SqliteConnection liveCoreConnection,
        bool? authenticatedResumeHasRecordedMarkerAbsence,
        CancellationToken cancellationToken)
    {

        try
        {

            if (liveCoreConnection is null
                || liveCoreConnection.State != ConnectionState.Open)
            {

                return Unready();

            }

            GrimoireSchemaInspectionResult inspection = await _inspector.InspectAsync(
                liveCoreConnection,
                transaction: null,
                GrimoireSchemaManifests.Core,
                cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            if (IsProven(inspection)) return Result.Success();

            if (authenticatedResumeHasRecordedMarkerAbsence is not bool hasRecordedMarkerAbsence) return Unready();

            await using var added = liveCoreConnection.CreateCommand();

            added.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name = 'metamagic_records' COLLATE NOCASE";

            if ((long)(await added.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! != 0) return Unready();

            if (IsProven(await _inspector.InspectAsync(liveCoreConnection, null,
                    Core44ResetManifest.Value, cancellationToken).ConfigureAwait(false))) return Result.Success();

            if (!await Core44InboxObjectsAreAbsentAsync(liveCoreConnection, cancellationToken).ConfigureAwait(false))
            {
                return Unready();
            }

            GrimoireSchemaInspectionResult previous = await _inspector.InspectAsync(
                liveCoreConnection, transaction: null, Core43ResetManifest.Value, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            if (IsProven(previous)) return Result.Success();

            if (hasRecordedMarkerAbsence) return Unready();

            GrimoireSchemaInspectionResult legacy = await _inspector.InspectAsync(
                liveCoreConnection, transaction: null, Core42ResetManifest.Value, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            return IsProven(legacy) ? Result.Success() : Unready();

        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {

            throw;

        }
        catch (Exception exception) when (
            exception is SqliteException
                or InvalidOperationException
                or ObjectDisposedException
                or IOException
                or ArgumentException
                or NotSupportedException
                or OverflowException)
        {

            return Unready();

        }

    }

    private static bool IsProven(GrimoireSchemaInspectionResult inspection) =>
        inspection.IsValid && !string.IsNullOrEmpty(inspection.InstalledCatalogFingerprint);

    private static async Task<bool> Core44InboxObjectsAreAbsentAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        // Inspection ignores already-known objects from other catalog shapes. An authenticated
        // legacy resume must also prove that this later Core transition left none of its objects.
        using SqliteCommand command = connection.CreateCommand();

        command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_schema WHERE name COLLATE NOCASE IN ($inbox, $messages, $index));";

        command.Parameters.AddWithValue("$inbox", Core44InboxObjects[0]);

        command.Parameters.AddWithValue("$messages", Core44InboxObjects[1]);

        command.Parameters.AddWithValue("$index", Core44InboxObjects[2]);

        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is 0L;
    }

    private static GrimoireSchemaManifest BuildCore42Manifest()
    {
        const string AddedColumn = ", MarkerExpected INTEGER NOT NULL DEFAULT 1 CHECK (MarkerExpected IN (0, 1))";

        GrimoireSchemaObject[] definitions = Core43Objects.Value
            .Select(static definition => definition.Name == "campaign_path_identities"
                ? definition with
                {
                    Sql = definition.Sql.Replace("\r\n", "\n", StringComparison.Ordinal)
                        .Replace(AddedColumn, string.Empty, StringComparison.Ordinal),
                }
                : definition)
            .ToArray();

        return BuildLegacyResetManifest(42, GrimoireSchemaVersionChains.Core42SourceFingerprint, definitions);
    }

    private static GrimoireSchemaManifest BuildLegacyResetManifest(
        int version, string expectedFingerprint, IReadOnlyList<GrimoireSchemaObject> definitions)
    {
        string fingerprint = GrimoireSchemaCatalog.ComputeSourceFingerprint(definitions);

        if (!string.Equals(fingerprint, expectedFingerprint, StringComparison.Ordinal))
            throw new InvalidOperationException($"The reconstructed Core{version} schema definitions differ from the frozen source.");

        return GrimoireSchemaManifestBuilder.Build(
            GrimoireSchemaFamily.Core, GrimoireSchemaTransactionTier.Core, version, fingerprint, definitions);
    }

    private static Result Unready() =>
        Result.Failure(new Error(
            ErrorCodes.Data.RecoveryRequired,
            "The installed schema does not match this installation's declared shape. Restore a "
                + "known-good backup or reinstall before attempting a full installation reset."));

}
