using RetroDownfall.Arcanum.Infrastructure.Data.Schema;

namespace RetroDownfall.Arcanum.Tests.Fixtures;

/// <summary>Published Core 44 before Metamagic qualification.</summary>
internal static class CoreSchemaVersionFortyFourFixture
{
    internal const string PublishedFingerprint = GrimoireSchemaVersionChains.Core44SourceFingerprint;

    internal static IReadOnlyList<GrimoireSchemaObject> Objects { get; } =
        [.. GrimoireSchemaCatalog.CoreObjects.Where(item => item.Name != "metamagic_records")];

    internal static GrimoireSchemaVersionChainSet ChainSet()
    {
        GrimoireSchemaVersionChainSet current = GrimoireSchemaVersionChains.Default;

        return new GrimoireSchemaVersionChainSet(
        [
            new GrimoireSchemaVersionChain(
                GrimoireSchemaManifestBuilder.Build(GrimoireSchemaFamily.Core, GrimoireSchemaTransactionTier.Core, 44, PublishedFingerprint, Objects),
                Objects, [.. current.ForTier(GrimoireSchemaTransactionTier.Core).Steps.Where(step => step.ToVersion <= 44)]),
            current.ForTier(GrimoireSchemaTransactionTier.CovenantCanonical),
            current.ForTier(GrimoireSchemaTransactionTier.CovenantAccelerator),
            current.ForTier(GrimoireSchemaTransactionTier.GuildCanonical),
        ]);
    }
}
