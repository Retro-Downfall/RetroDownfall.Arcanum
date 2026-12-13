using System.Data;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RetroDownfall.Arcanum.Core.DataLifecycle;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Infrastructure.Backup;
using RetroDownfall.Arcanum.Infrastructure.Coordination;
using RetroDownfall.Arcanum.Infrastructure.GrimoireTransitions;
using RetroDownfall.Arcanum.Infrastructure.InstallationReset;
using RetroDownfall.Arcanum.Infrastructure.Logging;
using RetroDownfall.Arcanum.Infrastructure.Security;

namespace RetroDownfall.Arcanum.Infrastructure.Hosting;

public interface IGrimoirePostTopologyStartupAction
{
    IDisposable? Activate();
}

internal static class InstallationResetHostStartupAdmission
{
    public static bool AllowsRecoveryHost(
        ActiveInstallationReset active) =>
        active.Scope is InstallationResetScope.Global or InstallationResetScope.All
        && active.Phase is InstallationResetPhase.Prepared
        && active.DataHandoff is InstallationResetDataHandoff.HostFactoryErasure
        && !active.OnlineDataCompletionDurable;

    /// <summary>
    /// Whether the resolved record pair leaves an offline transition mid-flight.
    /// </summary>
    /// <remarks>
    /// An active journal means the database is part way through a transformation nobody has finished,
    /// and bootstrapping over it would open the catalog this host is meant to be proving closed. A
    /// composed host now resumes it instead; this predicate is what a composition without the resuming
    /// pass falls back to, so the absence of a recoverer refuses rather than admits.
    /// </remarks>
    public static bool LeavesTransitionUnfinished(
        InstallationResetNestedTransitionEvidenceOutcome? evidence) =>
        evidence is InstallationResetNestedTransitionEvidenceOutcome.StandaloneTransition
            or InstallationResetNestedTransitionEvidenceOutcome.NestedBound
            or InstallationResetNestedTransitionEvidenceOutcome.NestedReceiptStoredRetirementSuffix;
}

