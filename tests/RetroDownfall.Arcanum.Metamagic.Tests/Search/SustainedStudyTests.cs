using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class SustainedStudyTests
{
    [Fact]
    public void Search_and_final_reservations_cannot_enter_the_live_pilot()
    {
        var study = SustainedStudy.Create(Wire.Hash("seed"), Wire.Hash("environment"));

        var plan = study.Plan;

        Assert.Equal("e4bebe1334b503dcca101a02e070f315f110f0ce4d16dd2ed11b867cd5c3ef73", plan["policy"].Text());

        Assert.False(plan["meetsFamilyFloor"].Flag());

        Assert.Equal(7, plan["counts"]!["pilot"]!["families"].Number());

        Assert.Equal(14, plan["counts"]!["pilot"]!["tasks"].Number());

        Assert.Equal(8, study.Cells.Select(c => c.Family).Distinct().Count());

        foreach (var group in study.Cells.GroupBy(c => (c.Family, c.Block, c.Variant)))
        {
            var first = group.Where(c => c.Repeat == 0).Select(c => c.Arm).ToArray();

            Assert.Equal(11, first.Distinct().Count());

            Assert.Equal(first.Reverse(), group.Where(c => c.Repeat == 1).Select(c => c.Arm));
        }

        string pin = MeasurementProtocol.Digest(plan);

        Assert.Throws<InvalidDataException>(() => SustainedStudy.Create(Wire.Hash("other"), Wire.Hash("environment")).Verify(pin));

        Assert.Throws<InvalidDataException>(() => SustainedStudy.Create(Wire.Hash("seed"), Wire.Hash("other")).Verify(pin));

        study.Verify(pin);

        Assert.Throws<InvalidDataException>(() => study.CheckRoster([]));
    }

    [Fact]
    public void Never_start_a_partial_block_or_replace_an_unknown_cost_with_zero()
    {
        var study = SustainedStudy.Create(Wire.Hash("seed"), Wire.Hash("environment"));

        int runs = 0;

        JsonObject Unavailable(SustainedStudy.Cell cell)
        {
            runs++;

            return new() { ["outcome"] = "inconclusive", ["calls"] = 1, ["tokens"] = null };
        }

        var shortBudget = study.Observe(Unavailable, 32768);

        Assert.Equal(0, runs);

        Assert.Equal(study.Cells.Length, shortBudget.Count);

        var missing = study.Observe(Unavailable, long.MaxValue);

        Assert.Equal(1, runs);

        Assert.Equal(study.Cells.Length, missing.Count);

        Assert.All(missing, row => Assert.Null(row!["tokens"]));

        study.CheckRoster(missing);

        missing[0]!["arm"] = "forged";

        Assert.Throws<InvalidDataException>(() => study.CheckRoster(missing));
    }

    [Fact]
    public async Task Consent_and_offline_replay_are_mutually_exclusive()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Program.RunAsync("sustain", new("--live","--self-test"), default));

        await Assert.ThrowsAsync<InvalidDataException>(() => Program.RunAsync("sustain", new(), default));

        var (result, success) = await Program.RunAsync("sustain", new("--self-test"), default);

        Assert.True(success);

        Assert.Equal("noSelection", result["outcome"].Text());

        Assert.False(result["eligible"].Flag());
    }
}
