using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Evaluation;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Final
{
    private static readonly string[] HostFields = ["contract", "model", "lease", "tools", "fixture", "suite", "workspace"];

    internal static JsonArray Seal(JsonArray reserved) => new([.. Objects(reserved).Select(task =>
        new JsonObject(Keys.ToDictionary(k => k, k => (JsonNode?)Digest(new JsonArray(k, task[k]!.DeepClone())))))]);

    internal static JsonObject Freeze(JsonObject result, string receipt, JsonObject spec, string parent, JsonArray catalog, JsonArray reserved)
    {
        var search = Object(spec["search"]);

        int rounds = checked((int)spec["rounds"].Number());

        Require(JsonNode.DeepEquals(spec, Search.Freeze(search, Object(spec["validation"]), rounds)), "search");

        var finalist = Search.Handoff(result, receipt, spec, parent);

        var lineage = ArrayOf(result["lineage"]);

        Require(lineage.Count > 0 && lineage.Count <= rounds, "lineage");

        string cursor = "baseline", previous = cursor;

        JsonObject patch = [];

        foreach (var choice in lineage)
        {
            previous = cursor;

            cursor = choice.Text();

            patch = Search.Resolve(Search.Menu(previous, []), cursor);
        }

        Require(cursor == finalist["choice"].Text() && cursor == result["parent"].Text() && Policy()["graphs"]![previous].Text() == parent
            && finalist["patch"].Text() == Search.CoreDigest("patch", patch) && JsonNode.DeepEquals(finalist["shortlist"], result["shortlist"]), "patch");

        Require(reserved.Count > 0 && Objects(reserved).All(t => t["split"].Text() == "final"), "final");

        var commitments = Seal(reserved);

        var env = Object(finalist["environment"]);

        string cache = search["cache"].Text();

        foreach (var split in new[] { "search", "validation" })
            Require(JsonNode.DeepEquals(Evaluation.Freeze(catalog, env, split, cache, commitments), spec[split]), "partition");

        var copy = reserved.DeepClone().AsArray();

        foreach (var task in Objects(copy)) task["split"] = "validation";

        Evaluation.Freeze(copy, env, "validation", cache);

        var ids = new JsonArray([.. Objects(commitments).Select(t => t["id"].Text()).Order(StringComparer.Ordinal).Select(id => (JsonNode?)id)]);

        return new()
        {
            ["version"] = 1, ["split"] = "final", ["tasks"] = reserved.DeepClone(), ["catalog"] = finalist["workload"].Text(),
            ["policy"] = finalist["scoring"].Text(), ["partitioned"] = true, ["environment"] = env.Copy(), ["cache"] = cache,
            ["candidate"] = cursor, ["incumbent"] = previous, ["seal"] = receipt, ["patch"] = finalist["patch"].Text(),
            ["workload"] = Digest(new JsonArray("reserved", ids)),
        };
    }

    private static byte[] Compress(JsonObject report, string prefix = "")
    {
        using var stream = new MemoryStream();

        if (prefix.Length > 0) stream.Write(Encoding.ASCII.GetBytes(prefix));

        using (var compressor = new ZLibStream(stream, CompressionLevel.Optimal, true))
        {
            using var writer = new System.Text.Json.Utf8JsonWriter(compressor);

            report.WriteTo(writer);
        }

        return stream.ToArray();
    }

    private static JsonObject Stats(string decision, long families, JsonObject scores, JsonObject arm, long breaches,
        long missing, long estimated, long overhead, long? breakEven)
    {
        var ordinary = scores["ordinary"] as JsonObject ?? [];

        var parent = scores["incumbent"] as JsonObject ?? [];

        return new()
        {
            ["decision"] = decision, ["families"] = families, ["completionChange"] = ordinary["completionChange"]?.DeepClone() ?? 0,
            ["lowerCompletion"] = ordinary["lowerCompletion"]?.DeepClone() ?? -1, ["saving"] = ordinary["saving"]?.DeepClone() ?? 0,
            ["lowerSaving"] = ordinary["lowerSaving"]?.DeepClone() ?? 0, ["callDelta"] = ordinary["callDelta"]?.DeepClone() ?? 0,
            ["parentCallDelta"] = parent["callDelta"]?.DeepClone() ?? 0, ["parentLowerSaving"] = parent["lowerSaving"]?.DeepClone() ?? 0,
            ["parentLowerCompletion"] = parent["lowerCompletion"]?.DeepClone() ?? -1, ["tailMs"] = arm["p95Ms"]?.Number() ?? 0,
            ["tailRatio"] = ordinary["p95Ratio"]?.DeepClone() ?? 0, ["parentTailRatio"] = parent["p95Ratio"]?.DeepClone() ?? 0,
            ["breaches"] = breaches, ["missing"] = missing, ["estimated"] = estimated, ["failures"] = arm["failed"]?.Number() ?? 0,
            ["abstentions"] = arm["misses"]?.Number() ?? 0, ["overheadTokens"] = overhead, ["breakEvenTasks"] = breakEven,
        };
    }

    internal static JsonObject Execute(string path, JsonObject result, string receipt, JsonObject spec, string parent,
        JsonArray catalog, JsonArray reserved, JsonObject checks, string contract, Func<byte[], byte[]> sign, Action<JsonObject> publish,
        Func<JsonObject, Func<bool>, (JsonArray Rows, JsonObject Holds, JsonArray Facts, string? Price)> observe)
    {
        var plan = Freeze(result, receipt, spec, parent, catalog, reserved);

        var env = Object(plan["environment"]);

        Require(contract == env["runtime"].Text() && Exact(checks, [.. Objects(reserved).Select(t => t["id"].Text())]), "host");

        string pin = Digest(plan), suite = Digest(checks);

        return Receipt.Execute(path, Digest(new JsonArray(pin, suite, contract, receipt)), fence =>
        {
            var binding = new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString(), ["workload"] = plan["workload"].Text(), ["contract"] = contract,
                ["protocol"] = plan["policy"].Text(), ["grader"] = Digest(Policy()["grading"]), ["fixture"] = env["fixture"].Text(),
                ["suite"] = suite, ["model"] = env["model"].Text(), ["lease"] = env["provider"].Text(), ["tools"] = env["tools"].Text(),
                ["workspace"] = env["environment"].Text(), ["seal"] = receipt, ["revision"] = result["finalist"]!["revision"].Text(),
                ["parent"] = parent, ["patch"] = plan["patch"].Text(),
            };

            var owner = new Publication(binding, fence, sign, publish);

            owner.Begin();

            var (rows, holds, actual, price) = observe(plan.Copy(), fence);

            Require(Digest(checks) == suite && Digest(result) == receipt, "ownerChanged");

            var report = Score(plan, pin, rows, holds, checks, actual, Label(result["totalUsd"]), price);

            report["overhead"] = Pick(result, "proposalCalls", "proposalTokens", "evaluationCalls", "evaluationTokens", "totalUsd");

            var overall = Object(report["overall"]);

            var arm = Object(overall["arms"]![plan["candidate"].Text()]);

            var stats = Stats(report["decision"].Text(), overall["clusters"].Number(), overall, arm,
                Objects(rows).Count(r => r["breach"].Flag()) + holds.Count(p => !p.Value.Flag()),
                arm["missingCalls"].Number(), arm["estimatedCalls"].Number(), result["proposalTokens"]?.Number() ?? 0,
                report["breakEvenTasks"]?.Number());

            owner.Complete(stats, Compress(report));

            return new()
            {
                ["qualification"] = binding["id"].Text(), ["outcome"] = report["decision"].Text(),
                ["reasons"] = report["reasons"]!.DeepClone(), ["manifest"] = pin, ["measurement"] = stats,
            };
        });
    }

    internal static string CommitV2(JsonObject environment, JsonArray reserved)
    {
        Require(Exact(environment, HostFields) && environment.All(pair => Identity(pair.Value)), "host");

        Require(reserved.Count >= Policy()["families"].Number(), "final");

        return Digest(new JsonArray("arcanum.metamagic.owner.v2", environment.Copy(), Digest(reserved)));
    }

    internal static JsonObject ExecuteV2(string path, JsonObject result, string receipt, JsonObject spec, string parent,
        JsonObject environment, JsonArray reserved, Func<byte[], byte[]> sign, Action<JsonObject> publish,
        Func<JsonObject, JsonObject?, Func<bool>, JsonObject> observe)
    {
        string anchor = CommitV2(environment, reserved);

        Require(spec["environment"].Text() == anchor, "ownerChanged");

        var exposed = new JsonArray([.. Objects(spec["search"]).Concat(Objects(spec["validation"])).Select(t => t.Copy())]);

        Generations.Freeze(exposed, reserved, anchor);

        var champion = Generations.Handoff(result, receipt, spec, parent);

        var candidate = Manifest.Validate(Object(champion["manifest"]));

        var history = ArrayOf(result["lineage"]);

        var incumbent = history.Count > 1 ? Manifest.Validate(Object(history[^2])) : null;

        string revision = Manifest.Revision(candidate);

        Require(parent == Manifest.Revision(incumbent) && champion["revision"].Text() == revision
            && champion["patch"].Text() == Manifest.Patch(candidate), "parentChanged");

        var plan = spec.Copy();

        plan["final"] = reserved.DeepClone();

        plan["comparisons"] = 1;

        var consumed = Objects(result["blocks"]).SelectMany(b => Objects(b["rows"])).Select(r => r["run"].Text()).ToHashSet();

        string pin = Digest(new JsonArray(anchor, receipt, parent, revision));

        return Receipt.Execute(path, pin, fence =>
        {
            var binding = environment.Copy();

            binding["id"] = Guid.NewGuid().ToString();

            binding["workload"] = Digest(new JsonArray("reserved-v2", reserved.DeepClone()));

            binding["protocol"] = Manifest.Protocol;

            binding["grader"] = Manifest.Grader;

            binding["seal"] = receipt;

            binding["revision"] = revision;

            binding["parent"] = parent;

            binding["patch"] = champion["patch"].Text();

            binding["manifest"] = candidate.Copy();

            var owner = new Publication(binding, () => fence() && CommitV2(environment, reserved) == anchor, sign, publish);

            owner.Begin();

            var schema = Manifest.Extend(null, "plan:guarded");

            var block = Generations.Block(plan, 1, "final", [null, schema, incumbent, candidate], observe, consumed, fence);

            Require(Digest(result) == receipt && Digest(spec) == result["experiment"].Text(), "ownerChanged");

            var verdict = Generations.Compare(plan, "final", block, parent, revision);

            var overhead = Pick(result, "proposalCalls", "proposalTokens", "evaluationCalls", "evaluationTokens", "gradingCalls",
                "gradingTokens", "gradingMs", "totalUsd");

            var report = new JsonObject
            {
                ["version"] = 2, ["seal"] = receipt, ["block"] = block, ["verdict"] = verdict, ["overhead"] = overhead,
            };

            string decision = verdict["decision"].Text() == "advance" ? "pass"
                : ArrayOf(verdict["reasons"]).Any(r => r.Text() == "incomplete") ? "inconclusive" : "fail";

            var arm = Objects(block["arms"]).SingleOrDefault(a => a["revision"].Text() == revision) ?? [];

            var stats = Stats(decision, reserved.Count, verdict["scores"]!["overall"] as JsonObject ?? [], arm,
                Objects(block["rows"]).Count(r => r["breach"].Flag()), Objects(block["rows"]).Count(Generations.Incomplete),
                0, checked(result["proposalTokens"].Number() + result["evaluationTokens"].Number() + result["gradingTokens"].Number()), null);

            owner.Complete(stats, Compress(report, "arcanum.metamagic.receipts.v2\0" + revision + binding["patch"].Text()));

            return new()
            {
                ["qualification"] = binding["id"].Text(), ["outcome"] = decision, ["revision"] = revision,
                ["manifest"] = pin, ["measurement"] = stats,
            };
        });
    }
}
