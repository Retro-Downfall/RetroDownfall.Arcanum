using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Infrastructure.Data.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Generated;
using RetroDownfall.Arcanum.Infrastructure.Security;

namespace RetroDownfall.Arcanum.Infrastructure.Data;

/// <summary>
/// Shared EF Core options for <see cref="ArcanumDbContext"/>. Must run in DI
/// <c>AddDbContext</c>/<c>AddDbContextPool</c> callbacks — pooling forbids modifying
/// options from <see cref="ArcanumDbContext.OnConfiguring"/>.
/// </summary>
internal static class ArcanumDbContextOptionsConfigurator
{
    /// <summary>
    /// Builds one serving workload's options with the host-wide admission and drain singletons.
    /// </summary>
    public static void Configure(
        DbContextOptionsBuilder optionsBuilder,
        IGrimoireDbPassphraseSource passphraseSource,
        IGrimoireOrdinaryConnectionLifecycle lifecycle,
        ICovenantConnectionDrain drain,
        ICovenantSqliteConnectionInitializer initializer,
        bool poolConnections = true)
    {
        ArgumentNullException.ThrowIfNull(lifecycle);

        ArgumentNullException.ThrowIfNull(drain);

        ArgumentNullException.ThrowIfNull(initializer);

        ConfigureProvider(optionsBuilder, passphraseSource, poolConnections);

        _ = ConfigureServingEnrolment(optionsBuilder, lifecycle, drain, initializer);
    }

    /// <summary>
    /// Pairs serving admission with sanitized failure diagnostics. EF's generic ConnectionError
    /// includes catalog paths but omits the exception needed to distinguish maintenance refusal.
    /// The enrolment interceptor replaces that event without hiding genuine connection failures.
    /// </summary>
    internal static DbContextOptionsBuilder ConfigureServingEnrolment(
        DbContextOptionsBuilder optionsBuilder,
        IGrimoireOrdinaryConnectionLifecycle lifecycle,
        ICovenantConnectionDrain drain,
        ICovenantSqliteConnectionInitializer initializer) =>
        optionsBuilder.ConfigureWarnings(warnings => warnings.Ignore(RelationalEventId.ConnectionError))
            .AddInterceptors(
            new CovenantConnectionEnrolmentInterceptor(
                lifecycle,
                drain,
                initializer,
                SqliteNativeRuntime.Instance));

    /// <summary>
    /// Configures the manual/design-time fallback that has no serving host or maintenance owner.
    /// </summary>
    internal static void ConfigureNonServingFallback(
        DbContextOptionsBuilder optionsBuilder,
        IGrimoireDbPassphraseSource passphraseSource)
    {
        ConfigureProvider(optionsBuilder, passphraseSource, poolConnections: true);

        _ = optionsBuilder.AddInterceptors(SqlitePragmaConnectionInterceptor.Instance);
    }

    private static void ConfigureProvider(
        DbContextOptionsBuilder optionsBuilder,
        IGrimoireDbPassphraseSource passphraseSource,
        bool poolConnections)
    {
        SqliteConnectionStringBuilder connectionString = new()
        {
            DataSource = ArcanumPaths.GrimoireDatabaseFile,
            Password = passphraseSource.Passphrase,
        };

        if (!poolConnections)
        {
            connectionString.Pooling = false;
        }

        // EF provider services read SQLite's version before any connection-open interceptor runs.
        SqliteNativeRuntime.Instance.Initialize();

        _ = optionsBuilder
            .UseSqlite(connectionString.ToString())
            .UseModel(ArcanumDbContextModel.Instance);
    }
}
