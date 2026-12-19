using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Infrastructure.Data.Schema;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Data.Schema;

public sealed class MetamagicSchemaTests
{
    [Fact]
    public async Task Core44_installation_upgrades_to_empty_protected_Metamagic_state()
    {
        using var file = EvolutionScratchDatabase.Create();

        await using var connection = await file.OpenAsync(default);

        Assert.Equal(CoreSchemaVersionFortyFourFixture.PublishedFingerprint,
            GrimoireSchemaCatalog.ComputeSourceFingerprint(CoreSchemaVersionFortyFourFixture.Objects));

        var prior = await GrimoireSchemaTestInstaller.InstallAndDrainCoreAsync(
            connection, 64, default, CoreSchemaVersionFortyFourFixture.ChainSet());

        Assert.Equal(44, prior.Core.SchemaVersion);

        var current = await GrimoireSchemaTestInstaller.InstallAndDrainCoreAsync(connection, 64, default);

        Assert.Equal(45, current.Core.SchemaVersion);

        await using var command = connection.CreateCommand();

        command.CommandText = "SELECT count(*) FROM metamagic_records";

        Assert.Equal(0L, await command.ExecuteScalarAsync());

        command.CommandText = """
            INSERT INTO metamagic_records VALUES
              ('qualification','q',2,X'01'),('selection','active',1,X'01'),
              ('evidence','q',0,X'01'),('command','c',1,X'01'),('workload','w',0,X'01')
            """;

        await command.ExecuteNonQueryAsync();

        await using (var aborted = connection.BeginTransaction())
        {
            await MetamagicStore.InvalidateRestoredAsync(aborted, default);

            await aborted.RollbackAsync();
        }

        command.CommandText = "SELECT count(*) FROM metamagic_records";

        Assert.Equal(5L, await command.ExecuteScalarAsync());

        await using (var restored = connection.BeginTransaction())
        {
            await MetamagicStore.InvalidateRestoredAsync(restored, default);

            await restored.CommitAsync();
        }

        command.CommandText = "SELECT group_concat(Kind) FROM metamagic_records";

        Assert.Equal("workload", await command.ExecuteScalarAsync());
    }
}
