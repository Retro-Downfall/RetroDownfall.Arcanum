using System.Collections.Immutable;
using System.Text.Json;
using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.InstallationReset;

namespace RetroDownfall.Arcanum.Tests.InstallationReset;

public sealed partial class InstallationResetActiveAuthenticationTests
{
    [Fact]
    public void Legacy_campaign_checkpoint_omits_null_absence_and_authenticates_its_original_bytes()
    {
        InstallationResetActivePayloadV3 legacy = CheckpointPayload();

        HostToolsMarkerPairResetCheckpointV1 checkpoint = Assert.IsType<HostToolsMarkerPairResetCheckpointV1>(
            legacy.HostToolsMarkerPairReset);

        Assert.Null(checkpoint.AbsentCampaignMarkers);

        Assert.Equal(
            Value(FullInstallationResetMarkerPairResetDigests.CampaignInventory(checkpoint.CampaignInventory)),
            Value(FullInstallationResetMarkerPairResetDigests.CampaignInventory(checkpoint.CampaignInventory, null)));

        string canonical = JsonSerializer.Serialize(
            legacy, InstallationResetActiveJsonContext.Default.InstallationResetActivePayloadV3);

        Assert.DoesNotContain("absentCampaignMarkers", canonical, StringComparison.Ordinal);

        InstallationResetActiveEnvelopeV2 envelope = AuthenticatedFixtureEnvelope(canonical);

        InstallationResetActivePayloadV3 reopened = Value(
            OpenFixture(FixtureKey(), FixtureLocation(), envelope.InstallationId, envelope));

        Assert.Equal(canonical, JsonSerializer.Serialize(
            reopened, InstallationResetActiveJsonContext.Default.InstallationResetActivePayloadV3));

        const string checkpointPrefix = "\"hostToolsMarkerPairReset\":{";

        Assert.Contains(checkpointPrefix, canonical, StringComparison.Ordinal);

        string explicitNull = canonical.Replace(checkpointPrefix, checkpointPrefix + "\"absentCampaignMarkers\":null,",
            StringComparison.Ordinal);

        InstallationResetActiveEnvelopeV2 noncanonical = AuthenticatedFixtureEnvelope(explicitNull);

        Assert.True(OpenFixture(FixtureKey(), FixtureLocation(), noncanonical.InstallationId, noncanonical).IsFailure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Authenticated_campaign_absences_round_trip_without_granting_a_marker_intent(bool withPresentMarker)
    {
        InstallationResetActivePayloadV3 original = CheckpointPayload();

        HostToolsMarkerPairResetCheckpointV1 checkpoint = CheckpointWithInventory(
            original.HostToolsMarkerPairReset!, withPresentMarker ? 1 : 0);

        CampaignMarkerAbsenceEntryV1 absent = MarkerAbsenceFixture();

        checkpoint = BindCampaignAbsences(checkpoint, [absent]);

        ImmutableArray<Guid> intentIds = withPresentMarker
            ? [Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00")]
            : [];

        InstallationResetActivePayloadV3 payload = original with
        {
            HostToolsMarkerPairReset = ReceiptCheckpoint(checkpoint, intentIds),
        };

        Guid installationId = payload.FullInstallationResetRemediationClaim!.InstallationId;

        using InstallationResetActiveRecordKeyLease sealKey = InstallationResetActiveRecordKeyLease.Mint(FixtureKey());

        InstallationResetActiveEnvelopeV2 envelope = Value(InstallationResetActiveRecordAuthenticator.Seal(
            sealKey,
            FixtureLocation(),
            installationId,
            revision: 1,
            InstallationResetActiveRecordAuthenticator.ZeroDigest,
            payload));

        InstallationResetActivePayloadV3 reopened = Value(
            OpenFixture(FixtureKey(), FixtureLocation(), installationId, envelope));

        InstallationResetActivePayloadV3 copied = InstallationResetActivePayloadV3.FromRecord(reopened.ToRecord());

        HostToolsMarkerPairResetCheckpointV1 recovered = Assert.IsType<HostToolsMarkerPairResetCheckpointV1>(
            copied.HostToolsMarkerPairReset);

        Assert.Equal(absent, Assert.Single(recovered.AbsentCampaignMarkers!.Value));

        Assert.Equal(checkpoint.CampaignMarkerInventoryDigest, recovered.CampaignMarkerInventoryDigest);

        Assert.Equal(checkpoint.OwnerEffectDigest, recovered.OwnerEffectDigest);

        Assert.Equal((ulong)intentIds.Length, recovered.MarkerIntentCount);

        Assert.Equal(intentIds.ToArray(), recovered.OrderedMarkerIntentIds!.Value.ToArray());

        HostToolsMarkerPairResetCheckpointV1 extraIntent = ReceiptCheckpoint(
            checkpoint, intentIds.Add(Guid.Parse("44332211-6655-8877-99aa-bbccddeeff00")));

        Assert.True(InstallationResetActiveRecordAuthenticator.ValidatePayload(
            payload with { HostToolsMarkerPairReset = extraIntent }).IsFailure);
    }

    [Fact]
    public void Authenticated_checkpoint_rejects_overlapping_or_rewritten_campaign_absence_evidence()
    {
        InstallationResetActivePayloadV3 original = CheckpointPayload();

        HostToolsMarkerPairResetCheckpointV1 present = CheckpointWithInventory(original.HostToolsMarkerPairReset!, 1);

        CampaignMarkerAbsenceEntryV1 absent = MarkerAbsenceFixture();

        Assert.True(FullInstallationResetMarkerPairResetDigests.CampaignInventory(
            present.CampaignInventory, [absent with { CampaignId = present.CampaignInventory[0].CampaignId }]).IsFailure);

        Assert.True(FullInstallationResetMarkerPairResetDigests.CampaignInventory(
            present.CampaignInventory, [absent, absent]).IsFailure);

        Assert.True(FullInstallationResetMarkerPairResetDigests.CampaignInventory(
            present.CampaignInventory, []).IsFailure);

        HostToolsMarkerPairResetCheckpointV1 valid = BindCampaignAbsences(present, [absent]);

        CampaignMarkerAbsenceEntryV1 foreign = absent with { IndexedPhysicalIdentityDigest = DigestRange(0x19) };

        HostToolsMarkerPairResetCheckpointV1[] rewritten =
        [
            valid with { AbsentCampaignMarkers = null },
            valid with { AbsentCampaignMarkers = [foreign] },
            valid with { AbsentCampaignMarkers = [absent with { PriorPathRevision = 2 }] },
            valid with { AbsentCampaignMarkers = [absent with { CanonicalDisplayPathDigest = DigestRange(0x29) }] },
            BindCampaignAbsences(present, [foreign]) with { OwnerEffectDigest = valid.OwnerEffectDigest },
        ];

        Assert.All(rewritten, candidate =>
        {
            string canonical = JsonSerializer.Serialize(
                original with { HostToolsMarkerPairReset = candidate },
                InstallationResetActiveJsonContext.Default.InstallationResetActivePayloadV3);

            InstallationResetActiveEnvelopeV2 authenticated = AuthenticatedFixtureEnvelope(canonical);

            Assert.True(OpenFixture(FixtureKey(), FixtureLocation(), authenticated.InstallationId, authenticated).IsFailure);
        });
    }

    private static CampaignMarkerAbsenceEntryV1 MarkerAbsenceFixture() =>
        new(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), 1, DigestRange(0x40), DigestRange(0x60));

    private static HostToolsMarkerPairResetCheckpointV1 BindCampaignAbsences(
        HostToolsMarkerPairResetCheckpointV1 checkpoint,
        ImmutableArray<CampaignMarkerAbsenceEntryV1> absent)
    {
        CovenantDigest digest = Value(
            FullInstallationResetMarkerPairResetDigests.CampaignInventory(checkpoint.CampaignInventory, absent));

        FullInstallationResetSignedAttestationProjectionV1 signed = checkpoint.RestartProof.SignedAttestation;

        return checkpoint with
        {
            AbsentCampaignMarkers = absent,
            CampaignMarkerInventoryDigest = digest,
            OwnerEffectDigest = Value(FullInstallationResetMarkerPairResetDigests.FullResetEffect(
                signed.OperationId,
                signed.InstallationId,
                signed.HostToolsTransitionId,
                signed.TaintMasterKeyVersion,
                signed.AuthorityFingerprint,
                signed.DatabaseMarkerDigest,
                signed.OsMarkerDigest,
                signed.RemediationActionDigest,
                digest)),
        };
    }
}
