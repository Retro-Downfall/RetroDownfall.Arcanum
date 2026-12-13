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
/// schema upgrade before beginning a reset. An authenticated checkpoint that predates markerless
/// registration may finish on the exact Core42 catalog where it journaled its cleanup children.</para>
///
/// <para>Every rejection collapses to one content-free failure. Naming the object that was missing
/// or drifted would turn a refusal into an oracle over the installed catalog, readable by anyone who
/// can trigger a reset attempt.</para>
/// </remarks>
internal sealed class FullInstallationResetCampaignSchemaReadiness
    : IFullInstallationResetCampaignSchemaReadiness
{

    private static readonly Lazy<GrimoireSchemaManifest> LegacyResetManifest = new(BuildCore42Manifest);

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
        InspectAsync(liveCoreConnection, allowCore42: false, cancellationToken);

    public Task<Result> RequireExactForAuthenticatedResumeAsync(
        SqliteConnection liveCoreConnection,
        bool hasRecordedMarkerAbsence,
        CancellationToken cancellationToken) =>
        InspectAsync(liveCoreConnection, allowCore42: !hasRecordedMarkerAbsence, cancellationToken);

    private async Task<Result> InspectAsync(
        SqliteConnection liveCoreConnection,
        bool allowCore42,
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

            if (!allowCore42) return Unready();

            GrimoireSchemaInspectionResult legacy = await _inspector.InspectAsync(
                liveCoreConnection, transaction: null, LegacyResetManifest.Value, cancellationToken).ConfigureAwait(false);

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

    private static GrimoireSchemaManifest BuildCore42Manifest()
    {
        const string AddedColumn = ", MarkerExpected INTEGER NOT NULL DEFAULT 1 CHECK (MarkerExpected IN (0, 1))";

        GrimoireSchemaObject[] definitions = GrimoireSchemaCatalog.CoreObjects
            .Select(static definition => definition.Name == "campaign_path_identities"
                ? definition with
                {
                    Sql = definition.Sql.Replace("\r\n", "\n", StringComparison.Ordinal)
                        .Replace(AddedColumn, string.Empty, StringComparison.Ordinal),
                }
                : definition)
            .ToArray();

        string fingerprint = GrimoireSchemaCatalog.ComputeSourceFingerprint(definitions);

        if (!string.Equals(fingerprint, GrimoireSchemaVersionChains.Core42SourceFingerprint, StringComparison.Ordinal))
            throw new InvalidOperationException("The reconstructed Core42 schema definitions differ from the frozen source.");

        return GrimoireSchemaManifestBuilder.Build(
            GrimoireSchemaFamily.Core, GrimoireSchemaTransactionTier.Core, 42, fingerprint, definitions);
    }

    private static Result Unready() =>
        Result.Failure(new Error(
            ErrorCodes.Data.RecoveryRequired,
            "The installed schema does not match this installation's declared shape. Restore a "
                + "known-good backup or reinstall before attempting a full installation reset."));

}
