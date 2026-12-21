using RetroDownfall.Arcanum.Infrastructure.Data.Schema;

namespace RetroDownfall.Arcanum.Tests.Fixtures;

/// <summary>Core 43, before the work message inbox was installed.</summary>
internal static class CoreSchemaVersionFortyThreeFixture
{
    internal const string PublishedFingerprint = "DEBAD9D4C78A4607138C99057DE0389F9FECEDC1CAA9F60673AFB4C2DF0060DC";

    internal static IReadOnlyList<GrimoireSchemaObject> Objects { get; } =
    [
        .. CoreSchemaVersionFortyFourFixture.Objects.Where(item => item.Name is not
            ("inference_work_inboxes" or "inference_work_messages" or "idx_inference_work_inboxes_session")),
    ];

    internal static GrimoireSchemaVersionChainSet ChainSet()
    {
        GrimoireSchemaVersionChainSet current = GrimoireSchemaVersionChains.Default;

        return new GrimoireSchemaVersionChainSet(
        [
            new GrimoireSchemaVersionChain(
                GrimoireSchemaManifestBuilder.Build(GrimoireSchemaFamily.Core, GrimoireSchemaTransactionTier.Core, 43, PublishedFingerprint, Objects),
                Objects, [.. current.ForTier(GrimoireSchemaTransactionTier.Core).Steps.Where(step => step.ToVersion <= 43)]),
            current.ForTier(GrimoireSchemaTransactionTier.CovenantCanonical),
            current.ForTier(GrimoireSchemaTransactionTier.CovenantAccelerator),
            current.ForTier(GrimoireSchemaTransactionTier.GuildCanonical),
        ]);
    }
}