[ExcludeFromCodeCoverage] // Reason: IHostedService DB bootstrap
public sealed class GrimoireDatabaseHostedService(
    IServiceScopeFactory scopeFactory,
    ISecretStore secretStore,
    IGrimoireDbPassphraseSource passphraseSource,
    IInstallationStartupProbe? startupProbe = null,
    IGrimoirePostTopologyStartupAction? postTopologyStartupAction = null)
    : IHostedService, IDisposable
{
    private readonly IInstallationStartupProbe _startupProbe =
        startupProbe ?? InstallationStartupProbe.CreateDefault();

    private InstallationResetMaintenanceLockAccessor _maintenanceLockAccessor = new();

    private IInstallationResetStartupRecovery? _startupRecovery;

    /// <summary>
    /// The pass that finishes an interrupted transition, present wherever a journal can be read.
    /// </summary>
    /// <remarks>
    /// Null only on the lock-free probe constructor. That path holds no installation lock, so it
    /// cannot read the journal and is never given a pair outcome to act on; a recoverer there would be
    /// a component with nothing to recover from.
    /// </remarks>
    private IGrimoireOfflineTransitionStartupRecovery? _transitionRecovery;

    private InstallationResetApiAdmission _apiAdmission = new();

    private HostLockSerilogFileSink? _fileSink;

    private Func<CancellationToken, Task<MasterApiKeyBootstrapResult?>>?
        _masterKeyBootstrap;

    private string? _generatedMasterApiKey;

    private readonly IGrimoirePostTopologyStartupAction?
        _postTopologyStartupAction = postTopologyStartupAction;

    private IDisposable? _postTopologyStartupLease;

    private InstallationMaintenanceCoordination? _startupCoordination;

    private InstallationStartupCoordinationLease? _startupCoordinationLease;

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private readonly object _maintenanceLockSync = new();

    private ArcanumMaintenanceLock? _maintenanceLock;

    private bool _maintenanceLockAttached;

    private bool _startedSuccessfully;

    private string _maintenanceDirectory = ArcanumPaths.GrimoireDirectory;

    private string _databasePath = ArcanumPaths.GrimoireDatabaseFile;

    internal GrimoireDatabaseHostedService(
        IServiceScopeFactory scopeFactory,
        ISecretStore secretStore,
        IGrimoireDbPassphraseSource passphraseSource,
        string maintenanceDirectory,
        IInstallationStartupProbe? startupProbe = null,
        IGrimoirePostTopologyStartupAction? postTopologyStartupAction = null)
        : this(
            scopeFactory,
            secretStore,
            passphraseSource,
            startupProbe,
            postTopologyStartupAction)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(maintenanceDirectory);

        _maintenanceDirectory = maintenanceDirectory;

        _databasePath = Path.Combine(
            maintenanceDirectory,
            Path.GetFileName(ArcanumPaths.GrimoireDatabaseFile));
    }

    internal GrimoireDatabaseHostedService(
        IServiceScopeFactory scopeFactory,
        ISecretStore secretStore,
        IGrimoireDbPassphraseSource passphraseSource,
        string maintenanceDirectory,
        InstallationResetMaintenanceLockAccessor maintenanceLockAccessor,
        IInstallationResetStartupRecovery startupRecovery,
        InstallationResetApiAdmission? apiAdmission = null,
        InstallationMaintenanceCoordination? startupCoordination = null,
        IGrimoireOfflineTransitionStartupRecovery? transitionRecovery = null,
        IGrimoirePostTopologyStartupAction? postTopologyStartupAction = null)
        : this(
            scopeFactory,
            secretStore,
            passphraseSource,
            maintenanceDirectory,
            startupProbe: null,
            postTopologyStartupAction)
    {
        _maintenanceLockAccessor = maintenanceLockAccessor
            ?? throw new ArgumentNullException(nameof(maintenanceLockAccessor));

        _startupRecovery = startupRecovery
            ?? throw new ArgumentNullException(nameof(startupRecovery));

        _apiAdmission = apiAdmission ?? new InstallationResetApiAdmission();

        _startupCoordination = startupCoordination;

        _transitionRecovery = transitionRecovery;
    }

    internal GrimoireDatabaseHostedService(
        IServiceScopeFactory scopeFactory,
        ISecretStore secretStore,
        IGrimoireDbPassphraseSource passphraseSource,
        string maintenanceDirectory,
        InstallationResetMaintenanceLockAccessor maintenanceLockAccessor,
        IInstallationResetStartupRecovery startupRecovery,
        HostLockSerilogFileSink fileSink,
        Func<CancellationToken, Task<MasterApiKeyBootstrapResult?>> masterKeyBootstrap,
        InstallationResetApiAdmission? apiAdmission = null,
        InstallationMaintenanceCoordination? startupCoordination = null,
        IGrimoireOfflineTransitionStartupRecovery? transitionRecovery = null,
        IGrimoirePostTopologyStartupAction? postTopologyStartupAction = null)
        : this(
            scopeFactory,
            secretStore,
            passphraseSource,
            maintenanceDirectory,
            maintenanceLockAccessor,
            startupRecovery,
            apiAdmission,
            startupCoordination: null,
            transitionRecovery,
            postTopologyStartupAction)
    {
        _fileSink = fileSink
            ?? throw new ArgumentNullException(nameof(fileSink));

        _masterKeyBootstrap = masterKeyBootstrap
            ?? throw new ArgumentNullException(nameof(masterKeyBootstrap));

        _startupCoordination = startupCoordination;
    }

    public string? TakeGeneratedMasterApiKey() =>
        Interlocked.Exchange(ref _generatedMasterApiKey, null);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await StartUnderLifecycleGateAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StartUnderLifecycleGateAsync(CancellationToken cancellationToken)
    {
        // Held for the host's lifetime so installation-wide maintenance cannot overlap hosted
        // writers. Startup fails closed when another process owns the lock.
        ArcanumMaintenanceLockAcquisitionResult acquisition;

        bool alreadyStarted;

        try
        {
            acquisition = TryAcquireAndAttachHostLock(out alreadyStarted);
        }
        catch (Exception exception)
        {
            await MarkFailedAsync(exception).ConfigureAwait(false);

            throw;
        }

        if (alreadyStarted)
        {
            throw new InvalidOperationException(
                "The Grimoire database hosted service is already started.");
        }

        if (acquisition.Disposition
            is not ArcanumMaintenanceLockAcquisitionDisposition.Acquired)
        {
            InvalidOperationException exception = acquisition.Disposition
                is ArcanumMaintenanceLockAcquisitionDisposition.Contended
                ? new InvalidOperationException(
                    "The Arcanum maintenance lock is held by a reset, restore, or another host.")
                : new InvalidOperationException(
                    "The Arcanum maintenance lock topology, identity, or owner-only permissions could not be validated safely.");

            await MarkFailedAsync(exception).ConfigureAwait(false);

            throw exception;
        }

        ArcanumMaintenanceLock heldInstallationLock =
            acquisition.BorrowAcquiredLock();

        InstallationStartupCoordinationLease? startupCoordinationLease = null;

        try
        {
            GrimoireGuardedRootTopology.EnsureOwnedRootIsSafe(
                heldInstallationLock,
                _maintenanceDirectory);

            if (_startupCoordination is not null)
            {
                InstallationStartupCoordinationResult coordinated =
                    await _startupCoordination
                        .AcquireHostStartupAsync(
                            heldInstallationLock,
                            cancellationToken)
                        .ConfigureAwait(false);

                if (coordinated.Disposition
                    is not InstallationStartupCoordinationDisposition.Acquired)
                {
                    throw new InvalidOperationException(
                        coordinated.Disposition
                            is InstallationStartupCoordinationDisposition.Contended
                            ? "Host startup is blocked by another client mutation or installation maintenance operation. "
                                + coordinated.Error.Message
                            : "Host startup could not validate client-mutation coordination safely. "
                                + coordinated.Error.Message);
                }

                startupCoordinationLease = coordinated.BorrowAcquiredLease();
            }

            Result<ActiveInstallationReset?> activeRead;

            Guid? expectedInstallationId = null;

            InstallationResetNestedTransitionEvidenceOutcome? nestedTransitionEvidence = null;

            GrimoireOfflineTransitionRecoveryEvidence? transitionJournal = null;

            bool restoreDisclosureWriterAfterAuthenticatedTransition = false;

            if (_startupRecovery is not null)
            {
                Result<InstallationResetStartupRecoveryState> recovered = await _startupRecovery
                    .RecoverBeforeBootstrapAsync(heldInstallationLock, cancellationToken)
                    .ConfigureAwait(false);

                activeRead = recovered.IsSuccess
                    ? Result<ActiveInstallationReset?>.Success(recovered.Value.ActiveReset)
                    : Result<ActiveInstallationReset?>.Failure(recovered.Error);

                if (recovered.IsSuccess)
                {
                    expectedInstallationId = recovered.Value.ExpectedInstallationId;

                    nestedTransitionEvidence = recovered.Value.NestedTransitionEvidence;

                    transitionJournal = recovered.Value.TransitionJournal;
                }
            }
            else
            {
                activeRead = await _startupProbe
                    .ReadActiveResetAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            if (activeRead.IsFailure)
            {
                // The pair compares the anchor a finished reset or transition keeps with the profile's
                // installation identity on every start, so a damaged identity stops the start here,
                // before the bootstrap that would otherwise refuse it, and whether or not a Grimoire
                // exists beside the anchor (a standalone Covenant reset leaves both). It is the same
                // refusal, with the same words, which are true of either, and the command that clears
                // it (§10.19.13), and not a failure to read evidence: nothing about the evidence is in
                // doubt.
                if (BackupRestoreJournalInstallationIdentityProvider.IsDamagedIdentity(activeRead.Error))
                {
                    throw GrimoireDatabaseBootstrapper.DamagedInstallationIdentityRefusal(activeRead.Error);
                }

                throw new InvalidOperationException(
                    "Installation reset recovery state could not be read safely. "
                    + activeRead.Error.Message);
            }

            if (activeRead.Value is { } active
                && !InstallationResetHostStartupAdmission.AllowsRecoveryHost(active))
            {
                throw new InvalidOperationException(
                    "An installation factory reset is active. Resume it before starting the host.");
            }

            // After the reset record and before the bootstrap, because an unfinished offline transition
            // is a statement about the catalog itself: the database is part way through a
            // transformation, and opening it here would be this host doing the one thing the
            // transition closed admission to prevent. So the transition is finished first, on the same
            // borrowed lock, and only then does the ordinary bootstrap run.
            if (_transitionRecovery is { } transitions)
            {
                Result<GrimoireOfflineTransitionStartupRecoveryOutcome> resumed = await transitions
                    .RecoverBeforeBootstrapAsync(
                        heldInstallationLock,
                        _maintenanceDirectory,
                        _databasePath,
                        nestedTransitionEvidence,
                        transitionJournal,
                        cancellationToken)
                    .ConfigureAwait(false);

                // A resumption that reached a durable verdict has retired its journal and reopened
                // ordinary admission, which is the state an ordinary start expects; anything else
                // leaves the catalog mid-transformation and startup fails closed with the one
                // content-free sentence every unfinished-maintenance refusal uses. An outage (the
                // credential store locked or unreachable, the catalog busy) is the exception: nothing
                // needs repairing, so the refusal names the remedy, which is to start again once it clears.
                if (resumed.IsFailure)
                {
                    throw new InvalidOperationException(
                        GrimoireOfflineTransitionTerminalSuffixFinisher.IsOutage(resumed.Error)
                            ? "An offline Grimoire transition could not be resumed because the credential store or the database is temporarily unavailable. Unlock or reconnect the credential store, or wait for the database to be free, then start the host again."
                            : "An offline Grimoire transition is active. Resume it before starting the host.");
                }

                restoreDisclosureWriterAfterAuthenticatedTransition =
                    resumed.Value is GrimoireOfflineTransitionStartupRecoveryOutcome.Resumed;
            }
            else if (InstallationResetHostStartupAdmission
                .LeavesTransitionUnfinished(nestedTransitionEvidence))
            {
                // A host composed without the resuming pass keeps the refusal it had before there was
                // one. The absence of a recoverer is not permission to bootstrap over an active
                // journal; it only means nobody in this composition can finish it.
                throw new InvalidOperationException(
                    "An offline Grimoire transition is active. Resume it before starting the host.");
            }

            // The one lock this process owns, borrowed rather than re-acquired. Nesting a second
            // FileShare.None acquisition inside the startup the first one guards would deadlock.
            //
            // Interrupted-restore recovery runs inside this call rather than before it. Both phases
            // need the guarded directory the bootstrap was given, and the authenticated one has to run
            // before the live root is created — which is a decision only the bootstrapper is in a
            // position to sequence (§10.19.8).
            await GrimoireDatabaseBootstrapper
                .EnsureInitializedAsync(
                    secretStore,
                    passphraseSource,
                    scopeFactory,
                    _databasePath,
                    _maintenanceDirectory,
                    heldInstallationLock,
                    expectedInstallationId,
                    token => ActivatePostRestoreTopologyAsync(
                        heldInstallationLock,
                        token),
                    restoreDisclosureWriterAfterAuthenticatedTransition,
                    cancellationToken,
                    allowUnrestrictedTools: activeRead.Value is null)
                .ConfigureAwait(false);

            if (activeRead.Value is { } admittedRecovery)
            {
                if (startupCoordinationLease is not null
                    && !startupCoordinationLease.Protects(admittedRecovery))
                {
                    throw new InvalidOperationException(
                        "The recovery host does not own a durable client-mutation blocker for the exact active reset identity.");
                }

                // Publish only after schema convergence and expected installation-UUID verification.
                // Once published it stays closed through Kestrel drain and host shutdown.
                _apiAdmission.PublishRecovery(admittedRecovery);
            }
            else if (startupCoordinationLease is not null)
            {
                Result removed = await startupCoordinationLease
                    .RemoveBlockerIfSafeAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (removed.IsFailure)
                {
                    throw new InvalidOperationException(
                        "Host startup could not retire the terminal client-mutation blocker safely. "
                        + removed.Error.Message);
                }

                startupCoordinationLease.Dispose();

                startupCoordinationLease = null;
            }

            lock (_maintenanceLockSync)
            {
                _startupCoordinationLease = startupCoordinationLease;

                startupCoordinationLease = null;

                _startedSuccessfully = true;
            }
        }
        catch (Exception ex)
        {
            // Ensure WaitUntilReadyAsync cannot hang if bootstrap throws before MarkReady.
            try
            {
                await MarkFailedAsync(ex).ConfigureAwait(false);
            }
            finally
            {
                startupCoordinationLease?.Dispose();

                ReleaseMaintenanceLockUnderLifecycleGate();
            }

            throw;
        }
    }

    // W3.4 Group D #9: checkpoint the WAL on graceful shutdown so the -wal/-shm sidecar files
    // do not persist across restarts. Best-effort: failures are logged inside the helper and
    // never block shutdown.
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);

        try
        {
            try
            {
                if (ClaimOwnedShutdownCheckpoint())
                {
                    await GrimoireDatabaseBootstrapper
                        .CheckpointOnShutdownAsync(
                            passphraseSource,
                            _databasePath,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                ReleaseMaintenanceLockUnderLifecycleGate();
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public void Dispose()
    {
        _lifecycleGate.Wait();

        try
        {
            ReleaseMaintenanceLockUnderLifecycleGate();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal bool OwnsStartedDatabase(SqliteConnection admittedConnection)
    {
        if (admittedConnection.State != ConnectionState.Open) return false;

        // SQLite can canonicalize a system path alias when reporting the opened file. The
        // admitted connection's declared target is immutable while it is open.
        string databasePath = new SqliteConnectionStringBuilder(admittedConnection.ConnectionString).DataSource;

        lock (_maintenanceLockSync)
        {
            if (!_startedSuccessfully || !_maintenanceLockAttached || _maintenanceLock is not { } held
                || !string.Equals(_databasePath, databasePath, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return false;

            Result<ArcanumMaintenanceLock> borrowed = _maintenanceLockAccessor.BorrowHeldLock(_maintenanceDirectory);

            return borrowed.IsSuccess && ReferenceEquals(borrowed.Value, held);
        }
    }

    private bool ClaimOwnedShutdownCheckpoint()
    {
        ArcanumMaintenanceLock? heldInstallationLock;

        bool attached;

        bool startedSuccessfully;

        lock (_maintenanceLockSync)
        {
            heldInstallationLock = _maintenanceLock;

            attached = _maintenanceLockAttached;

            startedSuccessfully = _startedSuccessfully;

            _startedSuccessfully = false;
        }

        if (!startedSuccessfully
            || !attached
            || heldInstallationLock is null)
        {
            return false;
        }

        Result<ArcanumMaintenanceLock> borrowed =
            _maintenanceLockAccessor.BorrowHeldLock(_maintenanceDirectory);

        return borrowed.IsSuccess
            && ReferenceEquals(borrowed.Value, heldInstallationLock);
    }

    private void ReleaseMaintenanceLockUnderLifecycleGate()
    {
        ArcanumMaintenanceLock? heldInstallationLock;

        bool attached;

        IDisposable? startupLease;

        InstallationStartupCoordinationLease? startupCoordinationLease;

        lock (_maintenanceLockSync)
        {
            heldInstallationLock = _maintenanceLock;

            attached = _maintenanceLockAttached;

            _maintenanceLock = null;

            _maintenanceLockAttached = false;

            _startedSuccessfully = false;

            startupLease = _postTopologyStartupLease;

            _postTopologyStartupLease = null;

            startupCoordinationLease = _startupCoordinationLease;

            _startupCoordinationLease = null;
        }

        if (heldInstallationLock is null)
        {
            try
            {
                startupLease?.Dispose();
            }
            finally
            {
                try
                {
                    _fileSink?.Deactivate();
                }
                finally
                {
                    startupCoordinationLease?.Dispose();
                }
            }

            return;
        }

        try
        {
            startupLease?.Dispose();
        }
        finally
        {
            try
            {
                _fileSink?.Deactivate();
            }
            finally
            {
                try
                {
                    startupCoordinationLease?.Dispose();
                }
                finally
                {
                    try
                    {
                        if (attached)
                        {
                            _maintenanceLockAccessor.DetachHostLock(heldInstallationLock);
                        }
                    }
                    finally
                    {
                        _ = Interlocked.Exchange(ref _generatedMasterApiKey, null);

                        heldInstallationLock.Dispose();
                    }
                }
            }
        }
    }

    private ArcanumMaintenanceLockAcquisitionResult TryAcquireAndAttachHostLock(
        out bool alreadyStarted)
    {
        lock (_maintenanceLockSync)
        {
            alreadyStarted = _maintenanceLock is not null;

            if (alreadyStarted)
            {
                return ArcanumMaintenanceLockAcquisitionResult.Unsafe();
            }

            ArcanumMaintenanceLockAcquisitionResult acquisition =
                ArcanumMaintenanceLock.AcquireDetailed(_maintenanceDirectory);

            if (acquisition.Disposition
                is not ArcanumMaintenanceLockAcquisitionDisposition.Acquired)
            {
                return acquisition;
            }

            ArcanumMaintenanceLock heldInstallationLock =
                acquisition.BorrowAcquiredLock();

            bool attached = false;

            try
            {
                _maintenanceLockAccessor.AttachHostLock(
                    heldInstallationLock,
                    _maintenanceDirectory);

                attached = true;

                _maintenanceLock = heldInstallationLock;

                _maintenanceLockAttached = true;

                return acquisition;
            }
            finally
            {
                if (!attached)
                {
                    heldInstallationLock.Dispose();
                }
            }
        }
    }

    private async Task<MasterApiKeyBootstrapResult?> ActivatePostRestoreTopologyAsync(
        ArcanumMaintenanceLock heldInstallationLock,
        CancellationToken cancellationToken)
    {
        Result<ArcanumMaintenanceLock> borrowed =
            _maintenanceLockAccessor.BorrowHeldLock(_maintenanceDirectory);

        if (borrowed.IsFailure
            || !ReferenceEquals(borrowed.Value, heldInstallationLock))
        {
            throw new InvalidOperationException(
                "Post-topology startup mutation requires the exact attached host lock.");
        }

        GrimoireGuardedRootTopology.EnsureOwnedRootIsSafe(
            heldInstallationLock,
            _maintenanceDirectory);

        _fileSink?.Activate(heldInstallationLock, _maintenanceDirectory);

        if (_postTopologyStartupAction is not null)
        {
            IDisposable? startupLease = _postTopologyStartupAction.Activate();

            lock (_maintenanceLockSync)
            {
                _postTopologyStartupLease = startupLease;
            }
        }

        if (_masterKeyBootstrap is null)
        {
            return null;
        }

        MasterApiKeyBootstrapResult? result = await _masterKeyBootstrap(cancellationToken)
            .ConfigureAwait(false);

        if (result?.WasGenerated == true)
        {
            _generatedMasterApiKey = result.ApiKey;
        }

        return result;
    }

    private async Task MarkFailedAsync(Exception exception)
    {
        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();

        IGrimoireDbReadiness readiness =
            scope.ServiceProvider.GetRequiredService<IGrimoireDbReadiness>();

        readiness.MarkFailed(exception);
    }
}
