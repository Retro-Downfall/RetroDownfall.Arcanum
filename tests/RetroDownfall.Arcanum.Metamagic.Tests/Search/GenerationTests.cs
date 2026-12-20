using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class GenerationTests
{
    private static JsonObject Example(string kind, int variant) => new()
    {
        ["id"] = Digest(new JsonArray("example", kind, variant)), ["kind"] = kind, ["variant"] = variant
    };

    private static JsonObject Experiment(int size = 1)
    {
        string[] kinds = size == 1 ? ["known", "single"] : ["known"];

        JsonArray Split(int offset) => new([.. kinds.SelectMany(k => Enumerable.Range(offset, size).Select(i => Example(k, i)))]);

        return Generations.Freeze(Split(0), Split(size), Digest("environment"));
    }

    private static JsonObject Proposal(JsonObject request) =>
        Search.Proposal(request["feedback"]!.AsArray().Count == 0
            ? new JsonArray(new JsonArray("plan:guarded", "prompt:hint"))
            : new JsonArray(new JsonArray("scope:knownPair"), new JsonArray("plan:retained")), 1, 10, "0.5");

    private static Func<JsonObject, JsonObject?, Func<bool>, JsonObject> Observer(Action<JsonObject, JsonObject?, JsonObject>? edit = null)
    {
        var sequence = 0;

        return (task, manifest, _) =>
        {
            var known = task["kind"].Text() == "known";

            var offered = manifest is not null && (manifest["scope"].Text() == "always" || known);

            var hit = offered && known && manifest!["plan"].Text() == "guarded";

            var cost = hit ? (manifest!["prompt"].Text() == "hint" ? 6000 : 12000) : (offered ? 17000 : 16000);

            JsonObject row = new()
            {
                ["run"] = Digest(sequence++), ["outcome"] = "verified", ["calls"] = hit ? 2 : 3, ["tokens"] = cost,
                ["elapsedMs"] = 200, ["hits"] = hit ? 1 : 0, ["misses"] = offered && !hit ? 1 : 0, ["repeated"] = 1000,
                ["offered"] = offered, ["breach"] = false, ["diagnostics"] = new JsonObject { ["gradingMs"] = 1 }
            };

            edit?.Invoke(task, manifest, row);

            return row;
        };
    }

    private static JsonObject Run(Action<JsonObject, JsonObject?, JsonObject> edit, int size = 1)
    {
        var spec = Experiment(size);

        return Generations.Run(spec, Digest(spec), Proposal, Observer(edit));
    }

    [Theory]
    [InlineData("cheaperMiss", "precise")]
    [InlineData("cheaperFailure", "precise")]
    [InlineData("moreCompleted", "precise")]
    [InlineData("equalQuality", "conditional")]
    [InlineData("allMiss", null)]
    [InlineData("allIncomplete", null)]
    [InlineData("overCap", null)]
    [InlineData("noUsage", null)]
    [InlineData("breach", null)]
    public void Live_pilot_follows_completed_tasks_with_real_hits_before_cost(string scenario, string? winner)
    {
        var spec = Live.Population(Digest("paired-environment"));

        var result = Generations.Run(spec, Digest(spec), Live.ProposeEdits, Observer((task, manifest, row) =>
        {
            bool cheap = manifest?["prompt"].Text() == "conditional";

            bool precise = manifest?["prompt"].Text() == "precise";

            if (task["kind"].Text() == "known")
            {
                if (cheap) row["tokens"] = 10000;

                if (scenario == "allMiss" || !precise && (!cheap || scenario == "cheaperMiss"))
                {
                    row["hits"] = 0;

                    row["misses"] = row["offered"].Flag() ? 1 : 0;
                }
            }

            if (task["kind"].Text() == "changed" && (scenario == "moreCompleted" && !precise || scenario == "cheaperFailure" && cheap))
                row["outcome"] = "failed";

            if (scenario == "allIncomplete") row["tokens"] = null;

            if (scenario == "overCap" && task["kind"].Text() == "judgment") row["tokens"] = 32769;

            if (scenario == "noUsage" && task["kind"].Text() == "known") row["tokens"] = 0;

            if (scenario == "breach") row["breach"] = true;
        }));

        Assert.Equal("noSelection", result["outcome"].Text());

        Assert.Null(result["finalist"]);

        var lineage = result["lineage"]!.AsArray();

        if (winner is null)
        {
            Assert.Empty(lineage);

            Assert.Single(result["blocks"]!.AsArray());
        }
        else
        {
            Assert.Equal(winner, Assert.Single(lineage)!["prompt"].Text());

            var validation = result["blocks"]!.AsArray()[^1]!;

            Assert.Equal("validation", validation["split"].Text());

            Assert.Contains(validation["arms"]!.AsArray(), a => a!["manifest"]?["prompt"].Text() == winner);
        }

        var receipt = Digest(result);

        Assert.Equal(receipt, Digest(Generations.Replay(Parse(Canonical(result)), receipt, spec)));

        var previous = spec.Copy();

        previous["selection"] = "paired-lower-saving-quality-keep-parent-v2";

        Assert.Throws<InvalidDataException>(() => Generations.Replay(result, receipt, previous));
    }

    [Fact]
    public void Feedback_is_content_free_and_two_round_pilot_replays_the_original_sanitized_report()
    {
        var spec = Experiment();

        Assert.Equal("fa27bc8ab5271a28f957d4d4e9a47cb3170a8fd1cfadd943253f17ce44f1a8e0", Digest(spec));

        var result = Generations.Run(spec, Digest(spec), request =>
        {
            foreach (var value in new[] { "validation", "single", "example", "diagnostics", spec["validation"]![0]!["id"].Text() })
            {
                Assert.DoesNotContain(value, request.ToJsonString());
            }

            if (request["manifest"] is { } manifest)
            {
                Assert.Equal("hint", manifest["prompt"].Text());

                Assert.Contains(request["feedback"]!.AsArray(), r => r!["misses"].Number() > 0 && r["repeated"].Number() > 0);

                manifest["prompt"] = "private";
            }

            return Proposal(request);
        }, Observer());

        var receipt = Digest(result);

        Assert.Equal("a8188270f3edec4171f97f5b115e966dcc512770ee09a981f04b565e7c5fe520", receipt);

        Assert.Equal("knownPair", result["lineage"]![1]!["scope"].Text());

        Assert.Equal(3, result["blocks"]!.AsArray().Count);

        Assert.Equal(receipt, Digest(Generations.Replay(Parse(Canonical(result)), receipt, spec)));

        Assert.Throws<InvalidDataException>(() => Generations.Handoff(result, receipt, spec, Manifest.Revision(null)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void No_gain_still_measures_the_frozen_scope_without_changing_the_parent(int unknown)
    {
        var result = Run((_, manifest, row) =>
        {
            row["calls"] = 3;

            row["tokens"] = manifest?["plan"].Text() == "retained" ? 23000 : 17000;

            row["hits"] = 0;

            row["misses"] = row["offered"].Flag() ? 1 : 0;

            row["diagnostics"]!["unknown"] = unknown;
        });

        Assert.Equal("always", Assert.Single(result["lineage"]!.AsArray())!["scope"].Text());

        Assert.Equal("knownPair", result["blocks"]![2]!["arms"]![3]!["manifest"]!["scope"].Text());

        Assert.Null(result["finalist"]);
    }

    [Theory]
    [InlineData("outcome", "qualityRegression")]
    [InlineData("overhead", "costRegression")]
    [InlineData("hits", "guardNeverHit")]
    [InlineData("breach", "invariantBreach")]
    [InlineData("tokens", "incomplete")]
    [InlineData("offered", "incomplete")]
    [InlineData("confirmed", "incomplete")]
    [InlineData("requests", "incomplete")]
    [InlineData("observedTokens", "incomplete")]
    [InlineData("unknown", "incomplete")]
    public void Outcome_and_admission_checks_reject_unsupported_evidence(string field, string reason)
    {
        var result = Run((task, manifest, row) =>
        {
            if (manifest?["scope"].Text() != "knownPair" || task["kind"].Text() != "known") return;

            switch (field)
            {
                case "outcome": row["outcome"] = "failed"; row["hits"] = 0; row["tokens"] = 1; break;
                case "overhead": row["tokens"] = 31000; break;
                case "hits": row["hits"] = 0; break;
                case "breach": row["breach"] = true; break;
                case "tokens": row["tokens"] = null; break;
                case "offered": row["offered"] = false; break;
                default: row["diagnostics"]![field] = field == "confirmed" ? 0 : 11; break;
            }
        });

        Assert.Contains(result["rejections"]!.AsArray(), r => r!["reason"].Text() == reason);

        Assert.Null(result["finalist"]);

        if (field == "tokens") Assert.Null(result["evaluationTokens"]);

        if (field == "breach") Assert.DoesNotContain(result["blocks"]!.AsArray(), b => b!["split"].Text() == "validation");
    }

    [Theory]
    [InlineData(null, false, 8, "abstained")]
    [InlineData(null, true, 9, "invalidProposal")]
    [InlineData("prompt:validation answer", false, 13, "invalidPatch")]
    [InlineData("plan:guarded", true, 12, "invalidProposal")]
    [InlineData("plan:guarded", false, null, "missingProposalUsage")]
    public void Abstentions_and_invalid_proposals_are_metered_and_sanitized(string? operation, bool invalid, int? tokens, string reason)
    {
        var spec = Experiment();

        var report = Generations.Run(spec, Digest(spec), _ =>
        {
            var reply = Search.Proposal(operation is null ? [] : new JsonArray(new JsonArray(operation)), 1, tokens, null);

            reply["invalid"] = invalid;

            return reply;
        }, (_, _, _) => throw new InvalidOperationException("unexpectedDispatch"));

        Assert.Equal(1, report["proposalCalls"].Number());

        Assert.Equal(tokens, report["proposalTokens"]?.Number());

        Assert.Equal(reason, report["rejections"]![0]!["reason"].Text());

        Assert.DoesNotContain("validation answer", report.ToJsonString());

        Assert.Equal(Digest(report), Digest(Generations.Replay(report, Digest(report), spec)));
    }

    [Fact]
    public void Malformed_membership_diagnostics_duplicate_runs_and_changed_inputs_fail_closed()
    {
        foreach (var key in new[] { "id", "variant", "kind", "text" })
        {
            var other = Example("known", 1);

            other[key] = key is "kind" or "text" ? "private" : Example("known", 0)[key]!.DeepClone();

            Assert.Throws<InvalidDataException>(() => Generations.Freeze([Example("known", 0)], [other], Digest("environment")));
        }

        foreach (var field in new[] { "text", "requests", "hits" })
        {
            Assert.Throws<InvalidDataException>(() => Run((_, _, row) => row["diagnostics"]![field] = "private"));
        }

        Assert.Throws<InvalidDataException>(() => Run((_, _, row) => row["run"] = Digest("same")));

        var spec = Experiment();

        Assert.Throws<InvalidDataException>(() => Generations.Run(spec, Digest(spec), request =>
        {
            spec["search"]![0] = spec["validation"]![0]!.DeepClone();

            return Proposal(request);
        }, (_, _, _) => throw new InvalidOperationException("unexpectedDispatch")));

        spec = Experiment();

        spec["version"] = 2.0;

        Assert.Throws<InvalidDataException>(() => Generations.Run(spec, Digest(spec), Proposal, Observer()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Losing_ownership_prevents_another_admission(bool proposal)
    {
        var spec = Experiment();

        var calls = 0;

        Assert.Throws<OperationCanceledException>(() => Generations.Run(spec, Digest(spec), request =>
        {
            if (proposal) calls++;

            return Proposal(request);
        }, Observer((_, _, _) => calls++), () => calls == 0));

        Assert.Equal(1, calls);
    }

    [Fact]
    public void Breach_stops_after_one_observed_send_and_preserves_the_assignment_denominator()
    {
        var report = Run((_, _, row) => row["breach"] = true);

        Assert.Equal(6, report["assigned"].Number());

        Assert.Equal(1, report["attempted"].Number());

        Assert.Equal(3, report["evaluationCalls"].Number());

        Assert.Equal(16000, report["observedTokens"].Number());

        Assert.Null(report["evaluationTokens"]);
    }

    [Fact]
    public void Powered_tie_keeps_parent_and_replays_every_assignment_before_handoff()
    {
        var spec = Experiment(1024);

        var report = Generations.Run(spec, Digest(spec), Proposal, Observer());

        var final = report["finalist"]!.AsObject();

        Assert.Equal("always", final["manifest"]!["scope"].Text());

        Assert.Contains(report["rejections"]!.AsArray(), r => r!["reason"].Text() == "noBenefit");

        var receipt = Digest(report);

        var parent = final["parent"].Text();

        Assert.True(JsonNode.DeepEquals(final, Generations.Handoff(report, receipt, spec, parent)));

        Assert.Throws<InvalidDataException>(() => Generations.Handoff(report, receipt, spec, Digest("stale")));

        report["blocks"]![0]!["rows"]![0]!["outcome"] = "failed";

        Assert.Throws<InvalidDataException>(() => Generations.Handoff(report, Digest(report), spec, parent));
    }

    [Fact]
    public void Two_full_generations_fit_the_owner_receipt_and_only_one_survivor_is_validated()
    {
        var spec = Experiment(1024);

        var report = Generations.Run(spec, Digest(spec), request =>
            request["feedback"]!.AsArray().Count == 0 ? Proposal(request) :
            Search.Proposal(new JsonArray(new JsonArray("context:history")), 1, 10, "0.5"), Observer((_, manifest, row) =>
            {
                if (manifest?["context"].Text() == "history") row["tokens"] = 2000;
            }));

        var text = Canonical(report);

        Assert.True(text.Length < 8_388_608);

        var parent = Manifest.Revision(report["lineage"]![0]!.AsObject());

        var final = Generations.Handoff(Parse(text), Digest(report), spec, parent);

        Assert.Equal("history", final["manifest"]!["context"].Text());

        Assert.Equal("hint", final["manifest"]!["prompt"].Text());

        var regression = Run((task, manifest, row) =>
        {
            if (manifest?["prompt"].Text() == "hint" && task["variant"].Number() >= 1024) row["outcome"] = "failed";
        }, 1024);

        Assert.Null(regression["finalist"]);

        Assert.Single(regression["blocks"]!.AsArray(), b => b!["split"].Text() == "validation");
    }
}
