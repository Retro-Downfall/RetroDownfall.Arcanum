using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Tests.EvaluationTests;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class SearchTests
{
    private static JsonObject Experiment(int size = 1, int rounds = 1)
    {
        JsonArray catalog = [Member("pilot", "pilot")];

        for (var i = 0; i < size; i++)
        {
            catalog.Add(Member(i));

            catalog.Add(Member($"v{i}", "validation"));
        }

        JsonObject Split(string split) =>
            Evaluation.Freeze(catalog, Bindings(), split, "cold", [Commitment(Member("sealed"))]);

        return Search.Freeze(Split("search"), Split("validation"), rounds);
    }

    private static (JsonArray Rows, JsonObject Holds, string? Price) Trial(JsonObject plan, int generation) =>
        (Observations(plan, generation, search: true), Controls(), "0");

    [Fact]
    public void Only_reviewed_actions_can_extend_the_exact_compiled_parent()
    {
        var baseline = Search.Menu("baseline", []);

        foreach (var action in new[] { "context", "guarded", "combined" })
        {
            Assert.Equal(baseline["parent"].Text(), Search.Resolve(baseline, action)["parentDigest"].Text());
        }

        foreach (var action in new[] { "redirect", "retained", "tools", "build-test", "answer", "combined ", "validation" })
        {
            Assert.Throws<InvalidDataException>(() => Search.Resolve(baseline, action));
        }

        baseline["graph"]!["entry"] = "tools";

        Assert.Throws<InvalidDataException>(() => Search.Resolve(baseline, "combined"));

        var context = Search.Menu("context", []);

        Assert.Equal(6, Search.Resolve(context, "combined")["operations"]!.AsArray().Count);

        Assert.Throws<InvalidDataException>(() => Search.Resolve(context, "guarded"));

        Assert.Throws<InvalidDataException>(() => Search.Menu("baseline", [new JsonObject { ["prompt"] = "private" }]));
    }

    [Fact]
    public void Unpowered_search_keeps_the_parent_and_preserves_prior_spec_and_report_digests()
    {
        var spec = Experiment();

        Assert.Equal("4a8c46bf7b790028a9292c82dbe6a8c04d083eafb1e715965f36b29d3ccc550e", Digest(spec));

        var result = Search.Run(spec, Digest(spec), Search.Fixture, Trial);

        Assert.Equal("281002b3c87f4ced3eaeffe1f489e3b9521966e9a6fbef57436368135c3d4e02", Digest(result));

        Assert.Null(result["finalist"]);

        var search = spec["search"]!.AsObject();

        Assert.Throws<InvalidDataException>(() => Search.Freeze(search, search));

        Assert.Throws<InvalidDataException>(() => Search.Run(spec, Digest("changed"), Search.Fixture, Trial));

        Assert.Throws<OperationCanceledException>(() => Search.Run(spec, Digest(spec), Search.Fixture, Trial, () => false));
    }

    [Fact]
    public void Unmetered_proposals_and_incomplete_evidence_never_look_free()
    {
        var spec = Experiment();

        var missing = Search.Run(spec, Digest(spec), _ => Search.Proposal(new JsonArray("combined"), 1, null, null), Trial);

        Assert.Equal(0, missing["attempted"].Number());

        Assert.Null(missing["proposalTokens"]);

        Assert.Equal("missingProposalUsage", missing["rejections"]![0]!["reason"].Text());

        var pending = Search.Run(spec, Digest(spec), Search.Fixture, (plan, generation) =>
        {
            var trial = Trial(plan, generation);

            var row = trial.Rows[0]!;

            row["outcome"] = "unattempted";

            row["sends"] = new JsonArray();

            row["reconciled"] = false;

            return trial;
        });

        Assert.Equal(11, pending["attempted"].Number());

        Assert.Null(pending["evaluationTokens"]);

        Assert.Null(pending["totalUsd"]);

        Assert.Null(pending["breakEvenTasks"]);
    }

    [Fact]
    public void Two_rounds_freeze_one_champion_and_bind_the_independent_owner_and_parent()
    {
        var spec = Experiment(1024, 2);

        JsonObject Propose(JsonObject request)
        {
            Assert.DoesNotContain("validation", request.ToJsonString());

            return Search.Proposal(request["feedback"]!.AsArray().Count == 0 ? new JsonArray("context", "redirect") : new JsonArray("combined"), 1, 10, "0.50");
        }

        var result = Search.Run(spec, Digest(spec), Propose, Trial);

        Assert.Equal("inactive", result["outcome"].Text());

        Assert.Equal(3 * 12288, result["attempted"].Number());

        Assert.Equal(20, result["proposalTokens"].Number());

        Assert.True(result["breakEvenTasks"].Number() > 1000);

        Assert.Equal("missingGuard", result["rejections"]![0]!["reason"].Text());

        var parent = Search.Menu("context", [])["parent"].Text();

        var pin = Digest(result);

        Assert.Equal("combined", Search.Handoff(result, pin, spec, parent)["choice"].Text());

        Assert.Throws<InvalidDataException>(() => Search.Handoff(result, pin, spec, Digest("stale")));

        result["finalist"]!["graph"]!["entry"] = "tools";

        Assert.Throws<InvalidDataException>(() => Search.Handoff(result, pin, spec, parent));

        Assert.Throws<InvalidDataException>(() => Search.Run(spec, Digest(spec), Propose, (plan, _) => Trial(plan, 0)));
    }

    [Fact]
    public void Digest_breaks_ties_and_holdout_failure_never_reopens_selection()
    {
        var spec = Experiment(1024);

        var result = Search.Run(spec, Digest(spec), _ => Search.Proposal(new JsonArray("guarded", "context"), 0, 0, "0"), (plan, generation) =>
        {
            var trial = Trial(plan, generation);

            if (plan["split"].Text() == "validation") trial.Holds["settlement"] = false;

            return trial;
        });

        Assert.Equal("context", Assert.Single(result["lineage"]!.AsArray()).Text());

        Assert.Single(result["comparisons"]!.AsArray(), c => c!["split"].Text() == "validation");

        Assert.Null(result["finalist"]);
    }
}
