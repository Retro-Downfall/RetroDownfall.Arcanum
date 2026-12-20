using System.Text.Json.Nodes;
using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>The offline tool can propose a patch. Core alone can compile it.</summary>
internal static class Manifest
{
    internal const string ConditionalInstruction = MetamagicManifest.ConditionalInstruction;

    internal const string LiteralInstruction = MetamagicManifest.LiteralInstruction;

    internal const string ResponseInstruction = MetamagicManifest.ResponseInstruction;

    internal static readonly string Protocol = MetamagicVerifier.ProtocolV2;

    internal static readonly string Grader = MetamagicVerifier.GradingV2;

    internal static JsonObject Extend(JsonObject? manifest, params string[] operations)
    {
        var parent = manifest is null ? MetamagicHarness.Baseline : Compile(manifest);

        var current = parent.Manifest ?? new MetamagicManifest(2, "read-v2", "", "full", "none",
            "native-read-v1", "receipts-v2", "always", "schema", []);

        var next = current.Apply(new(parent.Digest, [.. operations]));

        Wire.Require(next is not null && next.Compile().IsSuccess, "invalidEdit");

        return Wire.Parse(next.Encode());
    }

    internal static MetamagicHarness Compile(JsonObject manifest)
    {
        var parsed = MetamagicJson.Read(Wire.Compact(manifest), MetamagicJson.Default.MetamagicManifest);

        Wire.Require(parsed.IsSuccess, "manifest");

        var compiled = parsed.Value.Compile();

        Wire.Require(compiled.IsSuccess, "staleParent");

        return compiled.Value;
    }

    internal static string Revision(JsonObject? manifest) => (manifest is null ? MetamagicHarness.Baseline : Compile(manifest)).Digest;

    internal static string Patch(JsonObject manifest) => Compile(manifest).PatchDigest!;

    internal static JsonObject Validate(JsonObject manifest) => Wire.Parse(Compile(manifest).Manifest!.Encode());
}
