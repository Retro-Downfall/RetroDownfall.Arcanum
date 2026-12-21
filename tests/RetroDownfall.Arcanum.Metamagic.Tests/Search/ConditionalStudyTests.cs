using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class ConditionalStudyTests
{
    private static readonly string Seed = Wire.Hash("conditional");

    private static readonly string Environment = Wire.Hash("qualification");

    [Fact]
    public void Recovery_policy_uses_a_distinct_revision_and_preserves_the_literal_control()
    {
        JsonObject original = [];

        SustainedStudy.BindConditional(original, "literal");

        JsonObject current = [];

        SustainedStudy.BindConditional(current);

        Assert.Equal("paired", current["prompt"]!.ToString());

        JsonObject previous = [];

        SustainedStudy.BindConditional(previous, "recovery");

        Assert.NotEqual(previous["revisions"]!["combined"]!.ToString(), current["revisions"]!["combined"]!.ToString());

        Assert.True(JsonNode.DeepEquals(current["revisions"]!["baseline"], original["revisions"]!["baseline"]));

        foreach (string arm in new[] { "combined", "noExecution" })
            Assert.NotEqual(original["revisions"]![arm]!.ToString(), current["revisions"]![arm]!.ToString());
    }

    [Fact]
    public void Freeze_both_orders_and_wordings_and_separate_negative_controls()
    {
        var original = SustainedStudy.Create(Seed, Environment);

        var routed = SustainedStudy.Create(Seed, Environment, routed: true);

        var study = SustainedStudy.Create(Seed, Environment, conditional: true);

        Assert.Equal(396, original.Cells.Length);

        Assert.Equal(12, routed.Cells.Length);

        Assert.Equal(80, study.Cells.Length);

        Assert.Throws<InvalidDataException>(() => study.Verify(MeasurementProtocol.Digest(original.Plan)));

        Assert.Throws<InvalidDataException>(() => study.Verify(MeasurementProtocol.Digest(routed.Plan)));

        Assert.Throws<InvalidDataException>(() => SustainedStudy.Create(Seed, Environment, routed: true, conditional: true));

        study.Verify(MeasurementProtocol.Digest(study.Plan));

        foreach (string stratum in new[] { "dependencyChain", "contextHeavy", "novelJudgment", "recovery", "unsupported" })
        {
            var family = study.Cells.Where(c => c.Stratum == stratum).ToArray();

            Assert.Single(family.Select(c => c.Family).Distinct());

            foreach (string variant in new[] { "original", "paraphrase" })
            {
                var cells = family.Where(c => c.Variant == variant).ToArray();

                Assert.Equal(["ordinary", "baseline", "noExecution", "combined", "combined", "noExecution", "baseline", "ordinary"],
                    cells.Select(c => c.Arm));

                Assert.Equal([0, 0, 0, 0, 1, 1, 1, 1], cells.Select(c => c.Repeat));

                Assert.All(cells, c =>
                {
                    Assert.Equal(stratum == "unsupported" ? "conditionalNegative" : "conditionalCold", c.Block);

                    Assert.Equal(SustainedCase.Create(stratum, variant, c.Family).Prompt, c.Fixture.Prompt);

                    var probe = new SustainedProbe(c, () => true);

                    Assert.False(probe.Preload || probe.Parallel);

                    Assert.Equal(c.Arm != "ordinary" && stratum is "dependencyChain" or "contextHeavy" or "recovery", probe.ExpectedOffer);
                });
            }
        }

        var rows = study.Observe(_ => new() { ["calls"] = 1, ["tokens"] = 1 }, 8 * SustainedStudy.TokenLimit);

        Assert.Equal(8, rows.Count(row => row!["attempted"].Yes()));
    }

    [Fact]
    public void Replay_pins_the_prompt_scope_all_three_graphs_and_complete_negative_block()
    {
        var frozen = new JsonObject();

        SustainedStudy.BindConditional(frozen);

        var study = SustainedStudy.Create(Seed, Wire.Digest(frozen), conditional: true);

        var rows = study.Observe(cell => new()
        {
            ["outcome"] = "verified", ["calls"] = 3, ["tokens"] = 120, ["elapsedMs"] = 10,
            ["breach"] = false, ["late"] = false, ["fallback"] = "disabled",
            ["proposed"] = cell.Arm == "combined" ? 1 : 0,
        }, long.MaxValue);

        var report = new JsonObject
        {
            ["plan"] = study.Plan, ["planDigest"] = MeasurementProtocol.Digest(study.Plan), ["rows"] = rows,
            ["scoreDigest"] = Wire.Digest(SustainedScoring.Report(rows, 0)), ["environment"] = frozen,
        };

        JsonObject Replay()
        {
            string pin = Wire.Digest(report);

            return SustainedCommand.Replay(new() { ["report"] = report.Copy(), ["reportDigest"] = pin }, pin);
        }

        var result = Replay();

        Assert.Equal("conditionalPilot", result["mode"].Text());

        Assert.Equal("noSelection", result["outcome"].Text());

        Assert.False(result["eligible"].Flag());

        Assert.Equal("complete", result["disposition"].Text());

        var blocks = result["score"]!["blocks"]!;

        Assert.Equal(16, blocks["conditionalCold"]!["overall"]!["arms"]!["combined"]!["proposed"].Number());

        Assert.Equal(4, blocks["conditionalNegative"]!["overall"]!["arms"]!["combined"]!["assigned"].Number());

        foreach (string arm in new[] { "baseline", "noExecution", "combined" })
        {
            string revision = frozen["revisions"]![arm].Text();

            frozen["revisions"]![arm] = Wire.Hash("different");

            Assert.Throws<InvalidDataException>(() => Replay());

            frozen["revisions"]![arm] = revision;
        }

        frozen["prompt"] = "precise";

        Assert.Throws<InvalidDataException>(() => Replay());

        frozen["prompt"] = SustainedStudy.ConditionalPrompt;

        while (rows.Count > 64) rows.RemoveAt(rows.Count - 1);

        report["scoreDigest"] = Wire.Digest(SustainedScoring.Report(rows, 0));

        Assert.Throws<InvalidDataException>(() => Replay());

        frozen.Remove("study");

        Assert.Throws<InvalidDataException>(() => Replay());
    }
}
