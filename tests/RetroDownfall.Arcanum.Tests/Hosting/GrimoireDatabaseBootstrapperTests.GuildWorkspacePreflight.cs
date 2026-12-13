using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using RetroDownfall.Arcanum.Core.Guild;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Infrastructure.Backup;
using RetroDownfall.Arcanum.Infrastructure.Guild;
using RetroDownfall.Arcanum.Infrastructure.Hosting;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Tests.Security;

namespace RetroDownfall.Arcanum.Tests.Hosting;

public sealed partial class GrimoireDatabaseBootstrapperTests
{
    [Theory]
    [InlineData(GuildWorkspaceLeaseState.Held, false, 0, true)]
    [InlineData(GuildWorkspaceLeaseState.Held, true, 0, false)]
    [InlineData(GuildWorkspaceLeaseState.Held, true, 1, true)]
    [InlineData(GuildWorkspaceLeaseState.Draining, true, 1, true)]
    [InlineData(GuildWorkspaceLeaseState.ReconciliationRequired, true, 0, true)]
    [InlineData(GuildWorkspaceLeaseState.Released, true, 0, false)]
    public async Task Unrestricted_startup_requires_settled_durable_Guild_workspace_effects(
        GuildWorkspaceLeaseState leaseState, bool expired, int inFlightMutations, bool refused)
    {
        _secretStore.SetApiKey("test-api-key");

        IServiceScopeFactory scopes = CreateScopeFactory(_credentialStore, includeHostProcessTools: true, escapeHatchOptIn: true);

        await using AsyncServiceScope scope = scopes.CreateAsyncScope();

        var environment = Assert.IsType<FakeHostProcessToolsEnvironmentProbe>(
            scope.ServiceProvider.GetRequiredService<IHostProcessToolsEnvironmentProbe>());

        environment.UnrestrictedToolsOptIn = true;

        HostProcessToolsRuntimePolicy policy = scope.ServiceProvider.GetRequiredService<HostProcessToolsRuntimePolicy>();

        using ArcanumMaintenanceLock held = Assert.IsType<ArcanumMaintenanceLock>(ArcanumMaintenanceLock.TryAcquire(_tempDir));

        await GrimoireDatabaseBootstrapper.EnsureInitializedAsync(
            _secretStore, _passphraseSource, _scopeFactory, _dbPath, _tempDir, held,
            expectedInstallationId: null, CancellationToken.None);

        try
        {
            await SeedGuildWorkspaceLeaseAsync(leaseState, expired, inFlightMutations);

            if (refused)
            {
                var error = await Assert.ThrowsAsync<GrimoireDatabaseUnavailableException>(() =>
                    GrimoireDatabaseBootstrapper.EnsureInitializedAsync(
                        _secretStore, _passphraseSource, scopes, _dbPath, _tempDir, held,
                        expectedInstallationId: null, CancellationToken.None, allowUnrestrictedTools: true));

                Assert.Contains("Guild workspace", error.Message, StringComparison.OrdinalIgnoreCase);

                Assert.False(policy.IsPublished);

                environment.UnrestrictedToolsOptIn = false;

                await GrimoireDatabaseBootstrapper.EnsureInitializedAsync(
                    _secretStore, _passphraseSource, scopes, _dbPath, _tempDir, held,
                    expectedInstallationId: null, CancellationToken.None, allowUnrestrictedTools: true);

                Assert.True(policy.IsPublished);

                Assert.False(policy.UnrestrictedToolsPermitted);
            }
            else
            {
                await GrimoireDatabaseBootstrapper.EnsureInitializedAsync(
                    _secretStore, _passphraseSource, scopes, _dbPath, _tempDir, held,
                    expectedInstallationId: null, CancellationToken.None, allowUnrestrictedTools: true);

                Assert.True(policy.UnrestrictedToolsPermitted);
            }
        }
        finally
        {
            HostProcessToolPolicy.SetStartupDecisionForTests(null);
        }
    }

    private async Task SeedGuildWorkspaceLeaseAsync(GuildWorkspaceLeaseState state, bool expired, int inFlightMutations)
    {
        await using SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Password = _passphraseSource.Passphrase,
            Pooling = false,
        }.ToString());

        await connection.OpenAsync();

        DateTimeOffset now = DateTimeOffset.UtcNow;

        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        Guid generation = Guid.NewGuid();

        Guid principal = (await GuildWorkspaceLeaseStore.GetNativeOperatorPrincipalWithinAsync(
            connection, transaction, generation, CancellationToken.None)).Value;

        GuildWorkspaceLeaseOwner owner = new(GuildWorkspaceLeaseOwnerKind.Operator, principal, null, null,
            null, null, Guid.NewGuid(), generation);

        string digest = new('A', 64);

        GuildWorkspaceLeaseRecord lease = new(Guid.NewGuid(), owner, _tempDir, "{}", digest, Guid.NewGuid(),
            Epoch: 1, Revision: 1, GuildWorkspaceLeaseState.Held, now.AddHours(-2),
            now.AddHours(expired ? -1 : 1), InFlightMutationCount: 0, GuildWorkspaceLeaseEffectKind.Managed, null, Guid.NewGuid(), digest);

        lease = (await GuildWorkspaceLeaseStore.InsertWithinAsync(connection, transaction, lease, CancellationToken.None)).Value;

        if (inFlightMutations != 0 || state is GuildWorkspaceLeaseState.ReconciliationRequired)
        {
            lease = (await GuildWorkspaceLeaseStore.AdmitPermitWithinAsync(
                connection, transaction, lease, lease.HeartbeatAt, CancellationToken.None)).Value;
        }

        if (state is GuildWorkspaceLeaseState.Draining or GuildWorkspaceLeaseState.Released)
        {
            lease = (await GuildWorkspaceLeaseStore.DrainWithinAsync(
                connection, transaction, lease, "test-drain", CancellationToken.None)).Value;
        }

        if (state is GuildWorkspaceLeaseState.ReconciliationRequired)
        {
            lease = (await GuildWorkspaceLeaseStore.FinishPermitWithinAsync(connection, transaction, lease.Id,
                lease.Epoch, lease.HostInstanceId, uncertain: true, CancellationToken.None)).Value;
        }

        Assert.Equal(state, lease.State);

        Assert.Equal(inFlightMutations, lease.InFlightMutationCount);

        await transaction.CommitAsync();
    }
}
