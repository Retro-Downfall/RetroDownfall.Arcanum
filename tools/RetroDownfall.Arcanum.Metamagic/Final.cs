using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Evaluation;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Only owner observations can confirm a result. Neither the proposer nor the actor can award success.</summary>
internal static partial class Final
{
    internal static bool Grade(JsonObject expected, JsonObject actual, string run, string assignment, string grader)
    {
        if (Label(actual["run"]) != run || Label(actual["assignment"]) != assignment || Label(actual["grader"]) != grader
            || Label(actual["workspace"]) != expected["workspace"].Text() || Label(actual["kind"]) != expected["kind"].Text()) return false;

        if (expected["kind"].Text() == "read")
        {
            return expected["marker"].Text().Length > 0 && expected["reads"] is JsonArray { Count: 2 }
                && Label(actual["marker"]) == expected["marker"].Text() && JsonNode.DeepEquals(actual["reads"], expected["reads"]);
        }

        return expected["kind"].Text() == "process"
            && new[] { "complete", "completed", "independent" }.All(k => Boolean(actual[k]) && actual[k].Flag())
            && Count(actual["exit"]) && actual["exit"].Number() == expected["exit"].Number()
            && new[] { "failed", "skipped" }.All(k => Count(actual[k]) && actual[k].Number() == 0)
            && expected["required"] is JsonArray { Count: > 0 } && JsonNode.DeepEquals(actual["passed"], expected["required"]);
    }

    internal static JsonObject Pick(JsonObject source, params string[] keys) =>
        new(keys.ToDictionary(key => key, key => source[key]?.DeepClone()));

    private static JsonObject Facts(JsonObject item)
    {
        static JsonArray Commit(JsonNode? items) => new([.. ArrayOf(items ?? new JsonArray()).Select(k => (JsonNode?)Digest(k))]);

        if (item["kind"].Text() == "read") return new() { ["marker"] = Digest(item["marker"]), ["reads"] = Commit(item["reads"]) };

        var facts = Pick(item, "exit", "completed", "complete", "skipped", "failed", "independent");

        Require(facts.All(p => p.Value is null || Boolean(p.Value) || Count(p.Value)), "processEvidence");

        facts["tests"] = Commit(item["passed"] ?? item["required"]);

        return facts;
    }

    internal static JsonObject Score(JsonObject plan, string pin, JsonArray rows, JsonObject holds, JsonObject checks,
        JsonArray facts, string? experiment, string? grading)
    {
        Require(plan["version"].Number() == 1 && plan["split"].Text() == "final" && Digest(plan) == pin
            && plan["policy"].Text() == Digest(Policy()), "pin");

        var tasks = Objects(plan["tasks"]).ToDictionary(t => t["id"].Text());

        Require(Exact(checks, [.. tasks.Keys]) && rows.Count == facts.Count, "fixture");

        ValidateRows(plan, rows);

        var evidence = new JsonArray();

        var graded = new JsonArray();

        var callbacks = new HashSet<string>();

        for (int i = 0; i < rows.Count; i++)
        {
            var row = Object(rows[i]);

            var actual = Object(facts[i]);

            var expected = Object(checks[row["task"].Text()]);

            Require(Identity(actual["workspace"]) && expected["workspace"].Text() == tasks[row["task"].Text()]["workspace"].Text()
                && actual["assignment"].Text() == row["id"].Text() && actual["run"].Text() == row["run"].Text()
                && actual["grader"].Text() == plan["environment"]!["grader"].Text(), "evidenceBinding");

            if (row.ContainsKey("callbackEvidence") || actual.ContainsKey("callbackEvidence"))
            {
                Require(row["callbackEvidence"] is JsonArray links && JsonNode.DeepEquals(links, actual["callbackEvidence"])
                    && links.Count == (row["guard"].Text() == "hit" ? 1 : 0)
                    && links.All(link => Identity(link) && callbacks.Add(link.Text())), "callbackEvidence");
            }

            var scored = row.Copy();

            if (row["outcome"].Text() == "verified" && !Grade(expected, actual, row["run"].Text(), row["id"].Text(), actual["grader"].Text()))
                scored["outcome"] = "failed";

            graded.Add((JsonNode)scored);

            var proof = Pick(scored, "run", "guard", "elapsedMs", "outcome");

            proof["assignment"] = row["id"].Text();

            proof["grader"] = actual["grader"].Text();

            proof["workspace"] = actual["workspace"].Text();

            proof["expectedWorkspace"] = expected["workspace"].Text();

            proof["expected"] = Digest(expected);

            proof["observed"] = Digest(actual);

            proof["expectedFacts"] = Facts(expected);

            proof["observedFacts"] = Facts(actual);

            proof["accounting"] = new JsonArray([.. Objects(row["sends"]).Select(s =>
                Pick(s, "physical", "account", "phase", "kind", "tokens", "estimate", "partial", "usd"))]);

            if (row.ContainsKey("callbackEvidence")) proof["callbackEvidence"] = row["callbackEvidence"]!.DeepClone();

            evidence.Add((JsonNode)proof);
        }

        var report = ScoreValidated(plan, pin, graded, holds, experiment, grading);

        var arms = Object(report["overall"]!["arms"]);

        var cost = Charges([Money(experiment), Money(grading), .. arms.Select(p => Money(p.Value!["usd"]))]);

        report["breakEvenTasks"] = report["decision"].Text() == "pass" ? Volume(arms, plan["candidate"].Text(), cost) : null;

        report["controls"] = holds.Copy();

        report["evidence"] = evidence;

        report["evidenceRoot"] = Digest(evidence);

        return report;
    }
}

/// <summary>The signing key stays with the owner. Each acknowledged stage fences the next one.</summary>
internal sealed class Publication(JsonObject binding, Func<bool> fence, Func<byte[], byte[]> sign, Action<JsonObject> publish)
{
    internal void Begin()
    {
        Stage("reserve");

        Stage("expose");

        Require(fence(), "lostOwnership");
    }

    internal void Complete(JsonObject stats, byte[] proof)
    {
        Require(proof.Length is > 0 and <= 10_485_760, "proofSize");

        stats["evidence"] = Convert.ToHexStringLower(SHA256.HashData(proof));

        Stage("complete", stats, proof);
    }

    private void Stage(string name, JsonObject? stats = null, byte[]? proof = null)
    {
        Require(fence(), "lostOwnership");

        var bytes = Encoding.UTF8.GetBytes(Compact(new JsonObject
        {
            ["stage"] = name, ["binding"] = binding.Copy(), ["measurement"] = stats?.Copy(),
        }));

        var envelope = new JsonObject
        {
            ["payload"] = Convert.ToBase64String(bytes), ["signature"] = Convert.ToBase64String(sign(bytes)),
        };

        if (proof is not null) envelope["evidence"] = Convert.ToBase64String(proof);

        Require(fence(), "lostOwnership");

        publish(envelope);
    }
}
