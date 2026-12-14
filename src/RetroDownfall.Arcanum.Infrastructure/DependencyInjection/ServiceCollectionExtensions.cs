using A2A;

using System.Diagnostics.CodeAnalysis;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Core.Intelligence.MemoryDelegation;
using RetroDownfall.Arcanum.Core.CommLink;
using RetroDownfall.Arcanum.Core.Backup;
using RetroDownfall.Arcanum.Core.Chronosync;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Configuration.Presets;
using RetroDownfall.Arcanum.Core.Annals;
using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.DataLifecycle;
using RetroDownfall.Arcanum.Core.Conclave;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Core.Events;
using RetroDownfall.Arcanum.Core.Hosting;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Spells;
using RetroDownfall.Arcanum.Core.Intelligence.WebResearch;
using RetroDownfall.Arcanum.Core.Pattern;
using RetroDownfall.Arcanum.Core.Resilience;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Sanctum;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Core.Mcp;
using RetroDownfall.Arcanum.Core.Memory;
using RetroDownfall.Arcanum.Core.Operations;
using RetroDownfall.Arcanum.Core.Platform;
using RetroDownfall.Arcanum.Core.Weave;
using RetroDownfall.Arcanum.Core.Weave.Tapestry;
using RetroDownfall.Arcanum.Core.Lexicon;
using RetroDownfall.Arcanum.Core.LongRest;
using RetroDownfall.Arcanum.Core.Workspaces;
using RetroDownfall.Arcanum.Infrastructure.A2A;
using RetroDownfall.Arcanum.Infrastructure.Backup;
using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Infrastructure.Data.Annals;
using RetroDownfall.Arcanum.Infrastructure.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Data.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Data.LongRest;
using RetroDownfall.Arcanum.Infrastructure.Data.Schema;
using RetroDownfall.Arcanum.Infrastructure.CommLink;
using RetroDownfall.Arcanum.Infrastructure.Chronosync;
using RetroDownfall.Arcanum.Infrastructure.Configuration;
using RetroDownfall.Arcanum.Infrastructure.Coordination;
using RetroDownfall.Arcanum.Infrastructure.Daemons;
using RetroDownfall.Arcanum.Infrastructure.GrimoireTransitions;
using RetroDownfall.Arcanum.Infrastructure.Guild;
using RetroDownfall.Arcanum.Infrastructure.Hosting;
using RetroDownfall.Arcanum.Infrastructure.Logging;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Infrastructure.Memory;
using RetroDownfall.Arcanum.Infrastructure.Operations;
using RetroDownfall.Arcanum.Infrastructure.Operations.LongRest;
using RetroDownfall.Arcanum.Infrastructure.Pattern;
using RetroDownfall.Arcanum.Infrastructure.Platform;
using RetroDownfall.Arcanum.Infrastructure.Repositories;
using RetroDownfall.Arcanum.Infrastructure.Resilience;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Infrastructure.Storage;
using RetroDownfall.Arcanum.Secrets.Security;
using RetroDownfall.Arcanum.Infrastructure.Telemetry;
using RetroDownfall.Arcanum.Infrastructure.Theme;
using RetroDownfall.Arcanum.Infrastructure.Intelligence;
using RetroDownfall.Arcanum.Infrastructure.Intelligence.WebResearch;
using RetroDownfall.Arcanum.Infrastructure.Intelligence.Spells;
using RetroDownfall.Arcanum.Infrastructure.InstallationReset;
using RetroDownfall.Arcanum.Infrastructure.Lexicon;
using RetroDownfall.Arcanum.Infrastructure.Weave;
using RetroDownfall.Arcanum.Infrastructure.Workspaces;
using RetroDownfall.Arcanum.Infrastructure.Workspaces.CodingTools;
using RetroDownfall.Arcanum.Infrastructure.Tower;

namespace RetroDownfall.Arcanum.Infrastructure.DependencyInjection;

public static class ServiceCollectionExtensions
{
    internal static IServiceCollection AddInstallationResetRecoveryAwareHostedService<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService>(
        this IServiceCollection services)
        where TService : class, IHostedService
    {
        services.TryAddSingleton<TService>();

        services.AddHostedService(static sp =>
            new InstallationResetRecoveryAwareHostedService<TService>(
                sp.GetRequiredService<TService>(),
                sp.GetService<InstallationResetApiAdmission>()));

        return services;
    }

    /// <summary>
    /// Registers <see cref="IEyeOfTheWorld"/> without pulling the full infrastructure stack (for example the CLI <c>look</c> command).
    /// </summary>
    public static IServiceCollection AddArcanumEyeOfTheWorld(this IServiceCollection services)
    {
        services.AddSingleton<IEyeOfTheWorld, EyeOfTheWorldService>();
        return services;
    }

    /// <summary>
    /// Registers OS-level light/dark preference detection for CLI theming (narrow registration; no Spectre).
    /// </summary>
    public static IServiceCollection AddArcanumThemeDetection(this IServiceCollection services)
    {
        services.AddSingleton<IThemeDetector, ThemeDetector>();

        return services;
    }

    /// <summary>
    /// Registers the retained client-mutation mutex and read-only maintenance-evidence admission
    /// used by first-party clients that write installation-local state.
    /// </summary>
    public static IServiceCollection AddArcanumClientMutationCoordination(
        this IServiceCollection services)
    {
        services.TryAddSingleton<IOsCredentialStore>(TestCredentialStorePolicy.Create);

        services.TryAddSingleton<IInstallationStartupProbe>(static sp =>
            new InstallationStartupProbe(
                ArcanumPaths.GrimoireDirectory,
                ArcanumPaths.ConfigurationFile,
                ArcanumPaths.GrimoireDatabaseFile,
                ArcanumPaths.ApiKeyStoreFile,
                sp.GetRequiredService<IOsCredentialStore>()));

        services.TryAddSingleton(static _ =>
            new ClientMutationBlockerStore(ArcanumPaths.GrimoireDirectory));

        services.TryAddSingleton<IClientMutationResetEvidenceProbe>(static sp =>
            new InstallationResetClientMutationEvidenceProbe(
                sp.GetRequiredService<IInstallationStartupProbe>()));

        services.TryAddSingleton<IClientMutationRestoreEvidenceProbe>(static sp =>
            new BackupRestoreClientMutationEvidenceProbe(
                ArcanumPaths.GrimoireDirectory,
                sp.GetRequiredService<IOsCredentialStore>()));

        services.TryAddSingleton<IClientMutationEvidenceProbe>(static sp =>
            new CompositeClientMutationEvidenceProbe(
                sp.GetRequiredService<ClientMutationBlockerStore>(),
                sp.GetRequiredService<IClientMutationResetEvidenceProbe>(),
                sp.GetRequiredService<IClientMutationRestoreEvidenceProbe>()));

        services.TryAddSingleton(static sp =>
            new InstallationMaintenanceCoordination(
                ArcanumPaths.GrimoireDirectory,
                sp.GetRequiredService<ClientMutationBlockerStore>(),
                sp.GetRequiredService<IClientMutationResetEvidenceProbe>(),
                sp.GetRequiredService<IClientMutationRestoreEvidenceProbe>()));

        services.TryAddSingleton(static sp =>
            new ArcanumClientMutationBoundary(
                ArcanumPaths.GrimoireDirectory,
                sp.GetRequiredService<IClientMutationEvidenceProbe>()));

        services.TryAddSingleton<IArcanumClientMutationBoundary>(static sp =>
            sp.GetRequiredService<ArcanumClientMutationBoundary>());

        return services;
    }

    /// <summary>
    /// Registers the shared preset catalog, planner orchestration, complete-candidate validation,
    /// secure credential-readiness probe, and atomic file persistence used by the CLI and
    /// Compendium.
    /// </summary>
    public static IServiceCollection AddArcanumConfigurationPresets(
        this IServiceCollection services,
        Func<
            IServiceProvider,
            IConfigurationPresetService,
            IConfigurationPresetService>? decorate = null)
    {
        services.AddDataProtection()
            .SetApplicationName("ArcanumCore")
            .PersistKeysToOwnerOnlyKeyRing();

        services.TryAddSingleton<IOsCredentialStore>(TestCredentialStorePolicy.Create);

        services.TryAddSingleton<IWebResearchCredentialStore, WebResearchCredentialStore>();

        services.TryAddSingleton<IProviderCredentialStore, ProviderCredentialStore>();

        services.TryAddSingleton<IProviderApiKeyResolver, ProviderApiKeyResolver>();

        services.TryAddSingleton(TimeProvider.System);

        services.TryAddSingleton<ConfigurationValidator>();

        services.TryAddSingleton<ConfigurationWriter>();

        services.TryAddSingleton<ConfigurationPresetPersistenceHooks>();

        services.TryAddSingleton<
            IConfigurationPresetCandidateValidator,
            ConfigurationPresetCandidateValidator>();

        services.TryAddSingleton<
            IConfigurationPresetPersistence,
            FileConfigurationPresetPersistence>();

        services.TryAddSingleton<ConfigurationPresetService>();

        services.TryAddSingleton<IConfigurationPresetService>(sp =>
        {
            IConfigurationPresetService inner =
                sp.GetRequiredService<ConfigurationPresetService>();

            return decorate is null
                ? inner
                : decorate(sp, inner);
        });

        return services;
    }

    /// <summary>
    /// Registers <see cref="IDaemonManager"/> for a Windows Service under an explicit user account (<c>sc.exe</c>), a macOS launchd user agent, or a Linux systemd user unit (narrow registration; does not pull EF Core, Serilog file logging, or Grimoire).
    /// </summary>
    public static IServiceCollection AddArcanumDaemonManagement(this IServiceCollection services)
    {
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IDaemonManager, WindowsDaemonManager>();
        }
        else if (OperatingSystem.IsMacOS())
        {
            services.AddSingleton<IDaemonManager, MacOsDaemonManager>();
        }
        else if (OperatingSystem.IsLinux())
        {
            services.AddSingleton<IDaemonManager, LinuxDaemonManager>();
        }
        else
        {
            throw new PlatformNotSupportedException("Arcanum daemon management is only supported on Windows, macOS, and Linux.");
        }

