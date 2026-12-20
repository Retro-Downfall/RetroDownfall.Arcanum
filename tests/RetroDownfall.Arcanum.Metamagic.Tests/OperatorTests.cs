using System.Security.Cryptography;
using System.Text.Json.Nodes;
using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class OperatorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_synthetic_owner_must_pass_the_actual_Core_verifier(bool manifest)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var verifier = new Operator.Verifier(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));

        var contract = Wire.Hash("disposable");

        List<string> stages = [];

        void Publish(JsonObject message)
        {
            var envelope = new MetamagicEnvelope(Convert.FromBase64String(message["payload"].Text()),
                Convert.FromBase64String(message["signature"].Text()),
                message["evidence"] is null ? null : Convert.FromBase64String(message["evidence"].Text()));

            var attestation = verifier.Verify(envelope, contract);

            Assert.NotNull(attestation);

            Assert.Equal(manifest, attestation.Value.Manifest);

            stages.Add(attestation.Value.Stage);

            if (envelope.Evidence is { } proof)
            {
                Assert.True(attestation.Value.Eligible);

                proof[^1] ^= 1;

                Assert.Null(verifier.Verify(envelope, contract));
            }
        }

        var home = Directory.CreateTempSubdirectory();

        try
        {
            var path = Path.Combine(home.FullName, "owner");

            byte[] Sign(byte[] bytes) => key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

            var report = manifest ? Operator.SyntheticV2(path, contract, Sign, Publish)
                : Operator.Synthetic(path, contract, Sign, Publish, "guarded");

            Assert.Equal("pass", report["outcome"].Text());

            Assert.Equal(["reserve", "expose", "complete"], stages);

            Assert.True(JsonNode.DeepEquals(report, Receipt.Inspect(path)));
        }
        finally
        {
            home.Delete(true);
        }
    }
}
