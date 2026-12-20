using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RetroDownfall.Arcanum.Core.Intelligence;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicStrategy;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class MetamagicManifestTests
{
    // Independently serialized compact JSON and ordered graph digests from the offline compiler.
    private const string Parent = "b08d9ee6c9db309d506b2b2553cd19ab852fc79ba56a8140dc9706b83acd16be";

    private const string Revision = "3707d80dac6a66119e8315fa4b1413c4cd348d43a0c7cb43296bd8fd07e1b309";

    private const string Patch = "d5347ac71ad7370295cfc0a9e9472309727817a8dded840bf61979fe4f0f275c";

    private const string Manifest = """
        {"version":2,"compiler":"read-v2","plan":"chain","context":"history","selection":"none",
         "adapter":"native-read-v1","evidence":"receipts-v2","scope":"knownPair","prompt":"hint",
         "lineage":[{"parent":"492016efc1fd91c753677d7a68d45afdae05b6cbfffba9574a31d041f3fe2367",
                     "operations":["plan:retained","context:history"]},
                    {"parent":"b08d9ee6c9db309d506b2b2553cd19ab852fc79ba56a8140dc9706b83acd16be",
                     "operations":["plan:chain","scope:knownPair","prompt:hint"]}]}
        """;

    private static MetamagicAttestation? Reserve(string manifest = Manifest, string parent = Parent,
        string revision = Revision, string patch = Patch)
    {
        string hash = MetamagicVerifier.Hash("fixture");

        string payload = $$"""
            {"stage":"reserve","binding":{
              "id":"e305a5b5-6c1d-4297-bbc8-079304547641","workload":"{{hash}}","contract":"{{hash}}",
              "protocol":"fa484be90382bacbbfaf7b3b3939ba8ad198cc725fd73743b231e12cacaada99",
              "grader":"6fca602afbd12609326e509213341085bd700748612c71fe94ca1bd7231ca1d6",
              "fixture":"{{hash}}","suite":"{{hash}}","model":"{{hash}}","lease":"{{hash}}",
              "tools":"{{hash}}","workspace":"{{hash}}","seal":"{{hash}}","revision":"{{revision}}",
              "parent":"{{parent}}","patch":"{{patch}}","manifest":{{manifest}}
            },"measurement":null}
            """;

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var verifier = new MetamagicVerifier(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));

        byte[] bytes = Encoding.UTF8.GetBytes(payload);

        return verifier.Verify(new(bytes, key.SignData(bytes, HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence)), hash);
    }

    [Fact]
    public void Two_generation_manifest_redirects_a_retained_read_through_the_guard_and_preserves_history()
    {
        var record = Assert.IsType<MetamagicAttestation>(Reserve());

        var harness = Assert.IsType<MetamagicHarness>(MetamagicVerifier.Resolve(record.Binding));

        Assert.Equal(Revision, harness.Digest);

        Assert.Equal(Patch, harness.PatchDigest);

        Assert.Equal(RelevantHistoryV2, harness.Entry.Strategy);

        Assert.Equal(WizardWithReadChainV2, harness.Next(harness.Entry, MetamagicOutcome.Prepared).Strategy);

        var recovery = Assert.Single(harness.Definition.Nodes, node => node.Strategy == RecoveryV1);

        var guard = harness.Next(recovery, MetamagicOutcome.Continue);

        Assert.Equal(ConfirmedRangeV1, guard.Strategy);

        Assert.Equal(FallbackV1, harness.Next(guard, MetamagicOutcome.Abstain).Strategy);

        Assert.Equal(LiteralReadV1, harness.Next(guard, MetamagicOutcome.Eligible).Strategy);
    }

    [Fact]
    public void A_manifest_cannot_be_detached_from_its_policy_by_a_v1_patch()
    {
        var compiled = MetamagicManifest.Decode(Manifest).Value.Compile().Value;

        var edit = new MetamagicEdit(compiled.Entry, compiled.Entry with { Strategy = ContextV1 }, null, null);

        Assert.True(compiled.Apply(new(1, compiled.Digest, [edit])).IsFailure);
    }

    [Theory]
    [InlineData("if `src/A.cs` is ready inspect `src/B.cs`", true)]
    [InlineData("Read `one.json` only. IF ready, inspect `dir-a/foo.test.json`", true)]
    [InlineData("Read `one.json` only. IF ready, inspect `ONE.JSON`", false)]
    [InlineData("Choose a source after reading `one.json`", false)]
    [InlineData("Compare `one.json` to `two.cs`", false)]
    [InlineData("Read `if/path.json` then inspect `two.cs`", false)]
    [InlineData("Modify `one.json` or `two.cs` according to the diff", false)]
    [InlineData("if `one.json` is ready inspect `two.cs` or `three.md`", false)]
    [InlineData("if `one.json` is ready inspect `two.cs` `", false)]
    [InlineData("if `one.json` is ready inspect `../two.cs`", false)]
    [InlineData("if `one.json` is ready inspect `/two.cs`", false)]
    [InlineData("if `one.json` is ready inspect `tŵo.cs`", false)]
    [InlineData("if `one.json` is ready inspect `target`", false)]
    [InlineData("if `one.json` is ready inspect `file..cs`", false)]
    public void Known_pair_scope_uses_only_bounded_pre_action_facts(string prompt, bool applies)
    {
        var compiled = MetamagicManifest.Decode(Manifest).Value.Compile().Value;

        Assert.Equal(applies, compiled.AppliesTo(prompt));

        Assert.True(MetamagicHarness.Guarded.AppliesTo(prompt));
    }

    private static MetamagicAttestation? Complete(MetamagicBinding binding, byte[] evidence)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var verifier = new MetamagicVerifier(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));

        var score = new MetamagicMeasurement("pass", 1024, 0, -0.03, 0.22, 0.13, -1, -1, 0.11, -0.01,
            3500, 1.01, 0.95, 0, 0, 0, 0, 0, 300, null, Convert.ToHexStringLower(SHA256.HashData(evidence)));

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new MetamagicAttestation("complete", binding, score),
            MetamagicJson.Default.MetamagicAttestation);

        return verifier.Verify(new(payload, key.SignData(payload, HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence), evidence), binding.Contract);
    }

    [Fact]
    public void A_valid_signature_and_matching_hash_cannot_relabel_v1_evidence_or_another_patch()
    {
        var binding = Reserve()!.Binding;

        byte[] old = "facts"u8.ToArray();

        byte[] header = Encoding.ASCII.GetBytes("arcanum.metamagic.receipts.v2\0" + Revision + Patch);

        Assert.Null(Complete(binding, old));

        Assert.Null(Complete(binding, header));

        Assert.Null(Complete(binding, Encoding.ASCII.GetBytes("arcanum.metamagic.receipts.v2\0" + Revision + Parent + "facts")));

        Assert.Null(Complete(binding, Encoding.ASCII.GetBytes("arcanum.metamagic.receipts.v2\0" + Parent + Patch + "facts")));

        var completed = Assert.IsType<MetamagicAttestation>(Complete(binding, [.. header, .. old]));

        Assert.Equal(binding, completed.Binding);
    }

    [Fact]
    public void Guard_removal_and_reintroduction_rebuild_all_ports_and_bind_each_generation()
    {
        var chain = MetamagicManifest.Decode(Manifest).Value;

        var retired = chain with
        {
            Plan = "retained",
            Context = "recent",
            Lineage = chain.Lineage.Add(new(Revision, ["plan:retained", "context:recent"])),
        };

        var retained = retired.Compile().Value;

        Assert.Equal("b73aa2885362ed0c5141932f6d9d3d35bedc02218f6c43138d643b8756e104a3", retained.Digest);

        Assert.Equal(RecentHistoryV2, retained.Entry.Strategy);

        Assert.DoesNotContain(retained.Definition.Nodes, n => n.Strategy is ConfirmedRangeV1 or LiteralReadV1);

        var recovery = Assert.Single(retained.Definition.Nodes, n => n.Strategy == RecoveryV1);

        Assert.Equal(FallbackV1, retained.Next(recovery, MetamagicOutcome.Continue).Strategy);

        var ordered = retired with
        {
            Context = "full",
            Plan = "fixed",
            Selection = "fixed",
            Scope = "always",
            Prompt = "schema",
            Lineage = retired.Lineage.Add(new(retained.Digest, ["plan:fixed", "context:full", "prompt:schema", "scope:always"])),
        };

        var active = ordered.Compile().Value;

        Assert.Equal("fb4c00ee728da3bb0dc0812b073f23509be9c08d4e4e2d6e951bbcb1354cbbb7", active.Digest);

        Assert.Equal("de682b1f267fc4d36d2ac4bedcc6e0d6f3af3ce894e88d3d666495b76b6981da", active.PatchDigest);

        Assert.Equal(MetamagicSelectionPolicy.Fixed, active.Selection);

        Assert.Equal(MetamagicHarness.SelectionFixed.Encode(), active.Encode());

        Assert.NotEqual(MetamagicHarness.SelectionFixed.Digest, active.Digest);

        Assert.True(active.AppliesTo("single request"));

        var excessive = ordered with
        {
            Scope = "knownPair",
            Lineage = ordered.Lineage.Add(new(active.Digest, ["scope:knownPair"])),
        };

        Assert.True(excessive.Compile().IsFailure);
    }

    [Fact]
    public void An_order_change_keeps_semantics_but_requires_a_different_lineage_commitment()
    {
        var reordered = Manifest.Replace("\"scope:knownPair\",\"prompt:hint\"", "\"prompt:hint\",\"scope:knownPair\"", StringComparison.Ordinal);

        var manifest = MetamagicManifest.Decode(reordered).Value;

        var harness = manifest.Compile().Value;

        Assert.Equal(Revision, harness.Digest);

        Assert.NotEqual(Patch, harness.PatchDigest);

        Assert.Null(Reserve(reordered));

        Assert.NotNull(Reserve(reordered, patch: harness.PatchDigest!));

        Assert.NotEqual(MetamagicManifest.Decode(Manifest).Value, manifest);

        Assert.Equal(manifest, MetamagicManifest.Decode(manifest.Encode()).Value);
    }

    [Fact]
    public void Scope_only_edits_change_the_revision_even_when_the_underlying_graph_is_unchanged()
    {
        var chain = MetamagicManifest.Decode(Manifest).Value;

        var all = chain with { Scope = "always", Lineage = chain.Lineage.Add(new(Revision, ["scope:always"])) };

        var changed = all.Compile().Value;

        Assert.Equal(chain.Compile().Value.Encode(), changed.Encode());

        Assert.NotEqual(Revision, changed.Digest);

        var cycle = chain with { Lineage = all.Lineage.Add(new(changed.Digest, ["scope:knownPair"])) };

        Assert.True(cycle.Compile().IsFailure);
    }

    [Theory]
    [InlineData("read-v2", "read-v1")]
    [InlineData("native-read-v1", "native-visual-v1")]
    [InlineData("native-read-v1", "external-tool-v1")]
    [InlineData("receipts-v2", "receipts-v1")]
    [InlineData("\"none\"", "\"fixed\"")]
    [InlineData("\"history\"", "\"full\"")]
    [InlineData("\"knownPair\"", "\"always\"")]
    [InlineData("\"hint\"", "\"schema\"")]
    [InlineData("\"chain\"", "\"single\"")]
    [InlineData("\"plan:retained\",", "")]
    [InlineData("\"plan:retained\"", "\"plan:retained\",\"plan:single\"")]
    [InlineData("context:history", "context:full")]
    [InlineData("prompt:hint", "benchmark:holdout")]
    [InlineData("prompt:hint", "guard:bypass")]
    [InlineData("plan:chain", "plan:external")]
    [InlineData("\"plan:chain\"", "null")]
    [InlineData("\"version\":2", "\"version\":2,\"version\":2")]
    [InlineData("\"version\":2", "\"version\":2,\"weights\":{}")]
    [InlineData(Parent, Revision)]
    public void Unsupported_or_stale_lineage_cannot_qualify(string before, string after)
    {
        string forged = Manifest.Replace(before, after, StringComparison.Ordinal);

        Assert.True(MetamagicManifest.Decode(forged).IsFailure);

        Assert.Null(Reserve(forged));
    }

    [Fact]
    public void Neither_protocol_can_borrow_the_other_grader_or_revision()
    {
        var current = Reserve()!.Binding;

        Assert.Null(Reserve(parent: Revision));

        Assert.Null(Reserve(revision: Parent));

        Assert.Null(Reserve(patch: Revision));

        Assert.Null(MetamagicVerifier.Resolve(current with { Protocol = MetamagicVerifier.Protocol }));

        Assert.Null(MetamagicVerifier.Resolve(current with { Grader = MetamagicVerifier.Grading }));

        Assert.Null(MetamagicVerifier.Resolve(current with { Manifest = null }));

        var original = current with
        {
            Protocol = MetamagicVerifier.Protocol,
            Grader = MetamagicVerifier.Grading,
            Manifest = null,
            Revision = MetamagicHarness.Guarded.Digest,
            Parent = MetamagicHarness.Baseline.Digest,
            Patch = MetamagicHarness.Guarded.PatchDigest!,
        };

        var completed = Assert.IsType<MetamagicAttestation>(Complete(original, "facts"u8.ToArray()));

        string wire = JsonSerializer.Serialize(completed, MetamagicJson.Default.MetamagicAttestation);

        Assert.DoesNotContain("\"manifest\"", wire, StringComparison.Ordinal);

        Assert.Null(MetamagicVerifier.Resolve(original with { Manifest = current.Manifest }));

        Assert.Null(MetamagicVerifier.Resolve(original with { Protocol = MetamagicVerifier.ProtocolV2 }));
    }
}
