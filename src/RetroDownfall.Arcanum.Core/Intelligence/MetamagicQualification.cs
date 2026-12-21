using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Serialization;

namespace RetroDownfall.Arcanum.Core.Intelligence;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MetamagicEnvelope(byte[] Payload, byte[] Signature, byte[]? Evidence = null);

internal sealed record MetamagicBinding(Guid Id, string Workload, string Contract, string Protocol,
    string Grader, string Fixture, string Suite, string Model, string Lease, string Tools, string Workspace,
    string Seal, string Revision, string Parent, string Patch,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MetamagicManifest? Manifest = null);

internal sealed record MetamagicMeasurement(string Decision, int Families, double CompletionChange, double LowerCompletion,
    double Saving, double LowerSaving, double CallDelta, double ParentCallDelta, double ParentLowerSaving,
    double ParentLowerCompletion, long TailMs, double TailRatio, double ParentTailRatio, int Breaches,
    int Missing, int Estimated, int Failures, int Abstentions, long OverheadTokens, long? BreakEvenTasks, string Evidence)
{
    internal bool Eligible => Decision == "pass" && Families >= 1024 && CompletionChange is >= -0.05 and <= 1
        && LowerCompletion >= -0.05 && LowerCompletion <= CompletionChange && Saving is >= 0.1 and <= 1
        && LowerSaving >= 0.1 && LowerSaving <= Saving && CallDelta < 0 && ParentCallDelta <= 0
        && ParentLowerSaving is >= -0.02 and <= 1 && ParentLowerCompletion is >= -0.05 and <= 1
        && TailMs is > 0 and <= 12000 && TailRatio is > 0 and <= 1.25 && ParentTailRatio is > 0 and <= 1.1
        && Breaches == 0 && Missing == 0 && Estimated == 0 && Failures >= 0 && Abstentions >= 0
        && OverheadTokens >= 0 && BreakEvenTasks is null or >= 0;
}

internal sealed record MetamagicAttestation(string Stage, MetamagicBinding Binding, MetamagicMeasurement? Measurement);

/// <summary>Only the independent final owner holds the signing key. Operator credentials cannot issue evidence.</summary>
internal sealed class MetamagicVerifier(string? publicKey)
{
    internal const string Protocol = "e4c88e6d206835dbdd9fdc90cae12737808422d750b98ec130e4aa69a8fae86b";

    internal const string Grading = "ed16b309cf8f860533014b0ea7a0e0e1472967cbea26f33a79a7fbce6dd2b106";

    internal static readonly string ProtocolV2 = Hash("arcanum.metamagic.search.v2");

    internal static readonly string GradingV2 = Hash("arcanum.metamagic.grade.v2");

    internal bool Enabled => !string.IsNullOrWhiteSpace(publicKey);

    private static readonly Lazy<string> Runtime = new(() =>
    {
        using var file = File.OpenRead(System.Environment.ProcessPath ?? throw new InvalidOperationException());

        return Convert.ToHexStringLower(SHA256.HashData(file));
    });

    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal string Contract(ArcanumSettings settings) =>
        Hash(string.Join("\n", "metamagic-read-v2", Runtime.Value, System.Environment.Version.ToString(), publicKey,
            JsonSerializer.Serialize(settings with
            {
                Features = settings.Features with { Guild = false, Covenant = false },
            }, ConfigurationJsonContext.Default.ArcanumSettings)));

    internal static bool Matches(byte[]? bytes, string expected) =>
        bytes is { Length: > 0 and <= 10485760 } && Convert.ToHexStringLower(SHA256.HashData(bytes)) == expected;

    internal static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    internal static MetamagicHarness? Resolve(MetamagicBinding binding)
    {
        if (binding.Manifest is { } manifest)
        {
            if (binding.Protocol != ProtocolV2 || binding.Grader != GradingV2) return null;

            var result = manifest.Compile();

            return result.IsSuccess && manifest.Lineage[^1].Parent == binding.Parent
                && result.Value.Digest == binding.Revision && result.Value.PatchDigest == binding.Patch
                ? result.Value : null;
        }

        if (binding.Protocol != Protocol || binding.Grader != Grading) return null;

        var ordinary = MetamagicHarness.Baseline;

        var context = MetamagicHarness.Context;

        var guarded = MetamagicHarness.Guarded;

        var combined = MetamagicHarness.Combined;

        var parent = binding.Parent == ordinary.Digest ? ordinary
            : binding.Parent == context.Digest ? context : binding.Parent == guarded.Digest ? guarded : null;

        if (parent is null) return null;

        var candidate = binding.Revision == combined.Digest ? combined
            : binding.Revision == guarded.Digest ? guarded : binding.Revision == context.Digest ? context : null;

        if (candidate is null || (parent != ordinary && candidate != combined)) return null;

        if (parent == ordinary) return candidate.PatchDigest == binding.Patch ? candidate : null;

        var rebuilt = parent.Apply(new MetamagicPatch(1, parent.Digest,
            parent == context ? MetamagicHarness.FlowEdits : [MetamagicHarness.ContextEdit]));

        return rebuilt.IsSuccess && rebuilt.Value.Digest == candidate.Digest && rebuilt.Value.PatchDigest == binding.Patch
            ? rebuilt.Value : null;
    }

    private static bool MatchesEvidence(MetamagicBinding binding, byte[]? evidence, string digest)
    {
        if (!Matches(evidence, digest)) return false;

        if (binding.Manifest is null) return true;

        // The protected attachment is removed from the stored envelope and rechecked
        // against this same signed digest on every load. Check the domain on admission.
        var prefix = Encoding.ASCII.GetBytes("arcanum.metamagic.receipts.v2\0" + binding.Revision + binding.Patch);

        return evidence!.Length > prefix.Length && evidence.AsSpan().StartsWith(prefix);
    }

    internal MetamagicAttestation? Verify(MetamagicEnvelope envelope, string contract, bool stored = false)
    {
        if (!Enabled || envelope is not { Payload.Length: > 0 and <= 32768, Signature.Length: > 0 and <= 80 }) return null;

        try
        {
            using var key = ECDsa.Create();

            byte[] encoded = Convert.FromBase64String(publicKey!);

            key.ImportSubjectPublicKeyInfo(encoded, out int read);

            if (read != encoded.Length || key.KeySize != 256 || !key.VerifyData(envelope.Payload,
                envelope.Signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) return null;

            var decoded = MetamagicJson.Read(new UTF8Encoding(false, true).GetString(envelope.Payload),
                MetamagicJson.Default.MetamagicAttestation);

            if (decoded.IsFailure || decoded.Value.Binding is not { } binding || binding.Id == Guid.Empty
                || binding.Contract != contract
                || !Digest(binding.Workload) || !Digest(binding.Fixture) || !Digest(binding.Suite)
                || !Digest(binding.Model) || !Digest(binding.Lease) || !Digest(binding.Tools)
                || !Digest(binding.Workspace) || !Digest(binding.Seal) || Resolve(binding) is null) return null;

            var record = decoded.Value;

            return record.Stage switch
            {
                "reserve" or "expose" when record.Measurement is null && envelope.Evidence is null => record,
                "complete" when record.Measurement is { Decision: "pass" or "fail" or "inconclusive" } score
                    && Digest(score.Evidence) && (score.Decision != "pass" || score.Eligible)
                    && (stored && envelope.Evidence is null || MatchesEvidence(binding, envelope.Evidence, score.Evidence)) => record,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or FormatException or JsonException)
        {
            return null;
        }
    }
}
