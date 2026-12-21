using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Evaluation;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Exercise the complete owner path with synthetic results. No provider, private catalogue or production profile.</summary>
internal static partial class Operator
{
    private static JsonObject Item(string key, string split) => new()
    {
        ["id"] = key, ["family"] = key, ["repository"] = key, ["duplicates"] = key, ["workspace"] = Digest(new JsonArray("workspace", key)),
        ["stratum"] = "read", ["split"] = split, ["weight"] = 1,
    };

    private static (JsonArray Rows, JsonObject Holds, string? Price) Fixture(JsonObject plan, JsonNode generation)
    {
        var rows = new JsonArray();

        foreach (var assignment in Objects(Assignments(plan)))
        {
            string run = Digest(new JsonArray(generation.DeepClone(), assignment["id"].Text()));

            bool guarded = assignment["arm"].Text() is "guarded" or "combined";

            int tokens = guarded ? 1000 : 3000;

            var sends = new JsonArray();

            for (int i = 0; i < (guarded ? 2 : 3); i++)
                sends.Add((JsonNode)Send(run, i, "main", new() { ["total_tokens"] = tokens },
                    account: Digest(new JsonArray(run, i, "account")), accountingTokens: tokens));

            rows.Add((JsonNode)Cell(assignment, run, "verified", 1000, sends, guarded ? "hit" : "none"));
        }

        var holds = new JsonObject(ArrayOf(Policy()["invariants"]).ToDictionary(k => k.Text(), _ => (JsonNode?)true));

        return (rows, holds, null);
    }

    internal static JsonObject Synthetic(string path, string contract, Func<byte[], byte[]> sign, Action<JsonObject> publish, string choice)
    {
        var reserved = new JsonArray([.. Enumerable.Range(0, 1024).Select(i => Item($"{choice}f{i}", "final"))]);

        var catalog = new JsonArray(Item(choice + "pilot", "pilot"));

        foreach (string split in new[] { "search", "validation" })
        {
            for (int i = 0; i < 1024; i++) catalog.Add((JsonNode)Item($"{choice}{split}{i}", split));
        }

        var env = EnvironmentFor(Bindings);

        env["runtime"] = contract;

        env["grader"] = Digest(Policy()["grading"]);

        var commitments = Final.Seal(reserved);

        var spec = Search.Freeze(Freeze(catalog, env, "search", "cold", commitments), Freeze(catalog, env, "validation", "cold", commitments));

        var result = Search.Run(spec, Digest(spec), _ => Search.Proposal(new JsonArray(choice), 0, 0, "0"),
            (plan, generation) => Fixture(plan, generation));

        Require(result["outcome"].Text() == "inactive", "syntheticSearch");

        var checks = new JsonObject();

        foreach (var task in Objects(reserved))
        {
            checks[task["id"].Text()] = new JsonObject
            {
                ["kind"] = "read", ["workspace"] = task["workspace"].Text(), ["marker"] = "ok", ["reads"] = new JsonArray("a", "b"),
            };
        }

        (JsonArray, JsonObject, JsonArray, string?) Observe(JsonObject plan, Func<bool> fence)
        {
            Require(fence(), "lostOwnership");

            var (rows, holds, price) = Fixture(plan, "final");

            var facts = new JsonArray();

            foreach (var row in Objects(rows))
            {
                var observation = Object(checks[row["task"].Text()]).Copy();

                observation["run"] = row["run"].Text();

                observation["assignment"] = row["id"].Text();

                observation["grader"] = env["grader"].Text();

                facts.Add((JsonNode)observation);
            }

            return (rows, holds, facts, price);
        }

        var report = Final.Execute(path, result, Digest(result), spec, Policy()["graphs"]!["baseline"].Text(),
            catalog, reserved, checks, contract, sign, publish, Observe);

        Require(report["outcome"].Text() == "pass", "syntheticFinal");

        return report;
    }

    private static JsonObject EnvironmentFor(string[] fields) =>
        new(fields.ToDictionary(k => k, k => (JsonNode?)Digest(new JsonArray("fixture", k))));

    internal static JsonObject SyntheticV2(string path, string contract, Func<byte[], byte[]> sign, Action<JsonObject> publish,
        Dependencies installed)
    {
        static JsonArray Families(int start) => new([.. Enumerable.Range(start, 1024).Select(i => new JsonObject
        {
            ["id"] = Digest(new JsonArray("synthetic", i)), ["kind"] = "known", ["variant"] = i,
        })]);

        var environment = EnvironmentFor(["model", "lease", "tools", "fixture", "suite", "workspace"]);

        environment["contract"] = contract;

        environment["model"] = installed.Model;

        environment["lease"] = installed.Lease;

        environment["tools"] = installed.Tools;

        environment["workspace"] = installed.Workspace;

        var reserved = Families(2048);

        var spec = Generations.Freeze(Families(0), Families(1024), Final.CommitV2(environment, reserved));

        int sequence = 0;

        JsonObject Observe(JsonObject task, JsonObject? manifest, Func<bool> fence)
        {
            Require(fence(), "lostOwnership");

            int calls = manifest is null ? 3 : 2, hits = manifest is null ? 0 : 1;

            int cost = manifest is null ? 16000 : manifest["prompt"].Text() == "schema" ? 12000 : manifest["scope"].Text() == "always" ? 6000 : 2000;

            return new()
            {
                ["run"] = Digest(new JsonArray("synthetic", sequence++)), ["outcome"] = "verified", ["calls"] = calls, ["tokens"] = cost,
                ["elapsedMs"] = 200, ["hits"] = hits, ["misses"] = 0, ["repeated"] = 200, ["offered"] = manifest is not null,
                ["breach"] = false, ["diagnostics"] = new JsonObject
                {
                    ["confirmed"] = hits, ["requests"] = calls, ["observedTokens"] = cost, ["gradingMs"] = 1,
                },
            };
        }

        static JsonObject Choose(JsonObject request)
        {
            var operations = ArrayOf(request["feedback"]).Count > 0
                ? new JsonArray("scope:knownPair") : new JsonArray("plan:guarded", "prompt:hint");

            return Search.Proposal(new JsonArray(operations), 0, 0, "0");
        }

        var result = Generations.Run(spec, Digest(spec), Choose, Observe);

        Require(result["outcome"].Text() == "inactive" && ArrayOf(result["lineage"]).Count == 2, "searchV2");

        var report = Final.ExecuteV2(path, result, Digest(result), spec, result["finalist"]!["parent"].Text(),
            environment, reserved, sign, publish, Observe);

        Require(report["outcome"].Text() == "pass", "finalV2");

        return report;
    }
}
