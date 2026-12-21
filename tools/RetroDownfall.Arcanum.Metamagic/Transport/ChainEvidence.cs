using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Transport;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Chain
{
    private const string When = "readRangeCompleted";

    private static JsonObject Node(string id, string parent, JsonObject read) => new()
    {
        ["id"] = id,
        ["requires"] = new JsonArray(new JsonObject { ["id"] = parent, ["when"] = When }),
        ["action"] = new JsonObject { ["tool"] = "read_file", ["arguments"] = read.Copy() }
    };

    internal static JsonObject Plan(JsonObject[] reads)
    {
        var call = reads[0].Copy();

        call["metamagic"] = new JsonObject
        {
            ["version"] = 2,
            ["nodes"] = new JsonArray(Node("b", "root", reads[1]), Node("c", "b", reads[2]))
        };

        return call;
    }

    private static JsonObject Sequence(JsonObject[] reads)
    {
        var call = reads[0].Copy();

        call["metamagic"] = new JsonObject
        {
            ["version"] = 3, ["reads"] = new JsonArray(reads[1].Copy(), reads[2].Copy())
        };

        return call;
    }

    internal static string PlanFingerprint(JsonObject[] reads, string first = "b", string second = "c") => Hash(Compact(new JsonArray(
        "arcanum.metamagic.plan.v2",
        new JsonArray("root", reads[0]["relativePath"].Text(), 1, 1, new JsonArray()),
        new JsonArray(first, reads[1]["relativePath"].Text(), 1, 1, new JsonArray(new JsonArray("root", When))),
        new JsonArray(second, reads[2]["relativePath"].Text(), 1, 1, new JsonArray(new JsonArray(first, When))))));

    internal static (JsonObject Checks, JsonObject Costs) InspectArm(JsonObject raw, string mode, string marker,
        byte[] witness, Func<string, JsonObject> fetch, Dictionary<string, string>? files = null)
    {
        var reads = files?.Keys.Select(Arg).ToArray() ?? [ReadProof.Ready, ReadProof.Result, Arg("docs/third.txt")];

        string[] values = files?.Values.ToArray() ?? ["READY", "SECOND", marker];

        var sends = raw["physicalSends"]!.AsArray();

        var completions = CompletedUsage(raw["hostEvents"] as JsonArray ?? []);

        int[] indices = mode switch { "chain-v2" or "sequence" => [0], "plan-v2" => [0, 2], _ => [0, 1, 2] };

        int[] counts = mode == "batch" ? [0, 3] : [.. indices, 3];

        var declaration = sends.FirstOrDefault()?["metamagicDeclaration"];

        var checks = new JsonObject
        {
            ["physicalSendSequence"] = sends.Count == counts.Length && sends.Select((item, i) =>
                Integer(item?["priorToolResults"]) == counts[i] && ProbeEvidence.Successful(item) &&
                !IsTrue(item?["refused"]) && !IsTrue(item?["rejected"]) && item?["error"] is null).All(ok => ok),
            ["markerWithheldUntilThirdRead"] = sends.Count == counts.Length && sends.Select((item, i) =>
                item?["markerPresent"] is JsonValue v && v.TryGetValue<bool>(out var visible) && visible == (i == sends.Count - 1)).All(ok => ok),
            ["schemaMatchesMode"] = mode switch
            {
                "sequence" => declaration?["properties"] is JsonObject properties
                    && properties["version"]?["enum"] is JsonArray { Count: 1 } versions && Integer(versions[0]) == 3
                    && properties["reads"]?["type"]?.ToString() == "array",
                "chain-v2" or "plan-v2" => SchemaAdvertisesV2(declaration),
                _ => declaration is null
            }
        };

        JsonObject[][] expected = mode switch
        {
            "ordinary" => [[reads[0]], [reads[1]], [reads[2]]],
            "batch" => [reads],
            "plan-v2" => [[Plan(reads)], [reads[2]]],
            "chain-v2" => [[Plan(reads)]],
            "sequence" => [[Sequence(reads)]],
            _ => throw new InvalidDataException("mode")
        };

        var (calls, results) = InspectReadTurn(raw, checks, sends, completions, reads, values, marker, expected, indices);

        string proof = mode switch
        {
            "chain-v2" or "sequence" => "twoCertifiedLinks", "plan-v2" => "singleCertifiedLink", _ => "ordinaryWithoutCallbacks"
        };

        try
        {
            var logs = raw["callbackLogs"]!.AsArray();

            string work = raw["workId"].Text();

            if (mode is "chain-v2" or "sequence")
            {
                Require(IsTrue(checks["providerCompletions"]) && IsTrue(checks["physicalSendSequence"]) &&
                    IsTrue(checks["actorCallIdsMatchHost"]), "actorGraph");

                var callbacks = ParseChain(logs, witness);

                var receipts = new JsonArray(fetch(callbacks[0]!["predecessorReceipt"].Text()).Copy(),
                    fetch(callbacks[0]!["successorReceipt"].Text()).Copy(), fetch(callbacks[1]!["successorReceipt"].Text()).Copy());

                string[] ids = mode == "sequence" ? ["read1", "read2"] : ["b", "c"];

                VerifyReadReceipts(callbacks, witness, work, completions[0]!["modelCallId"].Text(), calls, results,
                    receipts, reads, PlanFingerprint(reads, ids[0], ids[1]), ids);

                if (mode == "sequence")
                    checks["sequenceRevision"] = callbacks[0]!["revision"].Text() == Manifest.Revision(SequenceManifest());

                if (files is not null)
                {
                    checks["inspectionRevision"] = callbacks[0]!["revision"].Text() ==
                        "814acb10f13075b18886844651e21fcd978645de1e4b1fe4f7f699deb90e522b";
                }
            }
            else if (mode == "plan-v2")
            {
                const string revision = "a6294839389f0e3d7abc6226373e74946ca1f93d3b0260134cd3c2c2102d1a75";

                string author = Hash(completions[0]!["modelCallId"].Text());

                var (events, fallback) = ParseCallbacks(logs, witness, work, revision, author,
                    ["read_file:1:1:" + reads[1]["relativePath"].Text()], planNode: [PlanFingerprint(reads), "b"]);

                Require(events.Count == 2 && fallback.Length == 2 && IsTrue(checks["physicalSendSequence"]) &&
                    IsTrue(checks["actorCallIdsMatchHost"]) && !calls[2].StartsWith("metamagic_", StringComparison.Ordinal) &&
                    ProbeEvidence.CertifiedPair(events, calls, results, counts, revision, work, fetch), "singleCallback");
            }
            else
            {
                Require(logs.Count == 0 && !calls.Any(c => c.StartsWith("metamagic_", StringComparison.Ordinal)), "ordinaryCallbacks");
            }

            checks[proof] = true;
        }
        catch (Exception error) when (ProbeEvidence.Missing(error))
        {
            checks[proof] = false;
        }

        var costs = SummarizeSends(sends, completions);

        if (mode == "sequence") costs["sequenceMetrics"] = SequenceMetrics(raw, sends);

        checks["usageDoesNotConflict"] = costs["sends"]!.AsArray().All(row =>
            row!["totalMatchesHost"] is null || IsTrue(row["totalMatchesHost"]));

        return (checks, costs);
    }
}
