using System.Security.Cryptography;
using System.Text.Json.Nodes;
using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class OperatorTests
{
    [Fact]
    public void A_missing_or_ambiguous_ordinary_tool_observation_cannot_qualify_an_installed_revision()
    {
        var digest = Wire.Hash("tools");

        JsonObject Entry(string value) => new() { ["message"] = "Metamagic ordinary tools " + value };

        Assert.Equal(digest, Operator.ToolDigest([Entry(digest)]));

        Assert.Throws<InvalidDataException>(() => Operator.ToolDigest([]));

        Assert.Throws<InvalidDataException>(() => Operator.ToolDigest([Entry(digest), Entry(Wire.Hash("another"))]));

        Assert.Throws<InvalidDataException>(() => Operator.ToolDigest([Entry("missing")]));
    }

    [Fact]
    public void Installed_evidence_requires_the_pinned_work_author_revision_and_actual_settlement()
    {
        string work = Guid.NewGuid().ToString(), attempt = Guid.NewGuid().ToString(), callback = Guid.NewGuid().ToString();

        string decision = Guid.NewGuid().ToString(), prior = Guid.NewGuid().ToString(), successor = Guid.NewGuid().ToString();

        string revision = Wire.Hash("revision"), seal = Wire.Hash("seal");

        var registration = new JsonObject
        {
            ["message"] = $"Metamagic callback {callback} register {work}|{attempt}|{revision}|author|1|{decision}|{prior}|{seal}|{seal}|{seal}"
        };

        var confirmation = new JsonObject { ["message"] = $"Metamagic callback {callback} confirmed {successor} {seal}" };

        var retirement = new JsonObject { ["message"] = $"Metamagic callback {callback} retired authorityChanged" };

        JsonArray Rows(JsonObject settlement) => [settlement.Copy(), registration.Copy()];

        var pair = Operator.Pair(Rows(confirmation), work, revision, "author", false);

        Assert.Equal(prior, pair[0]!["predecessor"].Text());

        Assert.Equal(successor, pair[1]!["successor"].Text());

        Assert.Empty(Operator.Pair(Rows(retirement), work, revision, "author", true));

        Assert.Throws<InvalidDataException>(() => Operator.Pair(Rows(confirmation), Guid.NewGuid().ToString(), revision, "author", false));

        Assert.Throws<InvalidDataException>(() => Operator.Pair(Rows(confirmation), work, Wire.Hash("other"), "author", false));

        Assert.Throws<InvalidDataException>(() => Operator.Pair(Rows(confirmation), work, revision, "different", false));

        Assert.Throws<InvalidDataException>(() => Operator.Pair(Rows(retirement), work, revision, "author", false));

        Assert.Throws<InvalidDataException>(() => Operator.Pair(Rows(confirmation), work, revision, "author", true));

        Assert.Throws<InvalidDataException>(() => Operator.Pair([registration.Copy()], work, revision, "author", false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_synthetic_owner_must_pass_the_actual_Core_verifier(bool manifest)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var verifier = new Operator.Verifier(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));

        var contract = Wire.Hash("disposable");

        var dependencies = new Operator.Dependencies(Wire.Hash("model"), Wire.Hash("lease"),
            Wire.Hash("tools"), Wire.Hash("workspace"));

        List<string> stages = [];

        void Publish(JsonObject message)
        {
            var envelope = new MetamagicEnvelope(Convert.FromBase64String(message["payload"].Text()),
                Convert.FromBase64String(message["signature"].Text()),
                message["evidence"] is null ? null : Convert.FromBase64String(message["evidence"].Text()));

            var attestation = verifier.Verify(envelope, contract);

            Assert.NotNull(attestation);

            Assert.Equal(manifest, attestation.Value.Manifest);

            if (manifest)
            {
                var binding = JsonNode.Parse(envelope.Payload)!["binding"]!;

                Assert.Equal(dependencies.Model, binding["model"].Text());

                Assert.Equal(dependencies.Lease, binding["lease"].Text());

                Assert.Equal(dependencies.Tools, binding["tools"].Text());

                Assert.Equal(dependencies.Workspace, binding["workspace"].Text());
            }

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

            var report = manifest ? Operator.SyntheticV2(path, contract, Sign, Publish, dependencies)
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
