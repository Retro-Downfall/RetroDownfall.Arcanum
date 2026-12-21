using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Evaluation;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Live
{
    internal static JsonObject Population(string environment)
    {
        JsonArray Tasks(int variant) => new([.. UncoachedProbe.Kinds.Select(kind => new JsonObject
        {
            ["id"] = Digest(new JsonArray("uncoached-read-v2", kind, variant)), ["kind"] = kind, ["variant"] = variant,
        })]);

        // Earlier pilots exposed variants zero through eleven. Neither split is eligible for release.
        return Generations.Freeze(Tasks(12), Tasks(13), environment, verifiedPilot: true);
    }

    internal static async Task<JsonObject> GenerationsAsync(CliOptions options, CancellationToken token)
    {
        string state = options.Required("state");

        string executable = options.Required("executable");

        string modelDigest = options.Required("model-digest");

        Require(Identity(modelDigest), "modelDigest");

        string apphost = Transport.BinaryDigest(executable);

        string version, binary;

        await using (var provider = await Ollama.StartAsync(options, token))
        {
            Require(provider.Model == options.Required("model"), "model");

            version = provider.Version;

            binary = provider.Binary;
        }

        var args = options.With("version", version).With("apphost", apphost).With("reasoning", "low").With("output-budget", "1024");

        JsonObject IdentityOfRun() => new()
        {
            ["apphost"] = Transport.BinaryDigest(executable), ["model"] = modelDigest, ["version"] = version,
            ["provider"] = FileHash(binary), ["context"] = 32768, ["seed"] = 452, ["budget"] = 1024, ["effort"] = "low",
            ["tool"] = FileHash(Environment.ProcessPath ?? throw new InvalidDataException("missingTool")),
        };

        var frozen = IdentityOfRun();

        var spec = Population(Digest(frozen));

        string pin = Digest(spec);

        return Receipt.Execute(state, pin, fence =>
        {
            JsonObject Observe(JsonObject task, JsonObject? manifest, Func<bool> active)
            {
                token.ThrowIfCancellationRequested();

                Require(JsonNode.DeepEquals(frozen, IdentityOfRun()), "environmentChanged");

                var row = UncoachedProbe.ObserveAsync(args, task, manifest, active, token).GetAwaiter().GetResult();

                Console.Error.WriteLine($"Observed {task["kind"]} {Manifest.Revision(manifest)[..10]} {row["outcome"]} {row["calls"]} {row["tokens"]}");

                return row;
            }

            var report = Generations.Run(spec, pin, ProposeEdits, Observe, fence);

            Require(JsonNode.DeepEquals(frozen, IdentityOfRun()) && report["outcome"].Text() == "noSelection", "pilotBoundary");

            return new()
            {
                ["spec"] = spec, ["environment"] = frozen, ["outcome"] = report["outcome"].Text(),
                ["reportDigest"] = Digest(report), ["report"] = report,
            };
        });
    }
}