        return services;
    }

    /// <summary>
    /// Registers Grimoire EF Core, scoped repository and Chronosync engine, and a one-shot CLI bootstrap gate (no Serilog file logging, MCP, or campaign logger).
    /// </summary>
    public static IServiceCollection AddArcanumGrimoireForCli(this IServiceCollection services)
    {
        services.AddArcanumClientMutationCoordination();

        services.AddSingleton<IGrimoireDbPassphraseSource, GrimoireDbPassphraseSource>();

        services.AddSingleton<IGrimoireDbReadiness, GrimoireDbReadiness>();

        services.AddSingleton(TimeProvider.System);

        // Divination's managed cosine scan is the only search path, and its status is
        // read on the CLI's own turn route. Its absence here was a real bug: schema installation
        // resolved it with GetRequiredService and the resulting throw silently forced the default
        // embedding dimension on every CLI bootstrap.
        services.AddSingleton<WeaveIndexAvailability>();

        services.AddSingleton<ICovenantSqliteConnectionInitializer>(
            static _ => CovenantSqliteConnectionInitializer.Instance);

        services.AddSingleton<IGrimoireSchemaDataInitializer, CoreGrimoireSchemaDataInitializer>();

        services.AddSingleton<IGrimoireSchemaDataInitializer, CovenantCanonicalSchemaDataInitializer>();

        services.AddSingleton<IGrimoireSchemaDataInitializer, CovenantAcceleratorSchemaDataInitializer>();

        services.AddSingleton<IGrimoireSchemaDataInitializer, GuildCanonicalSchemaDataInitializer>();

        services.AddSingleton<GrimoireSchemaDataInitializers>();

        services.AddSingleton(static _ => GrimoireSchemaTierOwnershipRegistry.CreateDefault());

        services.AddSingleton<GrimoireSchemaManifestInspector>();

        // The chains say which versions each tier has had and how to reach the one this binary
        // declares. Injected rather than read statically so the installer has exactly one source of
        // that answer, and so a suite can drive a longer chain through the same entry point.
        services.AddSingleton(static _ => GrimoireSchemaVersionChains.Default);

        services.AddSingleton<GrimoireSchemaInstaller>();

        services.AddSingleton<GrimoireSchemaBackfillRunner>();

        services.AddScoped<GrimoireSchemaTransitionCoordinator>();

        // One table for the whole host: a Covenant capability is registered by the API pipeline and
        // taken by the in-process MCP server, and those two run on different tasks.
        services.AddSingleton<CovenantToolCapabilityRegistry>();

        services.AddCovenantAuthority();

        services.AddCampaignPathIdentity();

        services.AddMemoryErasureKeyring();

        services.AddCovenantPersistence();

        services.AddDbContext<ArcanumDbContext>((sp, options) =>
            ArcanumDbContextOptionsConfigurator.Configure(
                options,
                sp.GetRequiredService<IGrimoireDbPassphraseSource>(),
                sp.GetRequiredService<IGrimoireOrdinaryConnectionLifecycle>(),
                sp.GetRequiredService<ICovenantConnectionDrain>(),
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>(),
                poolConnections: false));

        // GrimoireRepository requires the attachment store (session fork/purge hooks). Register it
        // here for the deliberately offline CLI maintenance operations.
        services.AddScoped<ISessionAttachmentStore, SessionAttachmentStore>();
        services.AddScoped<ISessionContextPinStore, SessionContextPinStore>();
        services.AddScoped<IAttachmentSourceResolver, AttachmentSourceResolver>();

        // AttachmentSourceResolver requires the host workspace context when offline maintenance
        // resolves repository services from the CLI container.
        services.TryAddSingleton<IHostWorkspaceContext, HostWorkspaceContext>();

        // ...and a workspace registry, which it needs to prove a claimed workspace root against. Offline
        // maintenance registers no workspace, so this one is empty and every claimed root is refused as
        // unregistered; the host composition replaces it with the Campaign-backed registry (a later
        // registration wins, and TryAdd leaves that one alone if it came first).
        services.TryAddSingleton<IWorkspaceRegistry, InMemoryWorkspaceRegistry>();

        // An explicit factory rather than a type registration: the Covenant mutation kernel is
        // internal, so the composed constructor cannot be reached by a reflective activator.
        services.AddScoped<IGrimoireRepository>(
            static sp => new GrimoireRepository(
                sp.GetRequiredService<ArcanumDbContext>(),
                sp.GetRequiredService<ISessionAttachmentStore>(),
                sp.GetRequiredService<ILogger<GrimoireRepository>>(),
                sp.GetRequiredService<IOptionsSnapshot<ArcanumSettings>>(),
                sp.GetService<CovenantMutationKernel>(),
                sp.GetService<CovenantAvailabilityRepublisher>(),
                sp.GetRequiredService<IGrimoireOrdinaryConnectionFactory>(),
                sp.GetRequiredService<ICovenantLabeledArtifactTransactionGuard>(),
                sp.GetRequiredService<IMemoryDelegationMutationBarrier>(),
                sp.GetRequiredService<CovenantProcessBootIdentity>()));

        // The narrow turn-begin port is deliberately a separate registration over the same scoped
        // instance. Resolving it through IGrimoireRepository would let any holder of the broad
        // interface reach Campaign-binding writes it has no business performing (§10.12).
        services.AddScoped<ISessionTurnBeginStore>(
            static sp => (GrimoireRepository)sp.GetRequiredService<IGrimoireRepository>());

        services.AddScoped<ISessionTurnClaimBeginStore>(
            static sp => (GrimoireRepository)sp.GetRequiredService<IGrimoireRepository>());

        services.AddScoped<ISessionTurnClaimReplayStore>(
            static sp => (GrimoireRepository)sp.GetRequiredService<IGrimoireRepository>());

        // The batch-aware finalizer is the same scoped instance again, exposed as the narrow
        // publication port so a caller cannot reach entry writes through it (§10.13).
        services.AddScoped<IGrimoireTurnCommitter>(
            static sp => (GrimoireRepository)sp.GetRequiredService<IGrimoireRepository>());

        services.AddSingleton<GrimoireCliInitialization>();
        services.AddSingleton<IGrimoireCliInitialization>(static provider =>
            provider.GetRequiredService<GrimoireCliInitialization>());
        services.AddSingleton<IGrimoireCliStoppedHostInitialization>(static provider =>
            provider.GetRequiredService<GrimoireCliInitialization>());

        // Bootstrap may adopt either current erasure launch while it owns the stopped installation.
        // Compose only the exact-settlement path here: no generic discovery, no background pass, and
        // no IDataRetentionService facade are available to the CLI container.
        services.AddScoped<LongRunningOperationStore>();
        services.AddScoped<ILongRunningOperationStore>(static sp =>
            sp.GetRequiredService<LongRunningOperationStore>());
        services.AddScoped<ILongRunningOperationMaintenanceLeaseAdoption>(static sp =>
            sp.GetRequiredService<LongRunningOperationStore>());
        services.AddScoped<ILongRunningOperationCoordinator, LongRunningOperationCoordinator>();
        services.AddScoped<CovenantLaunchGapRecovery>();
        services.AddScoped<CovenantLaunchGapMutationRecoveryHandler>();
        services.AddScoped<ILongRunningOperationRecoveryHandler>(static sp =>
            sp.GetRequiredService<CovenantLaunchGapMutationRecoveryHandler>());
        services.AddScoped<IAuthenticatedCovenantErasureRecoveryHandler>(static sp =>
            sp.GetRequiredService<CovenantLaunchGapMutationRecoveryHandler>());
        services.AddScoped<CovenantLaunchGapFactoryResetRecoveryHandler>();
        services.AddScoped<ILongRunningOperationRecoveryHandler>(static sp =>
            sp.GetRequiredService<CovenantLaunchGapFactoryResetRecoveryHandler>());
        services.AddScoped<IAuthenticatedCovenantErasureRecoveryHandler>(static sp =>
            sp.GetRequiredService<CovenantLaunchGapFactoryResetRecoveryHandler>());
        // Exact settlement only, on purpose: stopped-host bootstrap settles the one operation its
        // authenticated journal names (SettleExactlyAsync, which needs neither port below). Without the
        // discovery and classified-lease ports a generic pass from this container throws instead of
        // scanning an installation the CLI does not own. The host registers the full reconciler below.
        services.AddScoped(static sp => new LongRunningOperationReconciler(
            sp.GetRequiredService<ILongRunningOperationStore>(),
            sp.GetServices<ILongRunningOperationRecoveryHandler>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<LongRunningOperationReconciler>>(),
            sp.GetRequiredService<LongRunningOperationOwnership>(),
            discovery: null,
            classifiedLeaseAcquisition: null,
            scopeFactory: null));
        services.AddGrimoireOfflineTransitionHandlerDispatch();
        services.AddScoped<IBlobEncryptionMetadataStore, BlobEncryptionMetadataStore>();
        services.AddScoped<BlobEncryptionFileProcessor>();
        services.AddScoped<BlobEncryptionLifecycleService>();
        services.AddScoped<IBlobEncryptionLifecycleService>(
            static sp => sp.GetRequiredService<BlobEncryptionLifecycleService>());

        return services;
    }

    /// <summary>
    /// Registers the one scope-owning dispatcher shared by host startup and stopped-host bootstrap.
    /// </summary>
    private static IServiceCollection AddGrimoireOfflineTransitionHandlerDispatch(
        this IServiceCollection services)
    {
        services.TryAddSingleton<IGrimoireOfflineTransitionHandlerDispatch>(
            static sp => new GrimoireOfflineTransitionHandlerDispatch(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<TimeProvider>()));

        return services;
    }

    /// <summary>
    /// The pre-bootstrap recovery chain: reads the reset record and the offline-transition journal as
    /// one pair, and finishes an interrupted transition before any database is opened for ordinary use.
    /// </summary>
    /// <remarks>
    /// Registered from one place because two processes run it. The serving host runs it before its
    /// bootstrap, and a resumed stopped-host global reset runs it before it opens the Grimoire for
    /// anything else: the host refuses to start while that reset is active, so the reset's own resume
    /// is the only actor that can finish the transition it launched. Two copies of the chain would be
    /// two answers to the rule against opening a database over an active transition.
    ///
    /// <para>All try-add. The two compositions share most of what the chain is made of, and a second
    /// registration of any link would give a process two authorities for the same step.</para>
    /// </remarks>
    private static IServiceCollection AddInstallationResetPreBootstrapRecovery(
        this IServiceCollection services)
    {
        services.TryAddSingleton<IInstallationResetStartupRecovery>(
            static sp => new InstallationResetStartupRecovery(
                ArcanumPaths.GrimoireDirectory,
                new InstallationResetActiveStore(
                    ArcanumPaths.GrimoireDirectory,
                    sp.GetRequiredService<IOsCredentialStore>()),
                new GrimoireOfflineTransitionLifecycleStore(
                    new GrimoireOfflineTransitionJournalStore(
                        sp.GetRequiredService<IOsCredentialStore>()),
                    GrimoireOfflineTransitionHandlerRegistry.Production)));

        services.TryAddSingleton<IGrimoireRecoveryOnlyUnlock>(
            static sp => new GrimoireRecoveryOnlyUnlock(
                sp.GetRequiredService<ISecretStore>(),
                sp.GetRequiredService<IGrimoireDbPassphraseSource>()));

        AddHostProcessToolsRecoveryStartupClassifier(services);

        services.TryAddSingleton<ICovenantRecoveryAuthorityBootstrapper>(
            static sp => new CovenantRecoveryAuthorityBootstrapper(
                sp.GetRequiredService<CovenantOperationGate>(),
                sp.GetRequiredService<CovenantRuntimeGenerationProvider>(),
                sp.GetRequiredService<CovenantEnvelopeMasterKeyProvider>(),
                sp.GetRequiredService<CovenantAvailability>(),
                sp.GetRequiredService<IHostProcessToolsRuntimePolicy>(),
                sp.GetRequiredService<ISecretStore>(),
                // Built here from the same closed Declared list rather than resolved, because this
                // pass runs before any request scope exists and the scoped registration below would
                // be a captive dependency. The decision that registration records — a handler must
                // not capture a scope it outlives — is preserved: what is shared is the declaration,
                // not an instance, and the closure suite compares both tables against Declared.
                GrimoireOfflineTransitionEffectHandlerRegistry
                    .Create(GrimoireOfflineTransitionEffectHandlerRegistry.Declared)
                    .Value));

        services.AddGrimoireOfflineTransitionHandlerDispatch();

        services.TryAddSingleton<IGrimoireOfflineTransitionTerminalSuffixFinisher>(
            static sp => new GrimoireOfflineTransitionTerminalSuffixFinisher(
                sp.GetRequiredService<GrimoireOfflineTransitionLifecycleStore>(),
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<CovenantOperationGate>(),
                sp.GetRequiredService<GrimoireConnectionAdmissionGate>()));

        services.TryAddSingleton<IGrimoireOfflineTransitionStartupRecovery>(
            static sp => new GrimoireOfflineTransitionStartupRecovery(
                sp.GetRequiredService<IGrimoireRecoveryOnlyUnlock>(),
                sp.GetRequiredService<IHostProcessToolsRecoveryStartupClassifier>(),
                sp.GetRequiredService<IGrimoireOfflineTransitionTerminalSuffixFinisher>(),
                sp.GetRequiredService<ICovenantRecoveryAuthorityBootstrapper>(),
                sp.GetRequiredService<IGrimoireOfflineTransitionHandlerDispatch>()));

        return services;
    }

    /// <summary>
    /// Registers the OS keychain–backed master API key store with Data Protection fallback/mirror,
    /// plus the concrete <see cref="DataProtectionSecretStore"/> used for Grimoire encryption secrets.
    /// </summary>
    public static IServiceCollection AddArcanumSecretStore(this IServiceCollection services)
    {
        // A factory keeps the test-only constructor out of DI activation and admits the in-memory
        // implementation only behind TestCredentialStorePolicy's three fail-closed gates.
        services.TryAddSingleton<IOsCredentialStore>(TestCredentialStorePolicy.Create);

        services.AddSingleton<DataProtectionSecretStore>();

        services.TryAddSingleton<IWebResearchCredentialStore, WebResearchCredentialStore>();

        services.TryAddSingleton<IProviderCredentialStore, ProviderCredentialStore>();

        services.TryAddSingleton<IProviderApiKeyResolver, ProviderApiKeyResolver>();

        services.AddSingleton<ISecretStore>(static sp => new OsKeychainSecretStore(
            sp.GetRequiredService<IOsCredentialStore>(),
            sp.GetRequiredService<DataProtectionSecretStore>(),
            sp.GetRequiredService<IApiKeyDigestCache>(),
            sp.GetService<ILogger<OsKeychainSecretStore>>()));

        services.AddSingleton<IEncryptedBlobPresenceInspector, EncryptedBlobPresenceInspector>();
        services.AddSingleton<FileEncryptionRuntimeStatus>();
        services.AddSingleton<IFileEncryptionRuntimeStatus>(
            static sp => sp.GetRequiredService<FileEncryptionRuntimeStatus>());
        services.AddSingleton(static sp => new FileEncryptionKeyProvider(
            sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<IEncryptedBlobPresenceInspector>(),
            sp.GetRequiredService<FileEncryptionRuntimeStatus>()));
        services.AddSingleton<IFileEncryptionKeyProvider>(
            static sp => sp.GetRequiredService<FileEncryptionKeyProvider>());
        services.AddSingleton<IFileEncryptionKeyStartupValidator>(
            static sp => sp.GetRequiredService<FileEncryptionKeyProvider>());
        services.AddSingleton<IFileEncryptionKeyRing>(
            static sp => sp.GetRequiredService<FileEncryptionKeyProvider>());

        services.AddSingleton<IEncryptedBlobStore, EncryptedBlobStore>();

        services.AddSingleton<IEncryptedBlobDiagnostics, EncryptedBlobDiagnostics>();

        return services;
    }

    /// <summary>
    /// W6.4: the minimal secret/grimoire stack the CLI shares with the API host — Data Protection,
    /// the API-key digest cache, the OS-keychain-backed secret store, and the CLI Grimoire. Owned
    /// here (next to <see cref="AddArcanumInfrastructure"/>) so the CLI wiring cannot silently drift
    /// out of sync with the host (see DX5).
    /// </summary>
    public static IServiceCollection AddArcanumCliClientStack(this IServiceCollection services)
    {
        services.AddDataProtection()
            .SetApplicationName("ArcanumCore")
            .PersistKeysToOwnerOnlyKeyRing();

        services.AddSingleton<IApiKeyDigestCache, ApiKeyDigestCache>();

        services.AddArcanumSecretStore();

        services.AddArcanumGrimoireForCli();

        services.AddArcanumBackup();

        return services;
    }

    public static IServiceCollection AddArcanumInstallationReset(
        this IServiceCollection services,
        ArcanumSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        services.TryAddScoped<InstallationResetExistingGrimoire>(provider =>
            new InstallationResetExistingGrimoire(
                provider,
                settings,
                provider.GetService<TimeProvider>() ?? TimeProvider.System,
                provider.GetService<ILoggerFactory>()
                    ?? LoggerFactory.Create(static _ => { }),
                provider.GetRequiredService<IGrimoireOrdinaryConnectionFactory>(),
                provider.GetRequiredService<IGrimoireDbPassphraseSource>(),
                provider.GetRequiredService<IStoppedHostGrimoireConnectionFactory>(),
                provider.GetRequiredService<ICovenantOperationGate>()));

        services.TryAddScoped<IInstallationResetDataService>(provider =>
            provider.GetRequiredService<InstallationResetExistingGrimoire>());

        services.TryAddScoped<IInstallationResetStoppedHostDataService>(provider =>
            provider.GetRequiredService<InstallationResetExistingGrimoire>());

        services.TryAddScoped<IInstallationResetWorkspaceResolver>(provider =>
            provider.GetRequiredService<InstallationResetExistingGrimoire>());

        services.TryAddScoped<InstallationResetActiveStore>(provider =>
            new InstallationResetActiveStore(
                ArcanumPaths.GrimoireDirectory,
                provider.GetRequiredService<IOsCredentialStore>()));

        services.TryAddScoped<IInstallationResetActiveStore>(provider =>
            provider.GetRequiredService<InstallationResetActiveStore>());

        // The one production resolver. A nested transition learns it is nested by reading the broader
        // record, so the same registration serves a first entry and a recovery in a fresh process.
        services.TryAddScoped<IGrimoireOfflineTransitionParentReceiptResolver>(provider =>
            new InstallationResetNestedTransitionReceiptResolver(
                provider.GetRequiredService<IInstallationResetActiveStore>()));

        services.TryAddScoped<IInstallationResetDatabaseIdentityReader>(provider =>
            provider.GetRequiredService<InstallationResetExistingGrimoire>());

        services.TryAddScoped<
            IInstallationResetHostProcessToolsDatabaseEvidenceReader>(provider =>
            provider.GetRequiredService<InstallationResetExistingGrimoire>());

        services.TryAddScoped<InstallationResetHostProcessToolsPairReader>();

        services.TryAddScoped<IInstallationResetHostProcessToolsPairReader>(provider =>
            provider.GetRequiredService<
                InstallationResetHostProcessToolsPairReader>());

        services.TryAddScoped<
            IInstallationResetStoppedHostProcessToolsPairReader>(provider =>
            provider.GetRequiredService<
                InstallationResetHostProcessToolsPairReader>());

        services.TryAddScoped<IInstallationResetCredentialService>(provider =>
            new InstallationResetCredentialCatalog(
                provider.GetRequiredService<IOsCredentialStore>(),
                settings,
                ArcanumPaths.SecretStoreDirectory));

        services.TryAddScoped<IInstallationResetOfflineCleanup, InstallationResetOfflineCleanup>();

        services.TryAddScoped<IInstallationResetStateRoots>(static _ =>
            InstallationResetStateRoots.Default);

        services.TryAddScoped<IInstallationResetPreDataMutation, InstallationResetDaemonMutation>();

        services.TryAddSingleton<
            IFullInstallationResetRemediationTrustRootProvider,
            FullInstallationResetRemediationTrustRootAdapter>();

        services.TryAddSingleton<IFullInstallationResetRemediationAttestationVerifier>(provider =>
            new FullInstallationResetRemediationAttestationVerifier(
                provider.GetRequiredService<
                    IFullInstallationResetRemediationTrustRootProvider>(),
                provider.GetService<TimeProvider>() ?? TimeProvider.System));

        // The marker-pair reset boundary, one production implementation per port. Registered here
        // rather than beside the Covenant tier because this is the only composition that has a
        // full-reset entry at all, and a port with two implementations is a coordinator that can be
        // handed a second opinion about which marker it is deleting.
        //
        // The gate is a singleton because it is the process-wide exclusion the taint transition and
        // this reset share; two instances exclude nothing from each other. The operating-system
        // adapter is a singleton for the same structural reason: it refuses a capability minted by
        // any other instance, so a second adapter would be a second authority over the same slot.
        services.TryAddSingleton<HostProcessToolsMarkerMutationGate>();

        services.TryAddSingleton<IHostToolsMarkerPairResetOsPort>(provider =>
            new HostProcessToolsMarkerResetAdapter(
                new HostProcessToolsMarkerCredentialCapabilitySource(),
                provider.GetRequiredService<HostProcessToolsMarkerMutationGate>()));

        services.TryAddSingleton<IHostToolsMarkerPairResetDatabase>(provider =>
            new HostToolsMarkerPairResetDatabase(
                provider.GetRequiredService<IStoppedHostGrimoireConnectionFactory>()));

        services.TryAddSingleton<IFullInstallationResetCampaignSchemaReadiness>(provider =>
            new FullInstallationResetCampaignSchemaReadiness(
                provider.GetRequiredService<GrimoireSchemaManifestInspector>()));

        // Scoped, because the active store and the Campaign marker lifecycle it authenticates
        // against are scoped: a singleton coordinator would outlive the connection its lifecycle
        // writes through and keep an authority bound to a journal nobody can still read.
        services.TryAddScoped<IHostToolsMarkerPairResetCoordinator>(provider =>
            new HostToolsMarkerPairResetCoordinator(
                provider.GetRequiredService<IInstallationResetActiveStore>(),
                provider.GetRequiredService<IHostToolsMarkerPairResetDatabase>(),
                provider.GetRequiredService<IFullInstallationResetCampaignSchemaReadiness>(),
                provider.GetRequiredService<IHostProcessToolsMarkerPairJoiner>(),
                provider.GetRequiredService<
                    IFullInstallationResetRemediationAttestationVerifier>(),
                provider.GetRequiredService<ICampaignPathMarkerLifecycle>(),
                provider.GetRequiredService<IHostToolsMarkerPairResetOsPort>(),
                provider.GetRequiredService<ILoggerFactory>()
                    .CreateLogger<HostToolsMarkerPairResetCoordinator>(),
                provider.GetRequiredService<IFullInstallationResetManagedFileReconciler>(),
                canonicalDatabasePath: ArcanumPaths.GrimoireDatabaseFile));

        // Scoped for the same reason the coordinator is: the active store it authenticates against and
        // the erasure kernel it routes through are scoped, and a singleton would outlive the connection
        // both of them write through.
        services.TryAddScoped<IFullInstallationResetManagedFileReconciler>(provider =>
            new FullInstallationResetManagedFileReconciler(
                provider.GetRequiredService<IInstallationResetActiveStore>(),
                provider.GetRequiredService<CovenantManagedFileErasureKernel>(),
                provider.GetRequiredService<ManagedFileWriteIntentRecoveryService>()));

        services.TryAddScoped(provider =>
            new InstallationResetRestoreCredentialCleanup(
                provider.GetRequiredService<IOsCredentialStore>()));

        // Scoped alongside the active store it authenticates against. It is handed the database path
        // rather than deriving one, because the whole point of the step is to observe that exact file
        // is gone before the last restore credentials are removed.
        services.TryAddScoped<IFullInstallationResetTerminalContinuation>(provider =>
            new FullInstallationResetTerminalContinuation(
                provider.GetRequiredService<IInstallationResetActiveStore>(),
                new Backup.BackupRestoreJournalAnchorStore(
                    provider.GetRequiredService<IOsCredentialStore>(),
                    new Backup.BackupRestoreJournalKeyProvider(
                        provider.GetRequiredService<IOsCredentialStore>()),
                    new Backup.BackupRestoreJournalInstallationIdentityProvider(
                        provider.GetRequiredService<IOsCredentialStore>())),
                provider.GetRequiredService<InstallationResetRestoreCredentialCleanup>(),
                provider.GetRequiredService<IOsCredentialStore>(),
                new GrimoireTransitions.GrimoireOfflineTransitionJournalAnchorStore(
                    provider.GetRequiredService<IOsCredentialStore>()),
                ArcanumPaths.GrimoireDatabaseFile));

        // One typed deferred resolver preserves the restricted planning paths without turning the
        // full-reset protocol into a pair of opaque callback factories.
        services.TryAddScoped<IInstallationResetDeferredServices>(provider =>
            new InstallationResetDeferredServices(provider));

        services.TryAddScoped(static _ =>
            new InstallationResetControlPaths(ArcanumPaths.GrimoireDirectory));

        services.TryAddScoped<InstallationResetService>();

        services.TryAddScoped<IInstallationResetService>(provider =>
            provider.GetRequiredService<InstallationResetService>());

        services.TryAddScoped<IInstallationResetOnlineDataHandoff>(provider =>
            provider.GetRequiredService<InstallationResetService>());

        services.TryAddScoped<IInstallationResetLockedService>(provider =>
            provider.GetRequiredService<InstallationResetService>());

        services.TryAddScoped<IInstallationResetStoppedHostPlanner>(provider =>
            provider.GetRequiredService<InstallationResetService>());

        // The guarded repair of a damaged pre-database installation identity. It takes the installation
        // lock itself, so it is registered over the stopped-host data service and the credential store
        // and nothing that opens a Grimoire.
        services.TryAddScoped(static provider =>
            new InstallationIdentityRepair(
                provider.GetRequiredService<IOsCredentialStore>(),
                provider.GetRequiredService<IInstallationStartupProbe>(),
                provider.GetRequiredService<IInstallationResetStoppedHostDataService>(),
                ArcanumPaths.GrimoireDirectory,
                ArcanumPaths.GrimoireDatabaseFile));

        // The recovery chain a resumed global reset runs before it opens the Grimoire for anything
        // else, shared with the serving host so there is one rule against opening a database over an
        // active offline transition.
        services.AddInstallationResetPreBootstrapRecovery();

        // Resolved lazily by the stopped-host data service, for the global and all scopes only. The
        // workspace scope never constructs either of the two below and never reads the master key.
        AddStoppedHostCovenantAuthority(services);

        // Lends the held installation lock to the transition journal's phase authority for one call, so
        // the reset service receives the exact held lock explicitly and never looks one up.
        services.TryAddSingleton<InstallationResetMaintenanceLockAccessor>();

        services.TryAddScoped(static provider =>
            new StoppedHostLockLender(
                provider.GetRequiredService<InstallationResetMaintenanceLockAccessor>(),
                ArcanumPaths.GrimoireDatabaseFile));

        // The reset-only protected erasure. Never registered as IDataRetentionService: the CLI
        // container still has none, and this type refuses every operation but a factory reset, and
        // acts only on an operation an authenticated reset record claimed.
        services.TryAddScoped(static provider =>
            new StoppedHostFactoryErasure(
                provider.GetRequiredService<ArcanumDbContext>(),
                provider.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(),
                provider.GetRequiredService<ILongRunningOperationStore>(),
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<DataRetentionService>>(),
                provider.GetRequiredService<ICovenantLabeledArtifactTransactionGuard>(),
                provider.GetRequiredService<ICovenantOperationGate>(),
                provider.GetRequiredService<CovenantErasureCoordinator>(),
                provider.GetRequiredService<CovenantRequestedOperationStarter>(),
                provider.GetRequiredService<LongRunningOperationOwnership>(),
                provider.GetRequiredService<CovenantResetCheckpointInitiator>(),
                provider.GetRequiredService<ICovenantFactoryErasureApplyRequestDigestCalculator>(),
                provider.GetRequiredService<ICovenantErasureEffectDigestCalculator>(),
                provider.GetRequiredService<IInstallationResetActiveStore>(),
                provider.GetRequiredService<GrimoireOfflineTransitionLifecycleStore>(),
                provider.GetRequiredService<InstallationResetMaintenanceLockAccessor>(),
                provider.GetRequiredService<StoppedHostCovenantAuthority>(),
                provider.GetRequiredService<IStoppedHostGrimoireConnectionFactory>(),
                provider.GetRequiredService<CovenantErasureStartupRecoveryOwnerAdopter>(),
                provider.GetRequiredService<IGrimoireOfflineTransitionHandlerDispatch>(),
                provider.GetRequiredService<ICovenantConnectionDrain>()));

        return services;
    }

    /// <summary>
    /// Registers the host-coordinated encrypted backup planner, snapshotter, archive codec, and service.
    /// </summary>
    public static IServiceCollection AddArcanumBackup(this IServiceCollection services)
    {
        services.AddArcanumClientMutationCoordination();

        services.AddMemoryErasureKeyring();

        AddStoppedHostCovenantAuthority(services);

        services.TryAddSingleton(BackupStatePaths.Default);

        services.TryAddSingleton<BackupInventoryPlanner>();

        services.TryAddSingleton<BackupDatabaseSnapshotter>();

        services.TryAddSingleton<BackupArchiveCodec>(
            static _ => new BackupArchiveCodec());

        services.TryAddSingleton<IBackupSecretSnapshotReader>(serviceProvider =>
            new BackupSecretSnapshotReader(
                serviceProvider.GetRequiredService<IOsCredentialStore>(),
                serviceProvider.GetRequiredService<DataProtectionSecretStore>()));

        services.TryAddScoped<IBackupService>(serviceProvider =>
            new BackupService(
                serviceProvider.GetRequiredService<BackupStatePaths>(),
                serviceProvider.GetRequiredService<BackupInventoryPlanner>(),
                serviceProvider.GetRequiredService<BackupDatabaseSnapshotter>(),
                serviceProvider.GetRequiredService<BackupArchiveCodec>(),
                serviceProvider.GetRequiredService<IBackupSecretSnapshotReader>(),
                serviceProvider.GetRequiredService<TimeProvider>(),
                serviceProvider.GetRequiredService<IGrimoireDbPassphraseSource>(),
                new DeferredBackupOperationCoordinator(serviceProvider),
                new DeferredBackupOperationStore(serviceProvider),
                ResolveCovenantBackupServices(serviceProvider)));

        services.TryAddEnumerable(
            ServiceDescriptor.Scoped<
                ILongRunningOperationRecoveryHandler,
                BackupCreateRecoveryHandler>());

        services.TryAddScoped<IBackupRestoreService>(serviceProvider =>
            new BackupRestoreService(
                serviceProvider.GetRequiredService<BackupStatePaths>(),
                serviceProvider.GetRequiredService<BackupArchiveCodec>(),
                serviceProvider.GetRequiredService<ISecretStore>(),
                async (request, passphrase, cancellationToken) =>
                {
                    // Dispose the backup's operation ledger and its open Grimoire connection
                    // before restore renames the live installation directory.
                    await using AsyncServiceScope scope = serviceProvider.CreateAsyncScope();

                    IBackupService backup = scope.ServiceProvider.GetRequiredService<IBackupService>();

                    return await (backup is BackupService physical
                            ? physical.CreateSafetyBackupAsync(request, passphrase, cancellationToken)
                            : backup.CreateAsync(request, passphrase, cancellationToken))
                        .ConfigureAwait(false);
                },
                serviceProvider.GetRequiredService<TimeProvider>(),
                serviceProvider.GetRequiredService<GrimoireSchemaInstaller>(),

                // The read-only port alone: a restore reads the destination's erasure key and never
                // creates one, and it is resolved whether or not the Covenant arm is composed below.
                serviceProvider.GetRequiredService<IMemoryErasureKeyProvider>(),
                new BackupRestoreServiceOptions
                {
                    FileEncryptionKeys = serviceProvider.GetRequiredService<FileEncryptionKeyProvider>(),

                    EmbeddingDimensions = ArcanumSettingClamps.EmbeddingsDimensions(
                        serviceProvider
                            .GetService<IOptionsMonitor<ArcanumSettings>>()?
                            .CurrentValue.ResolveEmbeddings().Dimensions
                        ?? new EmbeddingSettings().Dimensions),

                    // Present only while the gate is on. Absent is not a degraded protected import,
                    // it is the pre-Covenant plaintext path that installations without the feature
                    // have always used.
                    SelectiveImport = ResolveSelectiveImport(serviceProvider),

                    // Same rule for the full-restore arm: absent means this installation has never
                    // held protected state, so there is nothing to reconcile and nothing to close.
                    RestoreStaging = ResolveRestoreStaging(serviceProvider),
                },
                serviceProvider.GetRequiredService<InstallationMaintenanceCoordination>()));

        return services;
    }

    /// <summary>
    /// Resolves the disclosure and lease capabilities a protected physical backup runs under.
    /// </summary>
    /// <remarks>
    /// Null when the gate is off, which is the pre-Covenant backup this installation has always
    /// taken. A partially resolved set is deliberately not possible: a disclosure boundary without a
    /// lease would account for a read nothing fenced.
    /// </remarks>
    private static CovenantBackupServices? ResolveCovenantBackupServices(IServiceProvider serviceProvider)
    {
        bool enabled = serviceProvider
            .GetService<IOptionsMonitor<ArcanumSettings>>()?
            .CurrentValue.Features.Covenant
            ?? false;

        if (!enabled)
        {
            return null;
        }

        ICovenantOperationGate? gate = serviceProvider.GetService<ICovenantOperationGate>();

        ICovenantDisclosureJournal? journal = serviceProvider.GetService<ICovenantDisclosureJournal>();

        return gate is null || journal is null
            ? null
            : new CovenantBackupServices(
                gate,
                new CovenantBackupDisclosureBoundary(
                    journal,
                    () => Guid.TryParse(
                        serviceProvider
                            .GetRequiredService<CovenantAuthoritySnapshotProvider>()
                            .Current?.InstallationIdentity,
                        out Guid installationId)
                        ? installationId
                        : Guid.Empty,
                    serviceProvider.GetRequiredService<TimeProvider>()));
    }

    private static void AddHostProcessToolsRecoveryStartupClassifier(IServiceCollection services)
    {
        services.TryAddSingleton<IHostProcessToolsRecoveryStartupClassifier>(
            static sp => new HostProcessToolsRecoveryStartupClassifier(
                sp.GetRequiredService<IHostProcessToolsMarkerStore>(),
                sp.GetRequiredService<IHostProcessToolsEnvironmentProbe>(),
                sp.GetRequiredService<IHostProcessToolsMarkerPairJoiner>()));
    }

    private static void AddStoppedHostCovenantAuthority(IServiceCollection services)
    {
        AddHostProcessToolsRecoveryStartupClassifier(services);

        services.TryAddScoped(static provider =>
            new StoppedHostCovenantAuthority(
                provider.GetRequiredService<CovenantRuntimeGenerationProvider>(),
                provider.GetRequiredService<CovenantAvailability>(),
                provider.GetRequiredService<CovenantEnvelopeMasterKeyProvider>(),
                provider.GetRequiredService<IHostProcessToolsRecoveryStartupClassifier>(),
                provider.GetRequiredService<CovenantHealthyCatalogErasureGuard>(),
                provider.GetRequiredService<ISecretStore>()));
    }

    /// <summary>
    /// Resolves the protected selective-import path, or reports that this installation has none.
    /// </summary>
    /// <remarks>
    /// Null is a real answer rather than a failure. With <c>Arcanum:Features:Covenant</c> off there is
    /// no operation gate to drain against and no protected state to fence, and a restore that demanded
    /// them anyway would refuse an import that has always been allowed.
    /// </remarks>
    private static CovenantSelectiveImportServices? ResolveSelectiveImport(IServiceProvider serviceProvider)
    {
        bool enabled = serviceProvider
            .GetService<IOptionsMonitor<ArcanumSettings>>()?
            .CurrentValue.Features.Covenant
            ?? false;

        if (!enabled)
        {
            return null;
        }

        return new CovenantSelectiveImportServices(
            serviceProvider.GetRequiredService<ICovenantOperationGate>(),
            new ProtectedArtifactTransferStore(
                CovenantSqliteConnectionInitializer.Instance,
                serviceProvider.GetRequiredService<TimeProvider>(),
                serviceProvider.GetRequiredService<IEncryptedBlobStore>()))
        {
            StoppedHostAuthority = serviceProvider.GetRequiredService<StoppedHostCovenantAuthority>(),
        };
    }

    /// <summary>
    /// Resolves the staged protected-state reconciliation path for a full restore.
    /// </summary>
    /// <remarks>
    /// All five capabilities or none. A restore that held the gate but had no marker lifecycle would
    /// close admission and then be unable to prove what it owed the Campaign roots it displaced, and a
    /// restore that could publish an authenticated journal without an owner to put in it would name an
    /// operation nothing holds. The anchor store and the identity provider are constructed here rather
    /// than registered, for the same reason the startup recovery composes its own: the credential
    /// accounts they own are namespaced to one profile root, and a container-wide singleton bound to
    /// <c>ArcanumPaths</c> could not honour a bootstrap that was handed a different one.
    /// </remarks>
    private static CovenantRestoreStagingServices? ResolveRestoreStaging(IServiceProvider serviceProvider)
    {
        bool enabled = serviceProvider
            .GetService<IOptionsMonitor<ArcanumSettings>>()?
            .CurrentValue.Features.Covenant
            ?? false;

        if (!enabled)
        {
            return null;
        }

        ICovenantOperationGate? gate = serviceProvider.GetService<ICovenantOperationGate>();

        ICampaignPathMarkerLifecycle? markers = serviceProvider.GetService<ICampaignPathMarkerLifecycle>();

        IOsCredentialStore? credentials = serviceProvider.GetService<IOsCredentialStore>();

        if (gate is null || markers is null || credentials is null)
        {
            return null;
        }

        BackupRestoreJournalInstallationIdentityProvider identities = new(credentials);

        BackupRestoreJournalKeyProvider keys = new(credentials);

        return new CovenantRestoreStagingServices(
            gate,
            markers,
            new BackupRestoreJournalAnchorStore(credentials, keys, identities),
            identities,
            keys,
            new BackupRestoreEffectDigestCalculator());
    }

    /// <summary>
    /// Registers daemon job registry, execution history, runner, config-backed <see cref="IDaemonJob"/> instances, and the Unseen Servant scheduler.
    /// </summary>
    public static IServiceCollection AddArcanumDaemonServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<InMemoryDaemonExecutionRepository>();

        services.AddSingleton<IDaemonExecutionRepository>(static services =>
            services.GetRequiredService<InMemoryDaemonExecutionRepository>());

        services.AddSingleton<IDaemonExecutionMutationGate>(static services =>
            services.GetRequiredService<InMemoryDaemonExecutionRepository>());

        services.AddSingleton<DaemonJobRegistry>();

        services.AddSingleton<IDaemonRegistry>(static sp => sp.GetRequiredService<DaemonJobRegistry>());

        services.AddSingleton<IDaemonRunner, DaemonRunner>();

        services.AddSingleton<UnseenServantJobTracker>();

        services.AddSingleton<IUnseenServantJobTracker>(static sp => sp.GetRequiredService<UnseenServantJobTracker>());

        List<UnseenServantJob> jobs =
            ConfigurationBootstrapper.LoadArcanumSettings(
                () => configuration.GetSection("Arcanum").Get<ArcanumSettings>()
                    ?? new ArcanumSettings()).Daemon.Jobs;

        foreach (UnseenServantJob job in jobs)
        {
            UnseenServantJob captured = job;

            services.AddSingleton<IDaemonJob>(sp => new UnseenServantDaemonJob(captured, sp));
        }

        services.AddInstallationResetRecoveryAwareHostedService<UnseenServantService>();

        return services;
    }

    /// <summary>
    /// Registers Serilog file logging, Data Protection, the secret store, encrypted Grimoire database, and workspace scanning.
    /// </summary>
    public static IServiceCollection AddArcanumInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArcanumSettings settingsSnapshot =
            ConfigurationBootstrapper.LoadArcanumSettings(
                () => configuration.GetSection("Arcanum").Get<ArcanumSettings>()
                    ?? new ArcanumSettings());
        services.Configure<ArcanumSettings>(settings =>
            ConfigurationBootstrapper.CopySettings(settingsSnapshot, settings));

        services.TryAddSingleton<ConfigurationWriter>();

        services.AddSingleton<IDataRetentionPolicyStore, DataRetentionPolicyStore>();

        services.AddSingleton<WorkspaceCheckCapabilityReporter>();

        services.AddSingleton<IWorkspaceCheckCapabilityReporter>(
            static sp => sp.GetRequiredService<WorkspaceCheckCapabilityReporter>());

        services.AddSingleton<IWorkspaceCheckAdvertisementEligibility>(
            static sp => sp.GetRequiredService<WorkspaceCheckCapabilityReporter>());

        services.TryAddSingleton<ConfigurationValidator>();

        services.AddArcanumEyeOfTheWorld();

        services.AddSingleton<InMemoryLogRingBuffer>();

        services.AddSingleton<ILogRingBuffer>(static sp => sp.GetRequiredService<InMemoryLogRingBuffer>());

        services.AddSingleton<ILogQueryService, LogQueryService>();

        services.AddSingleton<IDaemonLogAttacher, DaemonLogAttacher>();

        services.AddSingleton<SerilogLogRingBufferSink>();

        // Register the ring-buffer sink before AddArcanumSerilog so deferred first-emit resolution succeeds.
        services.AddArcanumSerilog();

        services.AddSingleton<ManagedLogMutationGate>();

        services.AddSingleton<IManagedLogMutationGate>(static services =>
            services.GetRequiredService<ManagedLogMutationGate>());

        services.AddSingleton<IInferenceAuditLogger>(static services =>
            new InferenceAuditLogger(
                services.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(),
                services.GetRequiredService<ILogger<InferenceAuditLogger>>(),
                filePathOverride: null,
                managedLogMutationGate:
                    services.GetRequiredService<IManagedLogMutationGate>()));

        services.AddSingleton<IGuardrailAuditLogger>(static services =>
            new GuardrailAuditLogger(
                services.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(),
                services.GetRequiredService<ILogger<GuardrailAuditLogger>>(),
                filePathOverride: null,
                managedLogMutationGate:
                    services.GetRequiredService<IManagedLogMutationGate>()));

        services.AddDataProtection()
            .SetApplicationName("ArcanumCore")
            .PersistKeysToOwnerOnlyKeyRing();

        services.AddSingleton<IApiKeyDigestCache, ApiKeyDigestCache>();

        services.AddArcanumSecretStore();

        services.AddArcanumBackup();

        services.AddSingleton<IWebResearchApiKeyResolver, WebResearchApiKeyResolver>();

        services.AddSingleton<WebPageContentExtractor>();

        services.AddSingleton<IWebResearchProvider, PerplexityWebProvider>();

        services.AddSingleton<IWebResearchProvider, LocalHttpWebProvider>();

        services.AddSingleton<IWebResearchProviderCatalog, WebResearchProviderCatalog>();

        services.AddHttpClient(
                WebResearchConstants.PerplexityHttpClientName,
                static client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(static () =>
            {
                SocketsHttpHandler handler =
                    OutboundUrlGuard.CreateUntrustedEgressHandler();
                handler.AutomaticDecompression =
                    global::System.Net.DecompressionMethods.All;
                return handler;
            });

        services.AddHttpClient(
                WebResearchConstants.LocalHttpClientName,
                static client => client.Timeout = Timeout.InfiniteTimeSpan)
            // Direct-read URLs can contain secret query data. Provider-owned logs
            // intentionally report only bounded outcome codes and never raw URLs.
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(static () =>
            {
                SocketsHttpHandler handler =
                    OutboundUrlGuard.CreateUntrustedEgressHandler();
                handler.AutomaticDecompression =
                    global::System.Net.DecompressionMethods.All;
                return handler;
            });

        services.AddSingleton<IWard, WardGate>();
        services.AddScoped<ISanctumGuard, SanctumGuard>();
        services.AddSingleton<IProcessResourceLimiter, ProcessResourceLimiter>();
        services.AddSingleton<IGrimoireDbPassphraseSource, GrimoireDbPassphraseSource>();
        services.AddSingleton<IGrimoireDbReadiness, GrimoireDbReadiness>();
        services.AddSingleton<WeaveIndexAvailability>();

        services.AddSingleton<ICovenantSqliteConnectionInitializer>(
            static _ => CovenantSqliteConnectionInitializer.Instance);

        services.AddSingleton<IGrimoireSchemaDataInitializer, CoreGrimoireSchemaDataInitializer>();

        services.AddSingleton<IGrimoireSchemaDataInitializer, CovenantCanonicalSchemaDataInitializer>();

        services.AddSingleton<IGrimoireSchemaDataInitializer, CovenantAcceleratorSchemaDataInitializer>();

        services.AddSingleton<IGrimoireSchemaDataInitializer, GuildCanonicalSchemaDataInitializer>();

        services.AddSingleton<GrimoireSchemaDataInitializers>();

        services.AddSingleton(static _ => GrimoireSchemaTierOwnershipRegistry.CreateDefault());

        services.AddSingleton<GrimoireSchemaManifestInspector>();

        // The chains say which versions each tier has had and how to reach the one this binary
        // declares. Injected rather than read statically so the installer has exactly one source of
        // that answer, and so a suite can drive a longer chain through the same entry point.
        services.AddSingleton(static _ => GrimoireSchemaVersionChains.Default);

        services.AddSingleton<GrimoireSchemaInstaller>();

        services.AddSingleton<GrimoireSchemaBackfillRunner>();

        services.AddScoped<GrimoireSchemaTransitionCoordinator>();

        // One table for the whole host: a Covenant capability is registered by the API pipeline and
        // taken by the in-process MCP server, and those two run on different tasks.
        services.AddSingleton<CovenantToolCapabilityRegistry>();

        // The one bridge from Arcanum:Features:Covenant to the in-memory gate every Covenant path
        // reads. Registered as a singleton and started as a hosted service so the same instance owns
        // the subscription it later disposes; two instances would leave one publishing after
        // shutdown, and a disable is the one publication that must not be lost.
        services.AddSingleton<CovenantFeatureConfigurationPublisher>();

        services.AddCovenantAuthority();

        services.AddCampaignPathIdentity();

        services.AddMemoryErasureKeyring();

        // Only the host may create the erasure key: erase prepare and reset-key are its callers, and
        // neither runs in the CLI or restore container.
        services.TryAddSingleton<IMemoryErasureKeyCreator>(
            static sp => sp.GetRequiredService<MemoryErasureKeyring>());

        services.AddCovenantPersistence();

        // Host only, like the Saga and Lexicon erases: prepare may create the erasure key, and only the
        // host may. One scoped instance answers both the erase port and the preparer whose installation
        // read lease the prepare route's protected response holds; it runs on the scope's own Covenant
        // connection.
        services.AddScoped(static sp => new CovenantEntryErasureService(
            sp.GetRequiredService<ICovenantConnectionSource>(),
            sp.GetRequiredService<IMemoryErasureKeyCreator>(),
            sp.GetRequiredService<IMemoryErasureKeyProvider>(),
            sp.GetRequiredService<ICovenantEnvelopeCodec>(),
            sp.GetRequiredService<MemoryErasureScrubber>(),
            sp.GetRequiredService<ICovenantOperationGate>(),
            sp.GetRequiredService<ICovenantSqliteConnectionInitializer>(),
            sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<CovenantAvailabilityRepublisher>(),
            sp.GetRequiredService<ILogger<CovenantEntryErasureService>>(),
            sp.GetRequiredService<IMemoryDelegationMutationBarrier>()));

        services.AddScoped<ICovenantEntryErasureService>(
            static sp => sp.GetRequiredService<CovenantEntryErasureService>());

        services.AddScoped<ICovenantEntryErasurePreparer>(
            static sp => sp.GetRequiredService<CovenantEntryErasureService>());

        services.AddScoped<IDivinationService, DivinationService>();

        services.AddScoped<ISessionDivinationService, SessionDivinationService>();
        services.AddScoped(
            static sp => new EmbeddingsResetService(
                sp.GetRequiredService<ArcanumDbContext>(),
                sp,
                sp.GetRequiredService<ICovenantSensitiveArtifactPurger>(),
                sp.GetRequiredService<IMemoryDelegationMutationBarrier>()));
        services.AddScoped<ITapestryStore, TapestryStore>();
        services.AddScoped<ITapestryRetriever, TapestryRetriever>();
        services.AddScoped<SessionAttachmentIndexRepository>();
        services.AddScoped<ISessionAttachmentIndexWriter>(
            static sp => sp.GetRequiredService<SessionAttachmentIndexRepository>());
        services.AddScoped<SessionAttachmentIndexProcessor>();
        services.AddScoped<ISessionAttachmentRetrievalService, SessionAttachmentRetrievalService>();
        // Phase 7 — read-only RAG / The Weave inspector over the existing workspace chunk tables. Scoped
        // because it depends on the scoped ArcanumDbContext; never triggers indexing or mutates state.
        services.AddScoped<IWorkspaceIndexInspectorService, WorkspaceIndexInspectorService>();
        services.AddSingleton<SpellWeaveCache>();
        services.AddSingleton<LongRunningOperationReconciliationStatus>();

        services.TryAddSingleton<InstallationResetMaintenanceLockAccessor>();

        services.AddSingleton<InstallationResetApiAdmission>();

        services.TryAddSingleton<IInstallationResetMaintenanceLockAccessor>(
            static sp => sp.GetRequiredService<InstallationResetMaintenanceLockAccessor>());

        services.TryAddScoped(
            static sp => new InstallationResetActiveStore(
                ArcanumPaths.GrimoireDirectory,
                sp.GetRequiredService<IOsCredentialStore>()));

        services.AddScoped<IInstallationResetDatabaseIdentityReader,
            InstallationResetDatabaseIdentityReader>();

        // The coordinator checks a legacy record against the roots this installation would plan, the
        // same ones the CLI composition registers for the service.
        services.TryAddScoped<IInstallationResetStateRoots>(static _ =>
            InstallationResetStateRoots.Default);

        services.AddScoped<IInstallationResetHostHandoffCoordinator,
            InstallationResetHostHandoffCoordinator>();

        services.AddInstallationResetPreBootstrapRecovery();

        services.AddSingleton(
            static sp => new GrimoireDatabaseHostedService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<ISecretStore>(),
                sp.GetRequiredService<IGrimoireDbPassphraseSource>(),
                ArcanumPaths.GrimoireDirectory,
                sp.GetRequiredService<InstallationResetMaintenanceLockAccessor>(),
                sp.GetRequiredService<IInstallationResetStartupRecovery>(),
                sp.GetRequiredService<HostLockSerilogFileSink>(),
                cancellationToken => ArcanumMasterKeyBootstrapper.PrepareMasterApiKeyAsync(
                        sp.GetRequiredService<ISecretStore>(),
                        sp.GetRequiredService<IOsCredentialStore>(),
                        sp.GetRequiredService<IApiKeyDigestCache>(),
                        static () => File.Exists(ArcanumPaths.GrimoireDatabaseFile),
                        cancellationToken),
                sp.GetRequiredService<InstallationResetApiAdmission>(),
                sp.GetRequiredService<InstallationMaintenanceCoordination>(),
                sp.GetRequiredService<IGrimoireOfflineTransitionStartupRecovery>(),
                sp.GetService<IGrimoirePostTopologyStartupAction>()));

        services.AddHostedService(
            static sp => sp.GetRequiredService<GrimoireDatabaseHostedService>());

        // Keep the singleton resolvable above for snapshot composition, but start its subscription
        // only after the lock-first host has authenticated the active installation identity and
        // published the converged schema. A configured true value must never become visible from a
        // database whose expected identity has not passed verification.
        services.AddHostedService(
            static sp => sp.GetRequiredService<CovenantFeatureConfigurationPublisher>());

        services.AddHostedService<PidFileService>();

        // Establish whether ciphertext already requires a recoverable file-encryption key before
        // any background producer can write a blob. Fresh installations remain credential-free
        // until the first write; an uncertain inventory fails closed before secure storage opens.
        services.AddInstallationResetRecoveryAwareHostedService<FileEncryptionKeyBootstrapHostedService>();

        services.AddSingleton<GuildInboundPeerRegistry>(static sp => new(
            sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(),
            sp.GetRequiredService<RetroDownfall.Arcanum.Core.Security.IApiKeyDigestCache>(),
            journal: sp.GetRequiredService<GuildInboundPeerDenialJournal>()));

        services.AddGuildLocalExecution();

        // Must run after the encrypted Grimoire is migrated and before durable workloads below
        // begin accepting potentially conflicting work.
        services.AddInstallationResetRecoveryAwareHostedService<LongRunningOperationStartupHostedService>();

        // One-shot pending attachment GC; runs after Grimoire schema bootstrap above.
        services.AddInstallationResetRecoveryAwareHostedService<SessionAttachmentPendingGcHostedService>();

        // Reset-aware rather than plain, so a pass cannot open a transaction against a dataset the
        // installation is in the middle of replacing. Registered on the server host alone: the CLI
        // composition is short-lived, and a sweep that started with a command and died with it would
        // drain a backlog only for whoever happened to run one.
        services.AddInstallationResetRecoveryAwareHostedService<CovenantMaintenanceHostedService>();

        services.AddInstallationResetRecoveryAwareHostedService<GuildMaintenanceHostedService>();

        // Journal-gated rather than availability-gated, which is the opposite of the sweep above and
        // deliberately so. A tier with a version run in flight is not healthy by design, so a driver
        // that waited for health could never run the sweep that restores it; for Core, whose run
        // stands its dependents down, that would leave the installation unrepairable by the only
        // process able to repair it.
        services.AddInstallationResetRecoveryAwareHostedService<GrimoireSchemaTransitionHostedService>();

        services.AddInstallationResetRecoveryAwareHostedService<QuantizedEmbeddingBackfillService>();

        // RAG Phase 2/3 — Entry Weaving and Workspace Indexing both idle (no-op) until
        // Arcanum:Features:SessionSearch / CodebaseRetrieval are enabled, so registering them
        // unconditionally is safe on the hot path. Registered after
        // GrimoireDatabaseHostedService so the Grimoire (and The Weave's schema) is guaranteed ready
        // before either service's first tick can run any query.
        services.AddInstallationResetRecoveryAwareHostedService<EntryWeavingService>();

        services.AddSingleton<SessionAttachmentIndexingService>();
        services.AddSingleton<ISessionAttachmentIndexQueue>(
            static sp => sp.GetRequiredService<SessionAttachmentIndexingService>());
        services.AddInstallationResetRecoveryAwareHostedService<SessionAttachmentIndexingService>();

        services.AddSingleton<IWorkspaceFileWatcherFactory, WorkspaceFileWatcherFactory>();
        services.AddSingleton<WorkspaceIndexingService>();
        services.AddSingleton<IWorkspaceIndexingService>(static sp => sp.GetRequiredService<WorkspaceIndexingService>());
        services.AddSingleton<IWorkspaceIndexRuntimeStatusProvider>(static sp => sp.GetRequiredService<WorkspaceIndexingService>());
        services.AddInstallationResetRecoveryAwareHostedService<WorkspaceIndexingService>();

        // RAG Phase 4 — Saga extraction is event-driven (enqueued by WizardIntelligenceProvider after a
        // successful turn), not polling, so registering it unconditionally is safe on the hot path.
        // Registered as a singleton (not just a hosted service) so the hub can resolve it directly to
        // call EnqueueExtraction, mirroring WorkspaceIndexingService's singleton+hosted-factory pattern.
        services.AddSingleton<SagaExtractionService>(static sp =>
            new SagaExtractionService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(),
                sp.GetRequiredService<IGrimoireConnectionAdmissionGate>(),
                sp.GetRequiredService<ILogger<SagaExtractionService>>()));
        services.AddInstallationResetRecoveryAwareHostedService<SagaExtractionService>();

        // The Tapestry (§21.11) — idles unless Arcanum:Features:Tapestry is enabled, so registering it
        // unconditionally is free on the hot path. Registered after GrimoireDatabaseHostedService so
        // The Weave's schema is guaranteed ready before the first sweep.
        services.AddScoped<ITapestrySummarizer, TapestrySummarizer>();
        services.AddSingleton<ITapestryProviderValidator, TapestryProviderValidator>();
        services.AddSingleton<ITapestryClusterer, RetroDownfall.Arcanum.Core.Weave.Tapestry.Raptor.RaptorClusterer>();

        // One record of failed builds for the whole process, because the weaver that consults it is
        // created per sweep.
        services.AddSingleton<TapestryBuildBackoff>();
        services.AddScoped<TapestryWeaver>();
        services.AddInstallationResetRecoveryAwareHostedService<TapestryWeavingService>();

        services.AddInstallationResetRecoveryAwareHostedService<ArcanumSettingsClampStartupLogger>();

        services.AddInstallationResetRecoveryAwareHostedService<ArcanumSecurityStartupChecks>();

        // Options must be fully configured here — pooled contexts reject OnConfiguring mutations
        // (including AddInterceptors). Passphrase is set by GrimoireDatabaseHostedService before
        // the first request resolves a context from the pool.
        services.AddDbContextPool<ArcanumDbContext>(
            (sp, options) => ArcanumDbContextOptionsConfigurator.Configure(
                options,
                sp.GetRequiredService<IGrimoireDbPassphraseSource>(),
                sp.GetRequiredService<IGrimoireOrdinaryConnectionLifecycle>(),
                sp.GetRequiredService<ICovenantConnectionDrain>(),
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>()),
            poolSize: 32);

        services.AddScoped<IUnseenServantWatermarkStore, UnseenServantWatermarkStore>();

        services.AddScoped<IIdempotencyStore, IdempotencyStore>();

        services.AddScoped<IIdempotencyClaimStore, IdempotencyClaimStore>();

        services.AddScoped<ITurnRunWriter, TurnRunWriter>();

        services.AddScoped<IBudgetReservationService, BudgetReservationService>();

        services.AddScoped<LongRunningOperationStore>();

        services.AddScoped<ILongRunningOperationStore>(
            static sp => sp.GetRequiredService<LongRunningOperationStore>());

        services.AddScoped<ILongRunningOperationGenericRecoveryDiscovery>(
            static sp => sp.GetRequiredService<LongRunningOperationStore>());

        services.AddScoped<ILongRunningOperationOwnerRecoveryDiagnostics>(
            static sp => sp.GetRequiredService<LongRunningOperationStore>());

        services.AddScoped<ILongRunningOperationClassifiedRecoveryLeaseAcquisition>(
            static sp => sp.GetRequiredService<LongRunningOperationStore>());

        services.AddScoped<ILongRunningOperationSameOwnerLeaseResumption>(
            static sp => sp.GetRequiredService<LongRunningOperationStore>());

        // The same store, reached through the one contract whose evidence is a held installation
        // maintenance lock. Registered separately rather than folded into the Core contract, so an
        // expiry-free lease acquisition is not available to every caller of the ordinary store — and
        // resolved from the concrete type rather than by casting the interface, because a composition
        // that decorates the ordinary store is decorating ordinary behaviour, not this one.
        services.AddScoped<ILongRunningOperationMaintenanceLeaseAdoption>(
            static sp => sp.GetRequiredService<LongRunningOperationStore>());

        services.AddScoped<ILongRunningOperationCoordinator, LongRunningOperationCoordinator>();

        services.AddScoped<DataRetentionService>();

        services.AddScoped<IDataRetentionService>(
            static provider => provider.GetRequiredService<DataRetentionService>());

        services.AddScoped<IDataRetentionHostedSweep>(
            static provider => provider.GetRequiredService<DataRetentionService>());

        services.AddScoped<ILongRunningOperationRecoveryHandler, DataRetentionRecoveryHandler>();

        services.AddScoped<DataRetentionMutationRecoveryHandler>();

        services.AddScoped<ILongRunningOperationRecoveryHandler>(static sp =>
            sp.GetRequiredService<DataRetentionMutationRecoveryHandler>());

        services.AddScoped<IAuthenticatedCovenantErasureRecoveryHandler>(static sp =>
            sp.GetRequiredService<DataRetentionMutationRecoveryHandler>());

        services.AddScoped<DataRetentionFactoryResetRecoveryHandler>();

        services.AddScoped<ILongRunningOperationRecoveryHandler>(static sp =>
            sp.GetRequiredService<DataRetentionFactoryResetRecoveryHandler>());

        services.AddScoped<IAuthenticatedCovenantErasureRecoveryHandler>(static sp =>
            sp.GetRequiredService<DataRetentionFactoryResetRecoveryHandler>());

        services.AddInstallationResetRecoveryAwareHostedService<DataRetentionSweepHostedService>();

        services.AddScoped(static sp => new LongRunningOperationReconciler(
            sp.GetRequiredService<ILongRunningOperationStore>(),
            sp.GetServices<ILongRunningOperationRecoveryHandler>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<LongRunningOperationReconciler>>(),
            sp.GetRequiredService<LongRunningOperationOwnership>(),
            sp.GetRequiredService<ILongRunningOperationGenericRecoveryDiscovery>(),
            sp.GetRequiredService<ILongRunningOperationClassifiedRecoveryLeaseAcquisition>(),
            sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddScoped<IDurableOperationDiagnostics, DurableOperationDiagnostics>();

        // Issue #40: every kind in LongRunningOperationRecoveryRegistry owns a handler, so a stranded
        // operation reaches explicit recovery instead of falling through to "handler missing". A kind is
        // registered only together with the production code that creates its rows.
        services.AddSingleton<IGuildQuestRecoveryObserver, UnavailableGuildQuestRecoveryObserver>();

        services.AddScoped<ILongRunningOperationRecoveryHandler, GuildQuestRecoveryHandler>();

        services.AddScoped<ILongRunningOperationRecoveryHandler, SubagentRecoveryHandler>();
        services.AddScoped<ILongRunningOperationRecoveryHandler, MemoryEvaluationRecoveryHandler>();
        services.AddScoped<RetroDownfall.Arcanum.Core.ProvingGrounds.MemoryEvaluation.IMemoryEvaluationEvidenceStore, RetroDownfall.Arcanum.Infrastructure.Data.MemoryEvaluation.MemoryEvaluationEvidenceStore>();
        services.AddScoped<RetroDownfall.Arcanum.Core.ProvingGrounds.MemoryEvaluation.IMemoryEvaluationSourceReader, RetroDownfall.Arcanum.Infrastructure.Data.MemoryEvaluation.MemoryEvaluationSourceReader>();

        services.AddScoped<IBlobEncryptionMetadataStore, BlobEncryptionMetadataStore>();
        services.AddScoped<BlobEncryptionFileProcessor>();
        services.AddScoped<BlobEncryptionLifecycleService>();
        services.AddScoped<IBlobEncryptionLifecycleService>(
            static sp => sp.GetRequiredService<BlobEncryptionLifecycleService>());
        services.AddScoped<ILongRunningOperationRecoveryHandler, BlobEncryptionMigrationRecoveryHandler>();
        services.AddScoped<ILongRunningOperationRecoveryHandler, BlobEncryptionKeyRotationRecoveryHandler>();

        services.AddScoped<IUploadedFileRepository, UploadedFileRepository>();

        services.AddScoped<ISessionAttachmentStore, SessionAttachmentStore>();
        services.AddScoped<ISessionContextPinStore, SessionContextPinStore>();
        services.AddScoped<IAttachmentSourceResolver, AttachmentSourceResolver>();

        services.AddScoped<IBatchRepository, BatchRepository>();

        services.AddScoped<IBatchAccountingRecoveryStore, BatchAccountingRecoveryStore>();

        services.AddScoped<ISanctumBreachRepository, SanctumBreachRepository>();


        services.AddScoped<ISagaMemoryStore, SagaMemoryStore>();

        services.AddScoped<RetroDownfall.Arcanum.Core.Memory.IMemorySearchService, RetroDownfall.Arcanum.Infrastructure.Memory.MemorySearchService>();

        services.AddScoped<IMemoryRecallCandidateReader, MemoryRecallCandidateReader>();

        // Same lifetime and DbContext as the store: extraction's page gate and pre-embed check ask
        // the store's own connection what the insert chokepoint will later decide.
        services.AddScoped<SagaErasureWriteGate>();

        // Same lifetime as ISagaMemoryStore: this wraps that store's DbContext-backed calls directly,
        // and a service scoped any looser would hold that DbContext across a boundary the store itself
        // does not.
        services.AddScoped<ISagaCurationService, SagaCurationService>();

        services.AddScoped<ILongRestService, SagaLongRestService>();

        services.AddSingleton<LongRestSweepQueue>();
        services.AddSingleton<ILongRestSweepWake>(static sp => sp.GetRequiredService<LongRestSweepQueue>());

        services.AddScoped<LongRestLiveFenceReader>();

        services.AddScoped<LongRestDiscoveryStore>();

        services.AddScoped<ILongRestDiscoveryStore>(static sp => sp.GetRequiredService<LongRestDiscoveryStore>());

        services.AddScoped<ILongRestSweepStore, LongRestSweepStore>();

        services.AddScoped<ILongRestAttemptStore, LongRestAttemptStore>();

        services.AddScoped<LongRestSweepCoordinator>();

        services.AddScoped<ILongRestSweepCoordinator>(static sp => sp.GetRequiredService<LongRestSweepCoordinator>());

        services.AddScoped<ILongRestAdmittedSweep>(static sp => sp.GetRequiredService<LongRestSweepCoordinator>());

        services.AddScoped<ILongRunningOperationRecoveryHandler, LongRestSweepRecoveryHandler>();

        services.AddScoped<ISagaMemoryReviewService, SagaMemoryReviewService>();

        // Host only: the erase creates the erasure key on first use, and only the host may. Scoped with
        // the store, because it runs on the same DbContext connection the insert chokepoint uses.
        services.AddScoped<ISagaMemoryErasureService>(static provider =>
            new SagaMemoryErasureService(
                provider.GetRequiredService<ArcanumDbContext>(),
                provider.GetRequiredService<IMemoryErasureKeyCreator>(),
                provider.GetRequiredService<IMemoryErasureKeyProvider>(),
                provider.GetRequiredService<IMemoryErasureTokenCodec>(),
                provider.GetRequiredService<MemoryErasureScrubber>(),
                provider.GetRequiredService<ICovenantOperationGate>(),
                provider.GetRequiredService<IOperatorAuthorityContextIssuer>(),
                provider.GetRequiredService<ICovenantSqliteConnectionInitializer>(),
                provider.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(),
                provider.GetRequiredService<IMemoryDelegationMutationBarrier>()));

        // Host only, beside the erase services: release reads the key through the provider alone and
        // never creates it, on the same DbContext connection the write chokepoints use.
        services.AddScoped<IMemoryErasureRelease, MemoryErasureRelease>();

        // Host only, beside release: status, the scrub retry and key reset, on the same DbContext
        // connection. Key reset reaches the keyring as itself, because it is the one surface besides
        // erase prepare that may create the key, and status asks the keyring's metadata-only probe.
        services.AddScoped<IMemoryErasureAdministration, MemoryErasureAdministration>();

        services.AddScoped<IAttachmentMemoryProvenanceStore, AttachmentMemoryProvenanceStore>();

        services.AddScoped<LexiconService>();

        services.AddScoped<ILexiconService>(provider => provider.GetRequiredService<LexiconService>());

        services.AddScoped<ILexiconCurationService>(provider => provider.GetRequiredService<LexiconService>());

        services.AddScoped<ILexiconMemoryReviewService>(provider => provider.GetRequiredService<LexiconService>());

        // Host only, like the Saga erase: prepare creates the erasure key on first use, and only the host
        // may. The service activator hands these to LexiconService, whose erase verbs answer unavailable
        // in any container that does not compose them.
        services.AddScoped(static provider => new LexiconErasureDependencies(
            provider.GetRequiredService<IMemoryErasureKeyCreator>(),
            provider.GetRequiredService<IMemoryErasureTokenCodec>(),
            provider.GetRequiredService<MemoryErasureScrubber>(),
            provider.GetRequiredService<ICovenantOperationGate>(),
            provider.GetRequiredService<IOperatorAuthorityContextIssuer>(),
            provider.GetRequiredService<ICovenantSqliteConnectionInitializer>()));

        services.AddScoped<ILexiconErasureService>(provider => provider.GetRequiredService<LexiconService>());

        services.AddScoped<IAnnalsStore, AnnalsStore>();

        // One owner for the Campaign-scoped-memory gate, so retrieval and every inspection surface
        // cannot disagree about which scope a turn draws from.
        services.AddScoped<IMemoryScopeResolver, MemoryScopeResolver>();

        services.AddSingleton(TimeProvider.System);

        // One codec behind both token families, over the host clock: the erasure preflight times it
        // reports are stamped by the same clock that bounds the token.
        services.AddSingleton(static provider =>
            new MemoryReviewTokenCodec(provider.GetRequiredService<TimeProvider>()));

        services.AddSingleton<IMemoryReviewTokenCodec>(static provider =>
            provider.GetRequiredService<MemoryReviewTokenCodec>());

        services.AddSingleton<IMemoryErasureTokenCodec>(static provider =>
            provider.GetRequiredService<MemoryReviewTokenCodec>());

        // The post-commit erasure scrub opens its own unpooled read-write connection per attempt, so
        // one instance serves every erase.
        services.AddSingleton(static provider =>
            new MemoryErasureScrubber(
                provider.GetRequiredService<IGrimoireOrdinaryConnectionFactory>(),
                provider.GetRequiredService<ILogger<MemoryErasureScrubber>>()));

        // An explicit factory rather than a type registration: the Covenant mutation kernel is
        // internal, so the composed constructor cannot be reached by a reflective activator.
        services.AddScoped<IGrimoireRepository>(
            static sp => new GrimoireRepository(
                sp.GetRequiredService<ArcanumDbContext>(),
                sp.GetRequiredService<ISessionAttachmentStore>(),
                sp.GetRequiredService<ILogger<GrimoireRepository>>(),
                sp.GetRequiredService<IOptionsSnapshot<ArcanumSettings>>(),
                sp.GetService<CovenantMutationKernel>(),
                sp.GetService<CovenantAvailabilityRepublisher>(),
                sp.GetRequiredService<IGrimoireOrdinaryConnectionFactory>(),
                sp.GetRequiredService<ICovenantLabeledArtifactTransactionGuard>(),
                sp.GetRequiredService<IMemoryDelegationMutationBarrier>(),
                sp.GetRequiredService<CovenantProcessBootIdentity>()));

        // The narrow turn-begin port is deliberately a separate registration over the same scoped
        // instance. Resolving it through IGrimoireRepository would let any holder of the broad
        // interface reach Campaign-binding writes it has no business performing (§10.12).
        services.AddScoped<ISessionTurnBeginStore>(
            static sp => (GrimoireRepository)sp.GetRequiredService<IGrimoireRepository>());

        services.AddScoped<ISessionTurnClaimBeginStore>(
            static sp => (GrimoireRepository)sp.GetRequiredService<IGrimoireRepository>());

        services.AddScoped<ISessionTurnClaimReplayStore>(
            static sp => (GrimoireRepository)sp.GetRequiredService<IGrimoireRepository>());

        // The batch-aware finalizer is the same scoped instance again, exposed as the narrow
        // publication port so a caller cannot reach entry writes through it (§10.13).
        services.AddScoped<IGrimoireTurnCommitter>(
            static sp => (GrimoireRepository)sp.GetRequiredService<IGrimoireRepository>());
        services.AddScoped<ICampaignRepository>(
            static sp => new CampaignRepository(
                sp.GetRequiredService<ArcanumDbContext>(),
                sp.GetRequiredService<ILogger<CampaignRepository>>(),
                sp.GetRequiredService<IOptionsSnapshot<ArcanumSettings>>(),
                sp.GetRequiredService<ICovenantLabeledArtifactGuard>(),
                sp.GetRequiredService<IMemoryDelegationMutationBarrier>(),
                new CampaignRootRegistration(
                    sp.GetRequiredService<ICampaignRootIdentityKeyCreator>(),
                    sp.GetRequiredService<PhysicalCampaignRootOpener>())));
        services.AddScoped<IPromptRepository, PromptRepository>();
        services.AddScoped<IApprenticeRepository, ApprenticeRepository>();
        services.AddScoped<IConclaveArchmage>(static sp => sp.GetRequiredService<ConclaveArchmage>());
        services.TryAddSingleton<IDnsResolver, SystemDnsResolver>();
        // A Sending blocks until the remote agent reaches a terminal state, and remote work can run far
        // longer than HttpClient's 100-second default. Per issue #55 the bound is on establishing the
        // connection, not on the operation as a whole; caller/host cancellation ends the work.
        // Discovery has its own deadline (A2AClientService.DefaultDiscoveryTimeout), and every buffered
        // response is capped: the peer is a model-named host, and HttpClient's default buffer is 2 GiB.
        services.AddHttpClient(
                A2AClientService.OutboundHttpClientName,
                static client =>
                {
                    client.Timeout = Timeout.InfiniteTimeSpan;

                    client.MaxResponseContentBufferSize = A2AClientService.MaxRpcResponseBytes;
                })
            // A peer's agent-card URL can carry a token in a path segment, and default
            // IHttpClientFactory logging writes that URI at Information. Only A2AClientService's
            // own host-only diagnostics are permitted for this named client.
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(static () =>
                OutboundUrlGuard.CreateUntrustedEgressHandler(A2AClientService.OutboundConnectTimeout));
        services.AddSingleton<A2AClientService>();
        services.AddSingleton<IA2AClientService>(static sp => sp.GetRequiredService<A2AClientService>());
        services.AddSingleton<ArcanumA2AAgentHandler>();
        // Durable record of in-flight A2A correspondences, so a restart can cancel an orphaned remote
        // task and a peer's tasks/cancel still reaches the real Apprentice (issue #62).
        services.AddScoped<IA2ASendingLedger, A2ASendingLedger>();
        // A Sending has no deadline, so its ledger lease has to be renewed while this process holds it.
        // Unrenewed, background reconciliation reclaimed every Sending that ran past 15 minutes and
        // cancelled the peer's task out from under the call that was still awaiting it.
        services.AddSingleton<A2ASendingLeaseRenewer>();
        services.AddInstallationResetRecoveryAwareHostedService<A2ASendingLeaseRenewer>();
        // Delegated spend is read from those same durable records, so the day's external cost survives
        // the process that spent it and is never confused with local spend (issue #69).
        services.AddScoped<IExternalSpendLedger, A2AExternalSpendLedger>();
        services.AddScoped<ILongRunningOperationRecoveryHandler, A2AInboundSendingRecoveryHandler>();
        services.AddScoped<ILongRunningOperationRecoveryHandler, A2AOutboundSendingRecoveryHandler>();
        // Push notifications, off unless an operator turns them on: inbound, a peer's callback is honoured
        // and validated like any other egress; outbound, a Sending can stop holding a concurrency slot
        // while the remote works (issue #67).
        services.AddSingleton<A2APushNotificationRegistry>();
        services.AddSingleton<A2APushNotificationDispatcher>();
        services.AddSingleton<A2ASendingCallbackRegistry>();
        // The SDK resolves the task before it ever calls the handler, so a purely in-memory store made
        // every post-restart continuation and peer cancel unreachable however durable the Apprentice
        // underneath was (issue #68).
        services.AddSingleton<A2AServer>(static sp => new ArcanumA2AServer(
            sp.GetRequiredService<ArcanumA2AAgentHandler>(),
            new ArcanumA2ATaskStore(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<ILogger<ArcanumA2ATaskStore>>(),
                sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>()),
            new ChannelEventNotifier(),
            sp.GetRequiredService<A2APushNotificationRegistry>(),
            sp.GetRequiredService<ILogger<A2AServer>>(),
            new A2AServerOptions { AutoAppendHistory = true },
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>()));
        services.AddScoped<IChronosyncEngine, ChronosyncEngine>();
        services.AddSingleton<CampaignLoggerQueue>();
        services.AddSingleton<ICampaignLoggerQueue>(sp => sp.GetRequiredService<CampaignLoggerQueue>());
        services.AddInstallationResetRecoveryAwareHostedService<Loremaster>();

        services.AddInstallationResetRecoveryAwareHostedService<LongRestSweepHostedService>();
        services.AddSingleton<ChronicleHub>();
        services.AddSingleton<ApprenticeService>();
        services.AddSingleton<IApprenticeRuntime>(static sp => sp.GetRequiredService<ApprenticeService>());
        services.AddInstallationResetRecoveryAwareHostedService<ApprenticeService>();

        services.AddInstallationResetRecoveryAwareHostedService<GuildLocalQuestScheduler>();
        services.AddSingleton<IWorkspaceScanner, PhysicalWorkspaceScanner>();
        services.AddSingleton<IUnseenServantPacer, UnseenServantPacer>();
        services.AddSingleton<InMemoryEventBus>();
        services.AddSingleton<IEventBus>(static sp => sp.GetRequiredService<InMemoryEventBus>());
        services.AddSingleton<SseConnectionCounter>();
        services.AddSingleton<SseConnectionGate>();
        services.AddSingleton<PrometheusMetricsExporter>();

        services.AddHttpClient(
            WebhookCommLinkDispatcher.HttpClientName,
            (sp, client) =>
            {
                IOptionsMonitor<ArcanumSettings> opts = sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>();

                int timeoutSeconds = ArcanumSettingClamps.WebhookTimeoutSeconds(
                    opts.CurrentValue.ResolveCommLink().WebhookTimeoutSeconds);

                client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
            })
            // Default IHttpClientFactory logging includes the request URI. CommLink URLs can carry
            // credentials in path/query data, so only WebhookCommLinkDispatcher's host-only logs
            // are permitted for this named client.
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(static () => OutboundUrlGuard.CreateUntrustedEgressHandler());

        services.AddHttpClient(
            ArcanumBrowseWebConstants.HttpClientName,
            // Infinite by design, not by omission: HttpClient.Timeout bounds the whole request and
            // would cut a slow but still-progressing download, so ArcanumBrowseWebTool imposes an
            // IDLE deadline of its own (WebBrowsingIdleTimeoutSeconds) around the read instead.
            static client => client.Timeout = Timeout.InfiniteTimeSpan)
            // Browsed URLs may carry credentials in path/query data, so suppress
            // IHttpClientFactory's URI logging; the tool logs the host only.
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(static () => OutboundUrlGuard.CreateUntrustedEgressHandler());

        services.AddSingleton<WebhookCommLinkDispatcher>();

        services.AddSingleton<ICommLinkDispatcher>(static sp =>
        {
            WebhookCommLinkDispatcher webhook = sp.GetRequiredService<WebhookCommLinkDispatcher>();

            IReadOnlyList<ICommLinkDispatcher> sinks = [webhook];

            ILogger<CommLinkMultiplexer> logger = sp.GetRequiredService<ILogger<CommLinkMultiplexer>>();

            return new CommLinkMultiplexer(sinks, logger);
        });

        services.AddSingleton<ITrustedMcpWorkspaceStore, TrustedMcpWorkspaceStore>();

        services.AddSingleton<IMcpWorkspaceTrustPreviewer, McpWorkspaceTrustPreviewer>();

        services.AddSingleton(static sp =>
        {
            McpConnectionManager manager = new(
                sp.GetRequiredService<ILogger<McpConnectionManager>>(),
                sp.GetRequiredService<IHumanPromptRegistry>(),
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<IUnseenServantPacer>(),
                sp.GetRequiredService<IEventBus>(),
                sp.GetRequiredService<ITrustedMcpWorkspaceStore>(),
                sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(),
                sp.GetRequiredService<ILoggerFactory>());

            manager.ConfigureGlobalAdmission(
                sp.GetRequiredService<IGrimoireConnectionAdmissionGate>());

            return manager;
        });

        services.AddSingleton<IMcpConnectionManager>(static sp => sp.GetRequiredService<McpConnectionManager>());

        services.AddSingleton<IMcpGlobalInitializationCoordinator>(
            static sp => sp.GetRequiredService<McpConnectionManager>());

        services.AddInstallationResetRecoveryAwareHostedService<McpServerBootstrapHostedService>();

        services.AddSingleton<IHostWorkspaceContext, HostWorkspaceContext>();

        services.AddSingleton<IWorkspaceRegistry>(sp => new CampaignBackedWorkspaceRegistry(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IGrimoireDbReadiness>(),
            sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>()));

        services.AddScoped<ISessionRepository>(
            static sp => new SessionRepository(
                sp.GetRequiredService<ArcanumDbContext>(),
                sp.GetRequiredService<ISessionAttachmentStore>(),
                sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(),
                sp.GetRequiredService<IGrimoireOrdinaryConnectionFactory>(),
                sp.GetService<ISessionAttachmentIndexQueue>()));

        services.AddScoped<ISessionForkPreview>(static sp => (ISessionForkPreview)sp.GetRequiredService<ISessionRepository>());

        services.AddSingleton<SessionEventHub>();

        services.AddSingleton<IFileSystemBrowser, PhysicalFileSystemBrowser>();

        services.AddScoped<IFileSystemWriter, PhysicalFileSystemWriter>();

        services.AddSingleton<ISpellRepository, SpellRepository>();

        services.AddSingleton<IArcanumSpellCatalog, SpellCatalogService>();

        services.AddSingleton<ISpellCastPreviewService, SpellCastPreviewService>();

        services.AddArcanumResilience();

        return services;
    }

    /// <summary>
    /// Registers the provider resilience layer: the in-memory health tracker, the connectivity probe,
    /// the periodic probe scheduler, and a dedicated <c>"ProviderHealthProbe"</c> named <see cref="HttpClient"/>
    /// (short timeout, no connection pooling — never reuses the long-lived inference clients).
    /// Provider health and fallback mechanics are code-owned and active whenever providers exist.
    /// </summary>
    private static IServiceCollection AddArcanumResilience(this IServiceCollection services)
    {
        services.TryAddSingleton<IProviderHealthTracker, ProviderHealthTracker>();

        services.TryAddSingleton<IProviderHealthProbe, ProviderHealthProbe>();

        // Familiars: one runner for every spawn, and the status probe that reads each CLI's own
        // health surface. Both are inert until an operator configures a Familiar provider.
        services.TryAddSingleton<Familiars.IFamiliarProcessRunner, Familiars.FamiliarProcessRunner>();

        services.TryAddSingleton<Familiars.IFamiliarProbe, Familiars.FamiliarProbe>();

        services.AddHttpClient(
            ProviderHealthProbe.HttpClientName,
            (sp, client) =>
            {
                IOptionsMonitor<ArcanumSettings> opts = sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>();

                int timeoutSeconds = ArcanumSettingClamps.HealthProbeTimeoutSeconds(
                    ArcanumRuntimeDefaults.Resilience.HealthProbeTimeoutSeconds);

                client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
            })
            // Provider base URLs are operator-supplied and may carry credentials in path/query
            // data, so suppress IHttpClientFactory URI logging here too.
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(static () =>
            {
                SocketsHttpHandler handler = OutboundUrlGuard.CreateProviderEgressHandler();

                handler.PooledConnectionLifetime = TimeSpan.Zero;

                return handler;
            });

        services.AddInstallationResetRecoveryAwareHostedService<ProviderHealthProbeService>();

        return services;
    }

    /// <summary>
    /// The Covenant authority boundary: one authority issuer, one envelope key generation, one codec,
    /// one diagnostic tagger, and the single publisher that swaps them all at once.
    /// </summary>
    /// <remarks>
    /// Every one of these is a singleton holding process-wide key material or a process-wide authority
    /// view. A scoped codec would derive its own counters per request, and two counter sequences under
    /// one key is a repeated nonce.
    ///
    /// <para>The issuer lives in Core so it can reach the internal factories of the values it mints.
    /// Registering it here rather than there keeps composition in one place without letting any other
    /// assembly construct an operator authority context.</para>
    /// </remarks>
    private static IServiceCollection AddCovenantAuthority(this IServiceCollection services)
    {
        services.AddSingleton<IOperatorAuthorityContextIssuer>(
            static sp => new OperatorAuthorityContextIssuer(
                sp.GetRequiredService<ICovenantAuthoritySnapshotProvider>()));

        services.AddSingleton(
            static sp => new CovenantEnvelopeMasterKeyProvider(
                sp.GetRequiredService<CovenantRuntimeGenerationProvider>()));

        services.AddSingleton<ICovenantEnvelopeMasterKeyProvider>(
            static sp => sp.GetRequiredService<CovenantEnvelopeMasterKeyProvider>());

        services.AddSingleton<ICovenantEnvelopeCodec>(
            static sp => new CovenantEnvelopeCodec(
                sp.GetRequiredService<ICovenantEnvelopeMasterKeyProvider>(),
                sp.GetService<TimeProvider>() ?? TimeProvider.System));

        services.AddSingleton<ICovenantDiagnosticKeySource>(
            static sp => sp.GetRequiredService<CovenantEnvelopeMasterKeyProvider>());

        services.AddSingleton<ICovenantDiagnosticTagger>(
            static sp => new CovenantDiagnosticTagger(
                sp.GetRequiredService<ICovenantDiagnosticKeySource>()));

        services.AddSingleton(
            static sp => new CovenantAuthorityTransitionPublisher(
                sp.GetRequiredService<CovenantRuntimeGenerationProvider>(),
                sp.GetRequiredService<CovenantEnvelopeMasterKeyProvider>(),
                sp.GetRequiredService<CovenantAvailability>()));

        services.AddSingleton<ICovenantAuthorityTransitionPublisher>(
            static sp => sp.GetRequiredService<CovenantAuthorityTransitionPublisher>());

        services.AddSingleton<ICovenantCommittedTransitionPublisher>(
            static sp => sp.GetRequiredService<CovenantAuthorityTransitionPublisher>());

        return services.AddHostProcessToolsAuthority();
    }

    /// <summary>
    /// The host-process-tools taint boundary: one marker slot, one trusted environment probe, one
    /// pure joiner, and the process-wide policy the startup gate publishes into.
    /// </summary>
    /// <remarks>
    /// The policy is a singleton and is deliberately registered under both its concrete and interface
    /// types: the startup gate needs the publisher, every consumer needs only the read side, and both
    /// have to be the same instance or a consumer would read an unpublished default forever.
    ///
    /// <para>No transition service is registered. Enabling the escape hatch requires a stopped host,
    /// so it is composed by its own offline entry point against a connection that process owns, and a
    /// resolvable singleton would invite a running host to call it.</para>
    /// </remarks>
    private static IServiceCollection AddHostProcessToolsAuthority(this IServiceCollection services)
    {
        services.AddSingleton<HostProcessToolsRuntimePolicy>();

        services.AddSingleton<IHostProcessToolsRuntimePolicy>(
            static sp => sp.GetRequiredService<HostProcessToolsRuntimePolicy>());

        services.AddSingleton<IHostProcessToolsMarkerPairJoiner, HostProcessToolsMarkerPairJoiner>();

        services.AddSingleton<IHostProcessToolsMarkerStore>(
            static sp => new HostProcessToolsMarkerStore(sp.GetRequiredService<IOsCredentialStore>()));

        // An explicit factory with an optional options resolution: this probe runs during bootstrap
        // in containers that never bound the options pipeline, and a required resolution there would
        // turn a missing registration into a startup failure rather than a hardened default.
        services.AddSingleton<IHostProcessToolsEnvironmentProbe>(
            static sp => new HostProcessToolsEnvironmentProbe(
                sp.GetService<IOptions<ArcanumSettings>>()));

        return services;
    }

    /// <summary>
    /// Canonical Campaign identity: one root-identity key, one physical opener, and the two readers
    /// that turn a supplied directory into a registered Campaign.
    /// </summary>
    /// <remarks>
    /// The key provider and the opener are singletons because the key is process-wide and its OS
    /// credential read must happen once, not once per turn. The readers are scoped because they run
    /// through the scoped Grimoire connection.
    ///
    /// <para>The resolver itself lives in Api and is registered there, beside the endpoints that are its
    /// only callers. Registering it here would put a Campaign-authority decision in the container that
    /// Infrastructure composes for the CLI bootstrap, which has no HTTP boundary to establish it.</para>
    /// </remarks>
    private static IServiceCollection AddCampaignPathIdentity(this IServiceCollection services)
    {
        services.AddSingleton(
            static sp => new CampaignRootIdentityKeyProvider(
                sp.GetRequiredService<IOsCredentialStore>(),
                sp.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None));

        services.AddSingleton<ICampaignRootIdentityKeyProvider>(
            static sp => sp.GetRequiredService<CampaignRootIdentityKeyProvider>());

        services.AddSingleton<ICampaignRootIdentityRecoveryKeyProvider>(
            static sp => sp.GetRequiredService<CampaignRootIdentityKeyProvider>());

        // The only port that may create the key. It takes the caller's registered-roots evidence, so it
        // is a separate registration from the read ports: nothing that merely reads can mint a key.
        services.AddSingleton<ICampaignRootIdentityKeyCreator>(
            static sp => sp.GetRequiredService<CampaignRootIdentityKeyProvider>());

        services.AddSingleton(
            static sp => new PhysicalCampaignRootOpener(
                sp.GetRequiredService<ICampaignRootIdentityKeyProvider>()));

        services.AddScoped<ISessionCampaignBindingReader>(
            static sp => new SessionCampaignBindingReader(
                sp.GetRequiredService<ICovenantConnectionSource>()));

        services.AddScoped<CampaignRootIdentityReadProgress>();

        services.AddScoped<ICampaignPathIdentityReader>(
            static sp => new CampaignPathIdentityReader(
                sp.GetRequiredService<ICovenantConnectionSource>(),
                sp.GetRequiredService<PhysicalCampaignRootOpener>(),
                sp.GetRequiredService<CampaignRootIdentityKeyProvider>(),
                sp.GetRequiredService<CampaignRootIdentityReadProgress>()));

        services.AddScoped<ICampaignAvailabilityReader>(
            static sp => new CampaignAvailabilityReader(
                sp.GetRequiredService<ICovenantConnectionSource>()));

        // One codec, registered once. Registration, cleanup, restore cleanup, and compare-delete all
        // resolve this instance, because two implementations that agree today drift tomorrow and the
        // first divergence is a cleanup that declines to recognise the marker registration wrote.
        services.AddSingleton<ICampaignPathMarkerCodec>(
            static sp => new CampaignPathMarkerCodec(
                sp.GetRequiredService<ICampaignRootIdentityKeyProvider>()));

        services.AddScoped<ICampaignPathMarkerLifecycle>(
            static sp => new CampaignPathMarkerLifecycle(
                sp.GetRequiredService<ICampaignPathMarkerCodec>(),
                sp.GetRequiredService<PhysicalCampaignRootOpener>(),
                new DeferredCampaignPathMarkerConnectionSource(sp),
                CovenantSqliteConnectionInitializer.Instance,
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ICampaignRootIdentityRecoveryKeyProvider>()));

        return services;
    }

    /// <summary>
    /// The one erasure keyring and its read-only port, for every container that runs a chokepoint,
    /// release, status, or restore.
    /// </summary>
    /// <remarks>
    /// Every registration is a try-add, because the CLI stack composes both the Grimoire and backup
    /// registrations and the host composes backup inside infrastructure: each container still holds
    /// exactly one keyring and so one latch. The creator port is not registered here; only
    /// <see cref="AddArcanumInfrastructure"/> adds it. Composition performs no credential I/O.
    /// </remarks>
    private static IServiceCollection AddMemoryErasureKeyring(this IServiceCollection services)
    {
        services.TryAddSingleton<IOsCredentialStore>(TestCredentialStorePolicy.Create);

        services.TryAddSingleton(
            static sp => new MemoryErasureKeyring(sp.GetRequiredService<IOsCredentialStore>()));

        services.TryAddSingleton<IMemoryErasureKeyProvider>(
            static sp => sp.GetRequiredService<MemoryErasureKeyring>());

        return services;
    }

    /// <summary>
    /// The Covenant persistence boundary: one gate, one store, one mutation kernel, one quota guard,
    /// one search index, and the single-writer workers behind them.
    /// </summary>
    /// <remarks>
    /// Registered from one place so both host compositions get exactly the same set. Two lists that
    /// had to be kept in step by hand is precisely how one host ends up with a second operation gate
    /// and loses the drain guarantee the whole tier depends on.
    ///
    /// <para>The gate, compiler, and linker are singletons because their state is process-wide. The
    /// store, kernel, guard, index, and workers are scoped, because each one writes through the
    /// scoped Grimoire connection.</para>
    /// </remarks>
    private static IServiceCollection AddCovenantPersistence(this IServiceCollection services)
    {
        services.AddLogging();

        // Explicit factories rather than type registrations: these components declare internal
        // constructors on purpose, so the container is handed exactly the dependency graph the tier
        // intends instead of whatever a reflective activator can reach.
        services.AddSingleton<CovenantRuntimeGenerationProvider>();

        services.AddSingleton<IPromptCacheAuthoritySnapshotProvider>(
            static sp => new PromptCacheAuthoritySnapshotProvider(sp.GetRequiredService<CovenantRuntimeGenerationProvider>()));

        services.AddSingleton<ICovenantRuntimeGenerationProvider>(
            static sp => sp.GetRequiredService<CovenantRuntimeGenerationProvider>());

        services.AddSingleton(
            static sp => new CovenantAvailability(
                sp.GetRequiredService<CovenantRuntimeGenerationProvider>()));

        services.AddSingleton<ICovenantAvailability>(
            static sp => sp.GetRequiredService<CovenantAvailability>());

        // Every writer of the persisted search tuple inside a serving host republishes through this one
        // instance after its commit, so the snapshot follows the database without a restart.
        services.AddSingleton(
            static sp => new CovenantAvailabilityRepublisher(
                sp.GetRequiredService<CovenantAvailability>(),
                sp.GetRequiredService<ILogger<CovenantAvailabilityRepublisher>>()));

        services.AddSingleton(
            static sp => new CovenantAuthoritySnapshotProvider(
                sp.GetRequiredService<CovenantRuntimeGenerationProvider>()));

        services.AddSingleton<ICovenantAuthoritySnapshotProvider>(
            static sp => sp.GetRequiredService<CovenantAuthoritySnapshotProvider>());

        // Where the maintenance purposes point is resolved by an injected authority rather than read
        // from a static inside the gate. A suite that drives a real erasure has to be able to say
        // which database that is, and a gate that answered from the installation's own paths would
        // point every one of those tests at the developer's Grimoire and then prove the bytes gone.
        services.TryAddSingleton<IGrimoireMaintenancePathAuthority>(
            static _ => GrimoireInstallationMaintenancePaths.Instance);

        services.TryAddSingleton<MemoryDelegationCoordinator>();

        services.AddSingleton<IMemoryDelegationMutationBarrier>(static sp => sp.GetRequiredService<MemoryDelegationCoordinator>());

        services.AddSingleton(
            static sp => new GrimoireConnectionAdmissionGate(
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ICovenantConnectionDrain>(),
                sp.GetRequiredService<IGrimoireMaintenancePathAuthority>(),
                sp.GetRequiredService<MemoryDelegationCoordinator>(),
                sp.GetRequiredService<ILogger<GrimoireConnectionAdmissionGate>>()));

        services.AddSingleton<IGrimoireConnectionAdmissionGate>(
            static sp => sp.GetRequiredService<GrimoireConnectionAdmissionGate>());

        // Scoped, and deliberately not resolved by anything at composition time. Whoever owns a scope
        // populates it — an HTTP request through the admission middleware, nobody at all in a startup,
        // recovery or background scope — and the container's reverse-order disposal is what holds the
        // lease past the pooled context and past every response-completed writer.
        services.AddScoped(
            static sp => new GrimoireRequestAdmissionScope(
                sp.GetRequiredService<IGrimoireConnectionAdmissionGate>()));

        // Its enrolment set is the proof a drain owns. Every direct Covenant handle in the process
        // therefore has to meet the same instance, whichever request scope opened it.
        services.AddSingleton<ICovenantConnectionDrain, CovenantConnectionDrain>();

        services.AddSingleton<IGrimoireOrdinaryConnectionLifecycle>(static sp =>
            new GrimoireOrdinaryConnectionLifecycle(
                sp.GetRequiredService<IGrimoireConnectionAdmissionGate>(),
                sp.GetRequiredService<ICovenantConnectionDrain>()));

        services.AddSingleton<ISqliteNativeRuntime>(SqliteNativeRuntime.Instance);

        services.AddSingleton<IGrimoireOrdinaryConnectionFactoryTestSeam>(static _ =>
            new NoOpGrimoireOrdinaryConnectionFactoryTestSeam());

        // The logger comes from the factory when the host has logging and from the null factory when it has
        // not, because a bare provider that only wants a connection must not need a logging stack to get one.
        services.AddSingleton<IGrimoireOrdinaryConnectionFactory>(static sp =>
            new GrimoireOrdinaryConnectionFactory(
                sp.GetRequiredService<IGrimoireOrdinaryConnectionLifecycle>(),
                sp.GetRequiredService<ICovenantConnectionDrain>(),
                sp.GetRequiredService<IGrimoireDbPassphraseSource>(),
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>(),
                sp.GetRequiredService<ISqliteNativeRuntime>(),
                sp.GetRequiredService<IGrimoireOrdinaryConnectionFactoryTestSeam>(),
                (sp.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance)
                    .CreateLogger<GrimoireOrdinaryConnectionFactory>()));

        services.AddSingleton<IGrimoireMaintenanceConnectionFactory>(static sp =>
            new GrimoireMaintenanceConnectionFactory(
                sp.GetRequiredService<IGrimoireDbPassphraseSource>(),
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>(),
                sp.GetRequiredService<ISqliteNativeRuntime>(),
                (sp.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance)
                    .CreateLogger<GrimoireMaintenanceConnectionFactory>()));

        services.AddSingleton<ICovenantCampaignScopeProbe>(
            static sp => new CovenantCampaignScopeProbe(sp.GetRequiredService<IServiceScopeFactory>()));

        services.AddSingleton(
            static sp => new CovenantOperationGate(
                sp.GetRequiredService<CovenantRuntimeGenerationProvider>(),
                sp.GetRequiredService<ICovenantCampaignScopeProbe>(),
                sp.GetRequiredService<ILogger<CovenantOperationGate>>()));

        services.AddSingleton<ICovenantOperationGate>(
            static sp => sp.GetRequiredService<CovenantOperationGate>());

        services.AddSingleton<ICovenantCompiler, CovenantCompiler>();

        services.AddSingleton<ICovenantLinker, CovenantLinker>();

        services.AddSingleton(static _ => new CovenantSearchQueryCompiler());

        services.AddScoped<ICovenantConnectionSource>(
            static sp => new CovenantConnectionSource(
                sp.GetRequiredService<ArcanumDbContext>(),
                sp.GetRequiredService<IGrimoireOrdinaryConnectionFactory>()));

        services.AddScoped<ICovenantStore>(
            static sp => new CovenantStore(
                sp.GetRequiredService<ICovenantConnectionSource>(),
                sp.GetRequiredService<IMemoryErasureKeyProvider>()));

        // Registered unconditionally, because the policy itself is what decides whether this
        // installation has a Covenant arm at all. A conditional registration would make "the feature
        // is off" and "this host never wired the policy" the same absence, and the two must not be:
        // one is a decision the export routes can act on, the other is a gap (§10.19.11).
        services.AddScoped<ICovenantExportPolicy>(
            static sp => new CovenantExportPolicy(
                sp.GetRequiredService<ICovenantAvailability>(),
                sp.GetRequiredService<ICovenantOperationGate>(),
                sp.GetRequiredService<ICovenantConnectionSource>()));

        // The turn-plan seam. Scoped because it reads through the scoped store and hands back a
        // lease the turn owns for its whole lifetime (§10.13).
        // The operator's read path. Scoped for the same reason as the write path below: it answers one
        // request under one caller-owned lease.
        services.AddScoped<ICovenantManagementService>(static sp => new CovenantManagementService(
            sp.GetRequiredService<ICovenantStore>(),
            sp.GetRequiredService<ICovenantLinker>(),
            sp.GetRequiredService<ICovenantOperationGate>(),
            sp.GetRequiredService<ICovenantAvailability>(),
            sp.GetRequiredService<ICovenantEnvelopeCodec>(),
            sp.GetRequiredService<ICampaignAvailabilityReader>(),
            sp.GetRequiredService<ICovenantSearchIndex>(),
            sp.GetRequiredService<CovenantSearchQueryCompiler>()));

        // The operator's write path. Scoped because it borrows the caller's own connection and lease
        // for the life of one request; a singleton would outlive both.
        services.AddScoped<ICovenantMutationService>(static sp => new CovenantMutationService(
            sp.GetRequiredService<ICovenantStore>(),
            sp.GetRequiredService<ICovenantCompiler>(),
            sp.GetRequiredService<ICovenantEnvelopeCodec>(),
            sp.GetRequiredService<ICovenantConnectionSource>(),
            sp.GetRequiredService<CovenantMutationKernel>(),
            sp.GetRequiredService<CovenantCurationKernel>(),
            sp.GetRequiredService<ICovenantAuthoritySnapshotProvider>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<CovenantAvailabilityRepublisher>(),
            sp.GetRequiredService<ILogger<CovenantMutationService>>(),
            sp.GetRequiredService<IMemoryDelegationMutationBarrier>()));

        services.AddScoped<ICovenantMemoryReviewService>(static sp => new CovenantMemoryReviewService(
            sp.GetRequiredService<ICovenantConnectionSource>(),
            sp.GetRequiredService<ICovenantCompiler>(),
            sp.GetRequiredService<IMemoryReviewTokenCodec>(),
            sp.GetRequiredService<CovenantMutationKernel>(),
            sp.GetRequiredService<CovenantCurationKernel>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<CovenantAvailabilityRepublisher>(),
            sp.GetRequiredService<ILogger<CovenantMemoryReviewService>>(),
                sp.GetRequiredService<IMemoryDelegationMutationBarrier>()));

        services.AddScoped<ICovenantContextProvider>(
            static sp => new CovenantContextProvider(
                sp.GetRequiredService<ICovenantAvailability>(),
                sp.GetRequiredService<ICovenantOperationGate>(),
                sp.GetRequiredService<ICovenantStore>(),
                sp.GetRequiredService<ICovenantLinker>()));

        services.AddScoped<ICovenantSearchIndex>(
            static sp => new CovenantSearchIndex(sp.GetRequiredService<ICovenantConnectionSource>()));

        // The information-flow ledger and the derived-output producers that route through it. All
        // scoped, because each writes its label inside the transaction its caller already owns on the
        // scoped Grimoire connection; a singleton would have to open a second one and lose exactly
        // the atomicity the label exists for (§10.12).
        services.AddScoped<IArtifactSensitivityLedger>(
            static sp => new ArtifactSensitivityLedger(sp.GetRequiredService<ICovenantConnectionSource>()));

        services.AddScoped(
            static sp => new SessionDerivedArtifactStore(
                sp.GetRequiredService<ICovenantConnectionSource>(),
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>()));

        services.AddScoped<ISessionSummaryArtifactStore>(
            static sp => sp.GetRequiredService<SessionDerivedArtifactStore>());

        services.AddScoped<ISessionTitleArtifactStore>(
            static sp => sp.GetRequiredService<SessionDerivedArtifactStore>());

        services.AddScoped<IProtectedAssistantArtifactReader>(
            static sp => new ProtectedAssistantArtifactReader(
                sp.GetRequiredService<ICovenantConnectionSource>()));

        // One boot identity for the whole process. A disclosure subject records which boot created
        // it so startup can tell an adoptable orphan from a turn that is still live, and a per-scope
        // identity would make every subject look like it belonged to a boot that had already ended.
        services.AddSingleton<CovenantProcessBootIdentity>();

        services.AddSingleton<StoppedHostGrimoireConnectionFactory>(static sp =>
            new StoppedHostGrimoireConnectionFactory(
                sp.GetRequiredService<IGrimoireDbPassphraseSource>(),
                sp.GetRequiredService<ISqliteNativeRuntime>(),
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>()));

        services.AddSingleton<IStoppedHostGrimoireConnectionFactory>(static sp =>
            sp.GetRequiredService<StoppedHostGrimoireConnectionFactory>());

        services.AddSingleton(
            static sp => new CovenantHealthyCatalogErasureGuard(
                sp.GetRequiredService<IGrimoireOrdinaryConnectionFactory>(),
                sp.GetRequiredService<GrimoireSchemaManifestInspector>()));

        services.AddSingleton(static _ => new CovenantManagedFileErasureRequestReader());

        services.AddSingleton(static _ => new CovenantDisclosureExposureReader());

        services.AddSingleton(
            static sp => new CovenantErasureStartupRecoveryOwnerAdopter(
                sp.GetRequiredService<CovenantOperationGate>()));

        services.AddSingleton(
            static sp => new CovenantCanonicalErasureTransaction(
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>(),
                sp.GetRequiredService<TimeProvider>()));

        services.AddSingleton<ICovenantCanonicalErasure>(
            static sp => sp.GetRequiredService<CovenantCanonicalErasureTransaction>());

        services.AddSingleton(
            static sp => new CovenantLocalErasureStorageHealth(
                sp.GetRequiredService<ICovenantConnectionDrain>(),
                sp.GetRequiredService<IGrimoireMaintenancePathAuthority>(),
                sp.GetRequiredService<IGrimoireDbPassphraseSource>(),
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>(),
                sp.GetRequiredService<TimeProvider>()));

        services.AddSingleton<ICovenantLocalErasureStorageHealth>(
            static sp => sp.GetRequiredService<CovenantLocalErasureStorageHealth>());

        services.AddSingleton<ICovenantDisclosureTransactionWriter>(
            static sp => new CovenantDisclosureTransactionWriter(
                sp.GetRequiredService<CovenantProcessBootIdentity>().BootId));

        // One process-wide warm owner behind both ports. A second instance would carry a second
        // direct connection and could continue acknowledging while the lifecycle port believed the
        // writer it had quiesced was the only one.
        services.AddSingleton(
            static sp => new CovenantDisclosureWriter(
                sp.GetRequiredService<IGrimoireOrdinaryConnectionFactory>(),
                sp.GetRequiredService<ICovenantAvailability>(),
                sp.GetRequiredService<ICovenantDisclosureTransactionWriter>(),
                sp.GetRequiredService<ILogger<CovenantDisclosureWriter>>()));

        services.AddSingleton<ICovenantDisclosureJournal>(
            static sp => sp.GetRequiredService<CovenantDisclosureWriter>());

        services.AddSingleton<ICovenantDisclosureWriterLifecycle>(
            static sp => sp.GetRequiredService<CovenantDisclosureWriter>());

        // The guard remains scoped to its effect boundary and delegates to the one process-wide
        // writer whose lifecycle destructive maintenance owns.
        services.AddScoped(
            static sp => new CovenantToolEgressGuard(
                sp.GetRequiredService<ICovenantDisclosureJournal>()));

        services.AddScoped(
            static sp => new CovenantQuotaGuard(sp.GetRequiredService<ICovenantSqliteConnectionInitializer>()));

        // Scoped beside the quota guard it reserves through, and given the same process boot identity
        // the disclosure journal uses. Only the started host's exclusive ownership of the exact
        // database permits a new logical turn to settle an abandoned claim from an earlier boot.
        services.AddScoped(
            static sp => new SessionTurnClaimStore(
                sp.GetRequiredService<ICovenantConnectionSource>(),
                sp.GetRequiredService<CovenantQuotaGuard>(),
                sp.GetRequiredService<CovenantProcessBootIdentity>().BootId,
                connection => sp.GetService<GrimoireDatabaseHostedService>()?.OwnsStartedDatabase(connection) is true));

        services.AddScoped<ISessionTurnClaimCoordinator>(static sp => sp.GetRequiredService<SessionTurnClaimStore>());

        services.AddScoped<ISessionTurnClaimLookup>(static sp => sp.GetRequiredService<SessionTurnClaimStore>());

        services.AddScoped<IToolInvocationStore, SqliteToolInvocationStore>();

        services.AddScoped<ISessionRecoveryCheckpointStore, SessionRecoveryCheckpointStore>();

        services.AddScoped<ISessionInputStore, SessionInputStore>();

        services.AddScoped<ICampaignRollupStore, CampaignRollupStore>();

        services.AddScoped<ICampaignMaintenanceCheckpointStore, CampaignMaintenanceCheckpointStore>();

        services.AddScoped<ISessionSummaryMaintenanceStore, SessionSummaryMaintenanceStore>();

        services.AddScoped(
            static sp => new CovenantMutationKernel(
                sp.GetRequiredService<CovenantQuotaGuard>(),
                sp.GetRequiredService<IMemoryErasureKeyProvider>()));

        // No quota guard: a curation change appends no compiled content and joins no Section, so there
        // is no capacity for it to consume and nothing for a guard to measure.
        services.AddScoped(static _ => new CovenantCurationKernel());

        services.AddScoped(
            static sp => new CovenantTurnReceiptCompactor(
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>()));

        services.AddScoped(static _ => new CovenantOwnerDeletionReader());

        services.AddScoped(
            static sp => new CovenantCleanupWorker(
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>(),
                sp.GetRequiredService<CovenantOwnerDeletionReader>()));

        services.AddScoped(
            static sp => new CovenantSearchOutboxWorker(
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>()));

        services.AddScoped(
            static sp => new CovenantIndexRebuilder(
                sp.GetRequiredService<ICovenantConnectionSource>(),
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>(),
                sp.GetRequiredService<CovenantAvailabilityRepublisher>()));

        return services.AddCovenantErasureAndMaintenance();
    }

    /// <summary>
    /// The shared erasure kernels, their pre-readiness recovery, and the maintenance coordinators.
    /// </summary>
    /// <remarks>
    /// Each kernel is registered exactly once. A second registration would be a second managed-file
    /// open, identity, compare-delete, or label-removal implementation, and only one of them could be
    /// right about which file on disk belongs to Arcanum (§10.17).
    ///
    /// <para>Neither kernel resolves <c>ICovenantOperationGate</c>. They receive a caller-owned
    /// authority instead, so an exclusive caller cannot self-deadlock by having a kernel try to
    /// acquire an ordinary lease during its own drain.</para>
    /// </remarks>
    private static IServiceCollection AddCovenantErasureAndMaintenance(this IServiceCollection services)
    {
        services.AddSingleton<GuildSpendRefreshTracker>();

        services.AddScoped<GuildSpendRefreshCleanupParticipant>();

        services.AddSingleton<IManagedFileCapabilityOpener>(
            static sp => new ManagedFileCapabilityOpener(sp.GetRequiredService<PhysicalCampaignRootOpener>()));

        services.AddSingleton<IManagedFileOwnershipVerifier>(static _ => new ManagedFileOwnershipVerifier());

        services.AddScoped(
            static sp => new ManagedFileErasureStateMachine(
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>(),
                sp.GetRequiredService<IManagedFileCapabilityOpener>(),
                sp.GetRequiredService<IManagedFileOwnershipVerifier>(),
                sp.GetRequiredService<TimeProvider>()));

        // One scope per request, so the object a filter publishes into is the same one the purger reads
        // and there is nothing process-wide two requests could race on.
        //
        // One guard behind two interfaces. The Core form is what a caller outside the database layer sees;
        // the transaction forms name an ADO.NET transaction and live on an Infrastructure interface so Core
        // does not. Both resolve to the same scoped instance.
        services.AddScoped<ICovenantLabeledArtifactTransactionGuard>(
            static sp => new CovenantLabeledArtifactGuard(
                sp.GetRequiredService<IArtifactSensitivityLedger>(),
                sp.GetRequiredService<ILogger<CovenantLabeledArtifactGuard>>()));

        services.AddScoped<ICovenantLabeledArtifactGuard>(
            static sp => sp.GetRequiredService<ICovenantLabeledArtifactTransactionGuard>());

        services.AddScoped<CovenantSensitivePurgeAuthorityScope>();

        services.AddScoped(static sp => new GuildStore(
            sp.GetRequiredService<IGrimoireOrdinaryConnectionFactory>(),
            sp.GetRequiredService<IGrimoireConnectionAdmissionGate>(),
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton<IDnsResolver, SystemDnsResolver>();

        services.AddSingleton<GuildDeclaredAgentSourceReader>();

        services.AddSingleton<GuildRemoteCardReader>();

        services.AddSingleton<GuildRosterRefreshCoordinator>();

        services.AddScoped(static sp => new GuildRosterRefreshStore(
            sp.GetRequiredService<IGrimoireOrdinaryConnectionFactory>(),
            sp.GetRequiredService<IGrimoireConnectionAdmissionGate>(),
            sp.GetRequiredService<GuildRosterRefreshCoordinator>()));

        services.AddScoped<IGuildOwnerCleanupParticipant, GuildRosterCleanupParticipant>();

        services.AddScoped<IGuildOwnerCleanupParticipant, GuildSignetCleanupParticipant>();

        services.AddScoped<IGuildOwnerCleanupParticipant, GuildPortalCleanupParticipant>();

        services.AddScoped<IGuildOwnerCleanupParticipant, GuildQuestCleanupParticipant>();

        services.AddScoped<IGuildOwnerCleanupParticipant>(static sp => new GuildCohortCleanupParticipant(
            sp.GetRequiredService<IGrimoireOrdinaryConnectionFactory>(), sp.GetRequiredService<GuildCohortStore>(),
            sp.GetRequiredService<GuildLocalHostPolicy>()));

        services.AddScoped<GuildWorkspaceLeaseStore>();

        services.AddScoped<IGuildOwnerCleanupParticipant, GuildWorkspaceLeaseCleanupParticipant>();

        services.AddScoped(static sp => new GuildOwnerCleanupCoordinator(
            sp.GetRequiredService<IGrimoireOrdinaryConnectionFactory>(),
            sp.GetRequiredService<IGrimoireConnectionAdmissionGate>(),
            sp.GetRequiredService<ICovenantSensitiveArtifactPurger>(),
            sp.GetRequiredService<ICovenantLabeledArtifactTransactionGuard>(),
            sp.GetServices<IGuildOwnerCleanupParticipant>().ToArray(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<GuildSpendRefreshCleanupParticipant>()));

        services.AddScoped<ICovenantSensitiveArtifactPurger>(
            static sp => new CovenantSensitiveRetentionPurgeCoordinator(
                sp.GetRequiredService<IArtifactSensitivityLedger>(),
                sp.GetRequiredService<ICovenantConnectionSource>(),
                sp.GetRequiredService<CovenantManagedFileErasureRequestReader>(),
                sp.GetRequiredService<ICovenantOperationGate>(),
                sp.GetRequiredService<IOperatorAuthorityContextIssuer>(),
                sp.GetRequiredService<ICovenantAvailability>(),
                sp.GetRequiredService<ICovenantProtectedArtifactErasureKernel>(),
                sp.GetRequiredService<ICovenantManagedFileErasureKernel>(),
                sp.GetRequiredService<CovenantSensitivePurgeAuthorityScope>(),
                sp.GetRequiredService<ILogger<CovenantSensitiveRetentionPurgeCoordinator>>(),
                sp.GetRequiredService<IMemoryDelegationMutationBarrier>()));

        services.AddScoped<ICovenantProtectedArtifactErasureKernel>(
            static sp => new CovenantProtectedArtifactErasureKernel(
                sp.GetRequiredService<ICovenantConnectionSource>(),
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<IMemoryDelegationMutationBarrier>()));

        // The concrete kernel is registered as well as its port, because the two stopped-host overloads
        // are deliberately not on the port: a full reset reaches them through the concrete type, and
        // nothing that resolves the port can name them at all.
        services.AddScoped(
            static sp => new CovenantManagedFileErasureKernel(
                sp.GetRequiredService<ICovenantConnectionSource>(),
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>(),
                sp.GetRequiredService<ManagedFileErasureStateMachine>(),
                sp.GetRequiredService<TimeProvider>()));

        services.AddScoped<ICovenantManagedFileErasureKernel>(
            static sp => sp.GetRequiredService<CovenantManagedFileErasureKernel>());

        services.AddScoped(
            static sp => new ManagedFileWriteIntentRecoveryService(
                sp.GetRequiredService<ICovenantSqliteConnectionInitializer>(),
                sp.GetRequiredService<IManagedFileCapabilityOpener>(),
                sp.GetRequiredService<IManagedFileOwnershipVerifier>(),
                sp.GetRequiredService<TimeProvider>()));

        // The offline-transition journal is the durable phase authority of a Covenant reset or a
        // healthy-catalog factory erasure. Its store is a singleton because the slot it owns is one
        // per profile; the authority above it is scoped because reading this installation's identity
        // is.
        services.AddSingleton<IGrimoireOfflineTransitionJournalStore>(
            static sp => new GrimoireOfflineTransitionJournalStore(
                sp.GetRequiredService<IOsCredentialStore>()));

        services.AddSingleton(static _ => GrimoireOfflineTransitionHandlerRegistry.Production);

        // Scoped and composed, unlike the payload table above. Decoding a journal depends on nothing
        // but the bytes and can be a process-wide constant; deciding what a transition of that kind
        // owes is reached through the same scope its journal session and operation store are, and a
        // process-wide instance would invite one of its handlers to capture a scope it outlives.
        services.AddScoped(
            static _ => GrimoireOfflineTransitionEffectHandlerRegistry
                .Create(GrimoireOfflineTransitionEffectHandlerRegistry.Declared)
                .Value);

        services.AddSingleton(
            static sp => new GrimoireOfflineTransitionLifecycleStore(
                sp.GetRequiredService<IGrimoireOfflineTransitionJournalStore>(),
                sp.GetRequiredService<GrimoireOfflineTransitionHandlerRegistry>()));

        // Scoped rather than singleton: the terminal compare-exchange it performs goes through the
        // scoped operation store, and a singleton holding one would capture a scope it outlives.
        services.AddScoped(
            static sp => new GrimoireOfflineTransitionDatabaseReconciler(
                sp.GetRequiredService<ILongRunningOperationStore>(),
                sp.GetRequiredService<TimeProvider>()));

        // The CLI graph composes the erasure coordinator without the host services around it, so the
        // accessor may not exist yet. It is added rather than assumed. A CLI attaches no lock to it of
        // its own accord, and so refuses to open a journal, which is the right answer for a process
        // that is not running an offline transition. The one thing that attaches a lock in that
        // process is the issuer-minted loan of a stopped-host reset (the held lock, for the length of
        // one nested erasure or one journal-first recovery, and detached again in a finally), so no
        // ambient lookup of a held lock ever creates stopped-host authority.
        services.TryAddSingleton<InstallationResetMaintenanceLockAccessor>();

        services.TryAddSingleton<IInstallationResetMaintenanceLockAccessor>(
            static sp => sp.GetRequiredService<InstallationResetMaintenanceLockAccessor>());

        // The concrete reader only, never the interface. The installation-reset graph registers its
        // own implementation of that interface with TryAdd, and this block composes ahead of it in the
        // CLI stack - so claiming the interface here would silently take the reset service's reader
        // away from it and hand it one that opens the database, which is exactly what a reset must not
        // do while it is deciding whether a database is there at all.
        services.TryAddScoped<InstallationResetDatabaseIdentityReader>();

        // The claim the coordinator takes for the length of a run, so generic reconciliation leaves a
        // row alone whose lease this process deliberately stopped renewing.
        services.TryAddSingleton<LongRunningOperationOwnership>();

        // Scoped, because it names the scoped database context's own connection - the exact object
        // the operation store issues its statements on, which is what makes a scoped permit over it
        // keep the terminal compare-exchange working while ordinary admission is shut.
        services.TryAddScoped<ICovenantClosedPeriodLedgerConnection,
            CovenantClosedPeriodLedgerConnection>();

        // The one production resolver, registered beside the authority that needs it. A nested
        // transition learns it is nested by reading the broader record, so this same registration
        // serves a first entry and a recovery in a fresh process.
        // The concrete store is tried as well as the interface. The composition that registers the
        // phase authority registers `InstallationResetActiveStore` itself rather than the interface
        // over it, so resolving only the interface would hand every daemon transition the unparented
        // resolver — and a transition answering "no parent" while its reset record claimed it is
        // exactly the standalone downgrade the evidence matrix fails closed on.
        services.TryAddScoped<IGrimoireOfflineTransitionParentReceiptResolver>(
            static sp =>
                (sp.GetService<IInstallationResetActiveStore>()
                    ?? sp.GetService<InstallationResetActiveStore>()) is { } activeStore
                        ? new InstallationResetNestedTransitionReceiptResolver(activeStore)
                        : new GrimoireOfflineTransitionUnparentedReceiptResolver());

        services.AddScoped<IGrimoireOfflineTransitionPhaseAuthority>(
            static sp => new GrimoireOfflineTransitionPhaseAuthority(
                sp.GetRequiredService<GrimoireOfflineTransitionLifecycleStore>(),
                sp.GetRequiredService<IInstallationResetMaintenanceLockAccessor>(),
                // The concrete reader, always. In the host the interface maps to this same type, so
                // nothing changes there; in the CLI the installation-reset graph maps the interface to
                // the stopped-host data service, whose issuer-free read answers Unavailable by design,
                // and a journal that cannot learn the installation's identity cannot be opened at all.
                sp.GetRequiredService<InstallationResetDatabaseIdentityReader>(),
                sp.GetRequiredService<ILongRunningOperationStore>(),
                sp.GetRequiredService<IOsCredentialStore>(),
                sp.GetRequiredService<IGrimoireOfflineTransitionParentReceiptResolver>(),
                ArcanumPaths.GrimoireDirectory));

        services.AddScoped(
            static sp => new CovenantErasureInventorySource(
                sp.GetRequiredService<IGrimoireOrdinaryConnectionFactory>(),
                sp.GetRequiredService<CovenantHealthyCatalogErasureGuard>(),
                sp.GetRequiredService<CovenantManagedFileErasureRequestReader>(),
                sp.GetRequiredService<CovenantDisclosureExposureReader>()));

        services.AddScoped<ICovenantErasureInventorySource>(
            static sp => sp.GetRequiredService<CovenantErasureInventorySource>());

        services.AddScoped(
            static sp => new CovenantErasureTransition(
                sp.GetRequiredService<ICovenantCanonicalErasure>(),
                sp.GetRequiredService<ICovenantLocalErasureStorageHealth>(),
                sp.GetRequiredService<CovenantRuntimeGenerationProvider>(),
                sp.GetRequiredService<ICovenantCommittedTransitionPublisher>()));

        services.AddScoped<ICovenantErasureTransition>(
            static sp => sp.GetRequiredService<CovenantErasureTransition>());

        services.AddScoped(
            static sp => new CovenantErasureCoordinator(
                sp.GetRequiredService<ILongRunningOperationCoordinator>(),
                sp.GetRequiredService<ILongRunningOperationStore>(),
                sp.GetRequiredService<ICovenantOperationGate>(),
                sp.GetRequiredService<ICovenantProtectedArtifactErasureKernel>(),
                sp.GetRequiredService<ICovenantManagedFileErasureKernel>(),
                sp.GetRequiredService<ICovenantErasureInventorySource>(),
                sp.GetRequiredService<ICovenantErasureTransition>(),
                sp.GetRequiredService<ICovenantDisclosureWriterLifecycle>(),
                sp.GetRequiredService<IGrimoireOfflineTransitionPhaseAuthority>(),
                sp.GetRequiredService<GrimoireOfflineTransitionEffectHandlerRegistry>(),
                sp.GetRequiredService<IGrimoireConnectionAdmissionGate>(),
                sp.GetRequiredService<IGrimoireMaintenanceConnectionFactory>(),
                sp.GetRequiredService<IGrimoireMaintenancePathAuthority>(),
                sp.GetRequiredService<IGrimoireDbPassphraseSource>(),
                sp.GetRequiredService<ICovenantClosedPeriodLedgerConnection>(),
                sp.GetRequiredService<GrimoireRequestAdmissionScope>(),
                sp.GetRequiredService<ICovenantConnectionDrain>(),
                sp.GetRequiredService<GrimoireOfflineTransitionDatabaseReconciler>(),
                sp.GetRequiredService<LongRunningOperationOwnership>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<CovenantErasureCoordinator>>()));

        services.AddScoped<ICovenantLocalErasureStartupRecovery>(
            static sp => new CovenantLocalErasureStartupRecovery(
                sp.GetRequiredService<ManagedFileErasureStateMachine>()));

        services.AddScoped(
            static sp => new CovenantProtectedInventoryService(
                sp.GetRequiredService<ICovenantConnectionSource>()));

        services.AddScoped(
            static sp => new CovenantRequestedOperationStarter(
                sp.GetRequiredService<ILongRunningOperationCoordinator>()));

        // One producer of a Covenant erasure's effect digest, and one seam that makes exclusive-gate
        // acquisition unreachable before the InventoryPrepared checkpoint commits. The shared
        // production coordinator consumes the resulting checkpoint on both the direct reset route and
        // durable recovery. Composed wherever the coordinator is: the serving host runs the route for
        // an online factory reset, and the stopped-host CLI runs it, through the reset-only facade, for
        // the nested erasure of a global installation reset.
        services.TryAddSingleton<ICovenantErasureEffectDigestCalculator, CovenantErasureEffectDigestCalculator>();

        services.TryAddSingleton<
            ICovenantFactoryErasureApplyRequestDigestCalculator,
            CovenantFactoryErasureApplyRequestDigestCalculator>();

        services.TryAddScoped(
            static sp => new CovenantResetCheckpointInitiator(
                sp.GetRequiredService<ILongRunningOperationStore>(),
                sp.GetRequiredService<ICovenantErasureEffectDigestCalculator>(),
                sp.GetRequiredService<CovenantHealthyCatalogErasureGuard>(),
                sp.GetRequiredService<ICovenantOperationGate>(),
                sp.GetRequiredService<ICovenantErasureInventorySource>(),
                sp.GetRequiredService<TimeProvider>()));

        // The three maintenance sweeps and their drivers. Each was registered and exercised by its own
        // suite for the whole of this feature's life with nothing under src calling it, which meant
        // owner deletions were journalled and never applied and the canonical outbox only ever grew.
        // The compactor cost nothing by being idle, because nothing writes a turn-receipt detail row
        // yet; it is driven on the same terms so a producer arrives to a sweep already proven.
        services.AddScoped(
            static sp => new CovenantOwnerCleanupCoordinator(
                sp.GetRequiredService<ICovenantOperationGate>(),
                sp.GetRequiredService<ICovenantConnectionSource>(),
                sp.GetRequiredService<CovenantCleanupWorker>(),
                sp.GetRequiredService<CovenantAvailabilityRepublisher>(),
            sp.GetRequiredService<IMemoryDelegationMutationBarrier>()));

        services.AddScoped(
            static sp => new CovenantSearchOutboxCoordinator(
                sp.GetRequiredService<ICovenantOperationGate>(),
                sp.GetRequiredService<ICovenantConnectionSource>(),
                sp.GetRequiredService<CovenantSearchOutboxWorker>(),
                sp.GetRequiredService<CovenantAvailabilityRepublisher>()));

        services.AddScoped(
            static sp => new CovenantTurnReceiptCompactionCoordinator(
                sp.GetRequiredService<ICovenantOperationGate>(),
                sp.GetRequiredService<ICovenantConnectionSource>(),
                sp.GetRequiredService<CovenantTurnReceiptCompactor>()));

        services.AddScoped(
            static sp => new CovenantIndexRebuildCoordinator(
                sp.GetRequiredService<ILongRunningOperationCoordinator>(),
                sp.GetRequiredService<ILongRunningOperationStore>(),
                sp.GetRequiredService<ICovenantOperationGate>(),
                sp.GetRequiredService<CovenantIndexRebuilder>(),
                sp.GetRequiredService<TimeProvider>()));

        // The two recovery handlers the registry requires for the kinds this slice adds. Registering
        // a kind without its handler is the exact drift the coverage suite fails on.
        services.AddScoped<ILongRunningOperationRecoveryHandler, CovenantIndexRebuildRecoveryHandler>();

        services.AddScoped<ILongRunningOperationRecoveryHandler, CovenantFamilyReinitializeRecoveryHandler>();

        return services;
    }
}
