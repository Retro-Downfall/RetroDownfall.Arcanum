using Microsoft.Data.Sqlite;
using RetroDownfall.Arcanum.Infrastructure.Data.Schema;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Data.Schema;

public sealed class InferenceWorkInputSchemaTests
{
    [Fact]
    public async Task Core_43_upgrade_installs_ordered_work_message_receipts()
    {
        using var file = EvolutionScratchDatabase.Create();

        await using SqliteConnection connection = await file.OpenAsync(default);

        Assert.Equal(CoreSchemaVersionFortyThreeFixture.PublishedFingerprint,
            GrimoireSchemaCatalog.ComputeSourceFingerprint(CoreSchemaVersionFortyThreeFixture.Objects));

        var before = await GrimoireSchemaTestInstaller.InstallAndDrainCoreAsync(
            connection, 64, default, CoreSchemaVersionFortyThreeFixture.ChainSet());

        Assert.Equal(43, before.Core.SchemaVersion);

        var upgraded = await GrimoireSchemaTestInstaller.InstallAndDrainCoreAsync(connection, 64, default);

        Assert.Equal(45, upgraded.Core.SchemaVersion);

        await using SqliteCommand command = connection.CreateCommand();

        command.CommandText = """
            SELECT count(*) FROM sqlite_schema
            WHERE type = 'table' AND name IN ('inference_work_inboxes', 'inference_work_messages')
            """;

        long tables = (long)(await command.ExecuteScalarAsync())!;

        Assert.True(tables == 2, $"Expected both inference work receipt tables. Found {tables}. Core schema fingerprint: {GrimoireSchemaCatalog.CoreSchemaFingerprint}.");
    }
}
