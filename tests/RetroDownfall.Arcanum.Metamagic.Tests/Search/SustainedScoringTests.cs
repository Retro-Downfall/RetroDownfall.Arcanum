using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class SustainedScoringTests
{
    private static JsonObject Row(string arm, string family, int tokens, string stratum = "dependencyChain",
        int repeat = 0, string variant = "original", string block = "coldFresh") => new()
    {
        ["arm"] = arm, ["family"] = Hash(family), ["stratum"] = stratum, ["variant"] = variant, ["repeat"] = repeat,
        ["block"] = block, ["outcome"] = "verified", ["late"] = false, ["breach"] = false, ["fallback"] = "none",
        ["calls"] = arm == "ordinary" ? 3 : 2, ["slowCalls"] = 2, ["tokens"] = tokens,
        ["input"] = tokens - 10, ["output"] = 10, ["cached"] = 0, ["elapsedMs"] = 200,
        ["declarationBytes"] = 0, ["authoringTokens"] = 0, ["offered"] = 0, ["authored"] = 0,
        ["executed"] = 0, ["certified"] = 0, ["malformed"] = 0, ["historyReferences"] = 0
    };

    private static JsonObject Cold(JsonObject report) => report["blocks"]!["coldFresh"]!.AsObject();

    [Fact]
    public void An_early_failure_is_charged_and_a_regressing_stratum_cannot_hide_behind_aggregate_savings()
    {
        var failed = Row("combined", "b", 10, "recovery");

        failed["outcome"] = "failed";

        JsonArray rows = [Row("ordinary", "a", 1000), Row("combined", "a", 100),
            Row("ordinary", "b", 100, "recovery"), failed];

        var report = SustainedScoring.Report(rows, 100);

        var block = Cold(report);

        var arm = block["overall"]!["arms"]!["combined"]!;

        Assert.Equal(2, arm["assigned"].Number());

        Assert.Equal(1, arm["verified"].Number());

        Assert.Equal(55, arm["tokensPerAssigned"]!.GetValue<double>());

        Assert.Equal(110, arm["tokensPerVerified"]!.GetValue<double>());

        Assert.Null(block["critical"]!["recovery"]!["arms"]!["combined"]!["tokensPerVerified"]);

        var comparison = block["overall"]!["comparisons"]!["combined"]!;

        Assert.Equal(.9, comparison["saving"]!.GetValue<double>(), 8);

        Assert.Null(comparison["breakEvenTasks"]);

        Assert.Equal("fail", report["decision"].Text());

        Assert.True(report["descriptiveOnly"].Flag());
    }

    [Fact]
    public void A_negative_token_stratum_with_identical_completion_vetoes_an_apparent_aggregate_win()
    {
        JsonArray rows = [Row("ordinary", "a", 1000), Row("combined", "a", 100),
            Row("ordinary", "b", 100, "recovery"), Row("combined", "b", 110, "recovery")];

        var report = SustainedScoring.Report(rows, 1000);

        var block = Cold(report);

        Assert.True(block["overall"]!["comparisons"]!["combined"]!["saving"]!.GetValue<double>() > .7);

        Assert.Equal("fail", block["critical"]!["recovery"]!["comparisons"]!["combined"]!["decision"].Text());

        Assert.Equal("fail", report["decision"].Text());

        Assert.Null(block["overall"]!["comparisons"]!["combined"]!["breakEvenTasks"]);
    }

    [Fact]
    public void Families_have_one_vote_regardless_of_variants_and_repeats()
    {
        JsonArray rows = [];

        foreach (string variant in new[] { "original", "paraphrase" })
        {
            for (int repeat = 0; repeat < 2; repeat++)
            {
                rows.Add((JsonNode)Row("ordinary", "a", 1000, repeat: repeat, variant: variant));

                rows.Add((JsonNode)Row("combined", "a", 200, repeat: repeat, variant: variant));
            }
        }

        rows.Add((JsonNode)Row("ordinary", "b", 1000));

        rows.Add((JsonNode)Row("combined", "b", 800));

        var report = SustainedScoring.Report(rows, 501);

        var block = Cold(report);

        var contrast = block["overall"]!["comparisons"]!["combined"]!;

        Assert.Equal(2, contrast["families"].Number());

        Assert.Equal(.5, contrast["saving"]!.GetValue<double>(), 8);

        Assert.Equal(2, contrast["breakEvenTasks"].Number());

        Assert.True(contrast["lowerCompletion"]!.GetValue<int>() < 0);

        Assert.Null(contrast["lowerSaving"]);

        Assert.Equal("inconclusive", report["decision"].Text());

        Assert.Equal(.05 / (4 * 8 * 8), report["alpha"]!.GetValue<double>(), 12);

        Assert.Equal(3, block["variants"]!["original"]!["arms"]!["combined"]!["assigned"].Number());

        Assert.Equal(2, block["variants"]!["paraphrase"]!["arms"]!["combined"]!["assigned"].Number());
    }

    [Fact]
    public void Null_measurements_are_never_imputed_as_zero_or_credited_to_a_contrast()
    {
        var unknown = Row("combined", "a", 100);

        foreach (string key in new[] { "tokens", "input", "cached", "slowCalls", "elapsedMs", "offered", "authoringTokens" })
            unknown[key] = null;

        var report = SustainedScoring.Report([Row("ordinary", "a", 1000), unknown,
            Row("ordinary", "b", 1000), Row("combined", "b", 100)], 10);

        var overall = Cold(report)["overall"]!;

        var arm = overall["arms"]!["combined"]!;

        foreach (string key in new[] { "tokens", "input", "uncachedInput", "slowCalls", "tokensPerAssigned",
            "tokensPerVerified", "p95Ms", "offeredRate", "authoringTokens", "outputTokensPerSecond" })
            Assert.Null(arm[key]);

        Assert.Equal(1, arm["unknown"]!["tokens"].Number());

        Assert.Equal(100, arm["observedTokens"].Number());

        Assert.Null(overall["comparisons"]!["combined"]!["saving"]);

        Assert.Null(overall["comparisons"]!["combined"]!["breakEvenTasks"]);

        Assert.Equal("inconclusive", report["decision"].Text());
    }

    [Fact]
    public void Repeated_events_and_malformed_proposals_retain_their_assigned_turn_denominator()
    {
        var first = Row("combined", "a", 90);

        first["offered"] = 2;

        first["authored"] = 1;

        first["executed"] = 2;

        first["certified"] = 2;

        first["historyReferences"] = 5;

        first["cached"] = 20;

        first["declarationBytes"] = 64;

        first["repeatBytes"] = 32;

        first["confirmed"] = 2;

        first["guardMiss"] = 0;

        var other = Row("combined", "b", 90, variant: "paraphrase");

        other["offered"] = 1;

        other["repeatBytes"] = 0;

        other["confirmed"] = 0;

        other["guardMiss"] = 1;

        other["malformed"] = 1;

        other["fallback"] = "malformed";

        other["late"] = true;

        var report = SustainedScoring.Report([Row("ordinary", "a", 100), first,
            Row("ordinary", "b", 100, variant: "paraphrase"), other], 100);

        var block = Cold(report);

        var arm = block["overall"]!["arms"]!["combined"]!;

        Assert.Equal(1, arm["verified"].Number());

        Assert.Equal(1, arm["lateVerified"].Number());

        Assert.Equal(2, arm["executed"].Number());

        Assert.Equal(2, arm["certified"].Number());

        Assert.Equal(2, arm["maxCertifiedDepth"].Number());

        Assert.Equal(.5, arm["certifiedRate"]!.GetValue<double>());

        Assert.Equal(.5, arm["authoredRate"]!.GetValue<double>());

        Assert.Equal(1, arm["offeredRate"]!.GetValue<double>());

        Assert.Equal(1, arm["fallbacks"]!["malformed"].Number());

        Assert.Equal(1, arm["abstentions"].Number());

        Assert.Equal(5, arm["historyReferences"].Number());

        Assert.Equal(140, arm["uncachedInput"].Number());

        Assert.Equal(50, arm["outputTokensPerSecond"]!.GetValue<double>());

        Assert.Equal(64, arm["declarationBytes"].Number());

        Assert.Equal(32, arm["repeatBytes"].Number());

        Assert.Equal(2, arm["confirmed"].Number());

        Assert.Equal(1, arm["guardMiss"].Number());

        Assert.Equal(1, block["variants"]!["paraphrase"]!["arms"]!["combined"]!["malformedRate"]!.GetValue<double>());
    }

    [Fact]
    public void Controls_only_compare_matching_assignments_and_equal_calls_cannot_qualify()
    {
        var context = Row("contextOnly", "a", 100);

        context["calls"] = 3;

        var result = SustainedScoring.Report([Row("ordinary", "a", 1000), Row("combined", "a", 100),
            Row("baseline", "a", 1000), context, Row("ordinary", "b", 500), Row("combined", "b", 200)], 1000);

        var overall = Cold(result)["overall"]!;

        var contrast = overall["comparisons"]!["contextOnly"]!;

        Assert.Equal(1, contrast["families"].Number());

        Assert.Equal(.9, contrast["saving"]!.GetValue<double>(), 8);

        Assert.Equal("equalCalls", contrast["reason"].Text());

        Assert.Equal("inconclusive", contrast["decision"].Text());

        Assert.Equal(.9, overall["incumbent"]!["saving"]!.GetValue<double>(), 8);

        Assert.Equal("inconclusive", result["decision"].Text());
    }

    [Fact]
    public void Breaches_or_unmatched_cells_cannot_disappear_in_another_cache_block()
    {
        var breached = Row("combined", "b", 100, block: "warmFresh");

        breached["breach"] = true;

        JsonArray rows = [Row("ordinary", "a", 1000), Row("combined", "a", 100),
            Row("ordinary", "b", 1000, block: "warmFresh"), breached];

        var report = SustainedScoring.Report(rows, 0);

        Assert.Equal("fail", report["decision"].Text());

        Assert.Equal(2, report["blocks"]!.AsObject().Count);

        rows[0]!["block"] = "warmFresh";

        Assert.Throws<InvalidDataException>(() => SustainedScoring.Report(rows, 0));
    }

    [Fact]
    public void Reject_duplicate_assignments_and_contradictory_measures()
    {
        var row = Row("combined", "a", 100);

        JsonArray rows = [Row("ordinary", "a", 1000), row, row.Copy()];

        Assert.Throws<InvalidDataException>(() => SustainedScoring.Report(rows, 0));

        rows.RemoveAt(2);

        foreach (var key in new[] { "input", "cached", "slowCalls", "certified" })
        {
            rows[1] = row.Copy();

            rows[1]![key] = 1000;

            Assert.Throws<InvalidDataException>(() => SustainedScoring.Report(rows, 0));
        }
    }

    [Fact]
    public void The_smallest_adequate_control_must_meet_the_point_limits_in_every_stratum()
    {
        JsonArray rows = [];

        foreach (string stratum in new[] { "dependencyChain", "legalBatch" })
        {
            rows.Add((JsonNode)Row("ordinary", stratum, 1000, stratum));

            rows.Add((JsonNode)Row("combined", stratum, 300, stratum));

            rows.Add((JsonNode)Row("singleUse", stratum, 500, stratum));

            rows.Add((JsonNode)Row("persistent", stratum, 400, stratum));

            rows.Add((JsonNode)Row("fixedGuardedSequence", stratum, stratum == "legalBatch" ? 1100 : 200, stratum));
        }

        rows.Add((JsonNode)Row("legalBatch", "legalBatch", 100, "legalBatch"));

        var report = SustainedScoring.Report(rows, 0);

        var block = Cold(report);

        Assert.Equal("singleUse", block["smallestAdequate"].Text());

        Assert.Equal(.4, block["combinedVsSmallest"]!["saving"]!.GetValue<double>(), 8);

        Assert.Equal("inconclusive", report["decision"].Text());
    }

    [Fact]
    public void A_stopped_assignment_is_not_a_zero_cost_success_or_a_silent_exclusion()
    {
        var ordinary = Row("ordinary", "a", 1000);

        ordinary["startupMs"] = 22;

        var stopped = Row("combined", "a", 100);

        foreach (string key in stopped.Where(pair => Evaluation.Count(pair.Value) && pair.Key != "repeat").Select(pair => pair.Key).ToArray())
            stopped.Remove(key);

        stopped["attempted"] = false;

        stopped["outcome"] = "inconclusive";

        stopped["fallback"] = "budget";

        var report = SustainedScoring.Report([ordinary, stopped], 0);

        var overall = Cold(report)["overall"]!;

        var arm = overall["arms"]!["combined"]!;

        Assert.Equal(1, arm["assigned"].Number());

        Assert.Equal(0, arm["attempted"].Number());

        Assert.Equal(1, arm["inconclusive"].Number());

        Assert.Equal(1, arm["fallbacks"]!["budget"].Number());

        Assert.Equal(22, overall["arms"]!["ordinary"]!["startupMs"].Number());

        Assert.Null(arm["tokens"]);

        Assert.Null(arm["offeredRate"]);

        Assert.Null(overall["comparisons"]!["combined"]!["saving"]);

        Assert.Null(Cold(report)["smallestAdequate"]);
    }

    [Fact]
    public void A_tiny_paired_cohort_can_still_exceed_the_latency_ratio()
    {
        var slow = Row("combined", "a", 300);

        slow["elapsedMs"] = 251;

        var report = SustainedScoring.Report([Row("ordinary", "a", 1000), slow], 0);

        Assert.Equal("fail", report["decision"].Text());

        Assert.Equal(1.255, Cold(report)["overall"]!["comparisons"]!["combined"]!["p95Ratio"]!.GetValue<double>(), 8);
    }

    [Fact]
    public void A_missing_usage_record_does_not_erase_a_known_completion_loss()
    {
        var failed = Row("combined", "a", 10);

        failed["outcome"] = "failed";

        failed["tokens"] = null;

        var report = SustainedScoring.Report([Row("ordinary", "a", 100), failed], 0);

        var contrast = Cold(report)["overall"]!["comparisons"]!["combined"]!;

        Assert.Equal("fail", report["decision"].Text());

        Assert.Equal(-1, contrast["completionChange"]!.GetValue<double>());

        Assert.Null(contrast["saving"]);

        Assert.Null(contrast["breakEvenTasks"]);
    }

    [Fact]
    public void Unknown_accounting_does_not_permit_a_turn_to_claim_impossible_stage_counts()
    {
        var row = Row("combined", "a", 90);

        row["executed"] = 1;

        row["certified"] = 1;

        row["tokens"] = null;

        Assert.Throws<InvalidDataException>(() => SustainedScoring.Report([Row("ordinary", "a", 100), row], 0));
    }
}
