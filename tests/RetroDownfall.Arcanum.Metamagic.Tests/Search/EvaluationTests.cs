using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class EvaluationTests
{
    internal static JsonObject Bindings() => new(Evaluation.Bindings.ToDictionary(k => k, k => (JsonNode?)Digest(k)));

    internal static JsonObject Member(JsonNode id, string split = "search", string stratum = "read") => new()
    {
        ["id"] = $"t{id}", ["family"] = $"f{id}", ["repository"] = $"r{id}", ["duplicates"] = $"d{id}",
        ["workspace"] = Digest(new JsonArray("workspace", id.DeepClone())), ["stratum"] = stratum, ["split"] = split, ["weight"] = 1
    };

    internal static JsonObject Commitment(JsonObject task) =>
        new(Evaluation.Keys.ToDictionary(k => k, k => (JsonNode?)Digest(new JsonArray(k, task[k]!.DeepClone()))));

    internal static JsonObject Plan(int n = 1)
    {
        JsonArray catalog = [.. Enumerable.Range(0, n).Select(i => Member(i)), Member("p", "pilot"), Member("v", "validation")];

        return Evaluation.Freeze(catalog, Bindings(), "search", "cold", [Commitment(Member("sealed"))]);
    }

    internal static JsonObject Controls() =>
        new(Evaluation.Policy()["invariants"]!.AsArray().ToDictionary(k => k.Text(), _ => (JsonNode?)true));

    internal static JsonArray Observations(JsonObject plan, int generation = 0, bool search = false)
    {
        JsonArray rows = [];

        foreach (var item in Evaluation.Assignments(plan).OfType<JsonObject>())
        {
            var arm = item["arm"].Text();

            var hit = arm is "combined" or "guarded";

            var run = generation == 0 ? item["id"].Text() : Digest(new JsonArray(generation, item["id"].Text()));

            var tokens = search && arm == "combined" ? 1200 : 2000;

            JsonArray sends = [];

            for (var i = 0; i < (hit || (search && arm == "context") ? 2 : 3); i++)
            {
                sends.Add(Evaluation.Send(run, i, "main", new() { ["total_tokens"] = tokens }, "0.001",
                    account: Digest(new JsonArray(run, i, "bill")), accountingTokens: tokens));
            }

            rows.Add(Evaluation.Cell(item, run, "verified", 1000, sends, hit ? "hit" : "none"));
        }

        return rows;
    }

    private static JsonObject Report(JsonObject plan, JsonArray rows) =>
        Evaluation.Evaluate(plan, Digest(plan), rows, Controls());

    [Fact]
    public void Frozen_six_arm_experiment_assignments_and_report_retain_existing_receipt_digests()
    {
        var plan = Plan();

        Assert.Equal("24232f400a6b767a6cac26277270936deb83e7ac6499b4457b5a76eb3a60dc18", Digest(plan));

        Assert.Equal("0c19ce7d9c3d500acd1eb46682c359bb00276e1b07fa3b94f5f53a0cad521649", Digest(Evaluation.Assignments(plan)));

        Assert.Equal("12e8f3ea83ec738d9af42bbf596a0f052405dc48d35a8858533390fde3675fcb", Digest(Report(plan, Observations(plan))));

        var pin = Digest(plan);

        plan["environment"]!["model"] = Digest("changed");

        Assert.Throws<InvalidDataException>(() => Evaluation.Evaluate(plan, pin, []));
    }

    [Fact]
    public void Every_family_key_owns_exactly_one_split_including_opaque_final_commitments()
    {
        foreach (var key in Evaluation.Keys)
        {
            var other = Member(1, "validation");

            other[key] = Member(0)[key]!.DeepClone();

            Assert.Throws<InvalidDataException>(() => Evaluation.Freeze([Member(0), other], Bindings(), "search", "cold"));

            Assert.Throws<InvalidDataException>(() => Evaluation.Freeze([Member(0)], Bindings(), "search", "cold", [Commitment(other)]));
        }

        Assert.Throws<InvalidDataException>(() => Evaluation.Freeze([Member(0, "final")], Bindings(), "final", "cold"));

        Assert.Throws<InvalidDataException>(() => Evaluation.Freeze([Member(0)], Bindings(), "search", "cold", [Member(1)]));

        JsonArray members = [.. Enumerable.Range(0, 8).Select(i => Member(i))];

        foreach (var member in members)
        {
            member!["family"] = "one";
        }

        var plan = Evaluation.Freeze(members, Bindings(), "search", "unknown");

        var report = Report(plan, Observations(plan));

        Assert.Equal(1, report["overall"]!["clusters"].Number());

        Assert.Contains("incompletePartition", report["reasons"]!.ToJsonString());

        Assert.Contains("unknownCache", report["reasons"]!.ToJsonString());
    }

    [Fact]
    public void Assignment_receipts_and_billing_must_be_complete_unique_and_aligned()
    {
        var plan = Plan();

        foreach (var key in new[] { "arm", "run", "id", "binding", "cache", "graph", "repeat" })
        {
            var rows = Observations(plan);

            rows[0]![key] = key switch { "cache" => "warm", "repeat" => false, _ => rows[1]![key]!.DeepClone() };

            Assert.Throws<InvalidDataException>(() => Report(plan, rows));
        }

        foreach (var key in new[] { "account", "run", "physical", "ledger" })
        {
            var rows = Observations(plan);

            rows[0]!["sends"]![0]![key] = rows[1]!["sends"]![0]![key]!.DeepClone();

            Assert.Throws<InvalidDataException>(() => Report(plan, rows));
        }

        var missing = Observations(plan);

        missing.RemoveAt(0);

        Assert.Throws<InvalidDataException>(() => Report(plan, missing));

        var extra = Observations(plan);

        extra.Add(extra[0]!.DeepClone());

        Assert.Throws<InvalidDataException>(() => Report(plan, extra));
    }

    [Fact]
    public void Every_send_counts_including_retry_partial_subset_estimated_missing_and_invalid_usage()
    {
        var plan = Plan();

        var rows = Observations(plan);

        var row = rows[0]!.AsObject();

        var run = row["run"].Text();

        row["sends"] = new JsonArray(
            Evaluation.Send(run, 0, "retry", new() { ["total_tokens"] = 0, ["prompt_tokens"] = 50 }, "0"),
            Evaluation.Send(run, 1, "delegated", new() { ["prompt_tokens"] = 20, ["completion_tokens"] = 10, ["cached_tokens"] = 12, ["reasoning_tokens"] = 3 }, "0.125", partial: true),
            Evaluation.Send(run, 2, "finalization", null, estimate: 100),
            Evaluation.Send(run, 3, "retry", new() { ["total_tokens"] = false, ["prompt_tokens"] = 1, ["completion_tokens"] = 1 }),
            Evaluation.Send(run, 4, "unknown", null));

        row["outcome"] = "timeout";

        var report = Report(plan, rows);

        var ordinary = report["overall"]!["arms"]!["ordinary"]!;

        Assert.Equal(8, ordinary["calls"].Number());

        Assert.Equal(6030, ordinary["observedTokens"].Number());

        foreach (var key in new[] { "partial", "failed", "estimatedCalls", "invalidCalls", "missingCalls" })
        {
            Assert.Equal(1, ordinary[key].Number());
        }

        Assert.Null(ordinary["tokensPerAssigned"]);

        Assert.Null(ordinary["usd"]);

        Assert.Null(report["overall"]!["ordinary"]!["saving"]);

        Assert.Contains("unreconciled", report["reasons"]!.ToJsonString());

        Assert.DoesNotContain(run, report.ToJsonString());

        row["breach"] = true;

        Assert.Equal("fail", Report(plan, rows)["decision"].Text());
    }

    [Fact]
    public void Powered_gate_requires_complete_evidence_in_every_stratum_and_accounts_for_all_costs()
    {
        var plan = Plan(1024);

        var rows = Observations(plan);

        var report = Evaluation.Evaluate(plan, Digest(plan), rows, Controls(), "4", "1");

        Assert.Equal("pass", report["decision"].Text());

        Assert.Equal(5000, report["breakEvenTasks"].Number());

        Assert.Equal("inconclusive", Evaluation.Evaluate(plan, Digest(plan), rows)["decision"].Text());

        foreach (var row in rows.Where(r => r!["arm"].Text() == "combined"))
        {
            row!["sends"]!.AsArray().Add(Evaluation.Send(row["run"].Text(), 2, "retry", new() { ["total_tokens"] = 2200 }));
        }

        Assert.Equal("fail", Report(plan, rows)["decision"].Text());
    }

    [Fact]
    public void Confidence_boundaries_are_inclusive_except_for_required_call_reduction()
    {
        var rule = Evaluation.Policy()["ordinary"]!.AsObject();

        Assert.True(Evaluation.Boundary(rule, -0.05, 0.1, -1, 1.25, 12000));

        Assert.False(Evaluation.Boundary(rule, -0.06, 0.1, -1, 1.25, 12000));

        Assert.False(Evaluation.Boundary(rule, -0.05, 0.09, -1, 1.25, 12000));

        Assert.False(Evaluation.Boundary(rule, -0.05, 0.1, 0, 1.25, 12000));

        Assert.False(Evaluation.Boundary(rule, -0.05, 0.1, -1, 1.26, 12000));

        Assert.False(Evaluation.Boundary(rule, -0.05, 0.1, -1, 1.25, 12001));
    }

    [Fact]
    public void No_success_or_zero_usage_has_no_numeric_per_verified_cost_or_saving()
    {
        var plan = Plan();

        var rows = Observations(plan);

        foreach (var row in Evaluation.Objects(rows))
        {
            row["outcome"] = "cancelled";

            foreach (var send in Evaluation.Objects(row["sends"]))
            {
                send["tokens"] = 0;

                send["ledger"]!["tokens"] = 0;
            }
        }

        var report = Report(plan, rows);

        Assert.Equal("inconclusive", report["decision"].Text());

        Assert.Null(report["overall"]!["ordinary"]!["saving"]);

        Assert.Null(report["overall"]!["arms"]!["combined"]!["tokensPerVerified"]);

        Assert.Equal("fail", Evaluation.Evaluate(plan, Digest(plan), rows, new() { ["stop"] = false })["decision"].Text());
    }

    [Fact]
    public void A_stratum_can_pass_against_ordinary_and_still_lose_to_the_incumbent()
    {
        JsonArray catalog = new([.. Enumerable.Range(0, 2048).Select(i => Member(i, stratum: i < 1024 ? "hard" : "easy"))]);

        var plan = Evaluation.Freeze(catalog, Bindings(), "search", "cold", incumbent: "guarded");

        var rows = Observations(plan);

        foreach (var row in Evaluation.Objects(rows).Where(r => r["arm"].Text() == "guarded"))
        {
            var hard = int.Parse(row["task"].Text().AsSpan(1), System.Globalization.CultureInfo.InvariantCulture) < 1024;

            foreach (var send in Evaluation.Objects(row["sends"]))
            {
                send["tokens"] = hard ? 500 : 5000;

                send["ledger"]!["tokens"] = hard ? 500 : 5000;
            }
        }

        var report = Report(plan, rows);

        var hardGroup = report["critical"]![Digest("hard")]!;

        Assert.Equal("pass", hardGroup["ordinary"]!["decision"].Text());

        Assert.Equal("fail", hardGroup["incumbent"]!["decision"].Text());

        Assert.Equal("pass", report["critical"]![Digest("easy")]!["incumbent"]!["decision"].Text());

        Assert.Equal("fail", report["decision"].Text());
    }
}
