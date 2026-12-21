using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Transport;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class RoutedBatchTests
{
    private static readonly string Family = Wire.Hash("routed");

    private static readonly SustainedCase Sample = SustainedCase.Create("legalBatch", "original", Family);

    private static SustainedProbe Probe(string arm) =>
        new(new(Family, "legalBatch", "original", arm, "routedCold", 0, Sample), () => true);

    private static JsonObject Send(int prior, params int[] paths)
    {
        var calls = new JsonArray();

        foreach (int path in paths)
            calls.Add((JsonNode)new JsonObject
            {
                ["id"] = $"actor-{path}", ["name"] = "read_file", ["arguments"] = Arg(Sample.Paths[path]),
            });

        return new()
        {
            ["priorToolResults"] = prior, ["offered"] = false,
            ["reply"] = new JsonObject { ["usage"] = new JsonObject { ["total_tokens"] = 12 }, ["toolCalls"] = calls },
        };
    }

    [Fact]
    public void Only_independent_controls_and_routed_policy_admit_an_unordered_batch()
    {
        var batch = Send(0, 2, 0, 1);

        Assert.False(Probe("ordinary").AllowReply(batch));

        Assert.True(Probe("legalBatch").AllowReply(batch));

        var candidate = Probe("combined");

        Assert.Equal("reads", candidate.Manifest!["scope"].Text());

        Assert.True(candidate.AllowReply(batch));
    }

    [Theory]
    [InlineData("id")]
    [InlineData("duplicateId")]
    [InlineData("name")]
    [InlineData("range")]
    [InlineData("unknown")]
    [InlineData("control")]
    [InlineData("hostId")]
    public void Invalid_final_call_refuses_the_whole_reply_before_disclosure(string drift)
    {
        var send = Send(0, 0, 1, 2);

        var last = send["reply"]!["toolCalls"]![2]!;

        switch (drift)
        {
            case "id": last["id"] = ""; break;
            case "duplicateId": last["id"] = "actor-0"; break;
            case "hostId": last["id"] = "metamagic_host"; break;
            case "name": last["name"] = "write_file"; break;
            case "range": last["arguments"]!["endLine"] = 2; break;
            case "unknown": last["arguments"]!["extra"] = "x"; break;
            case "control": last["arguments"]!["metamagic"] = new JsonObject(); break;
        }

        Assert.False(Probe("legalBatch").AllowReply(send));
    }

    [Fact]
    public void No_duplicate_id_or_path_across_replies_and_no_partial_commit_of_bad_sets()
    {
        var probe = Probe("legalBatch");

        Assert.True(probe.AllowReply(Send(0, 2)));

        Assert.False(probe.AllowReply(Send(1, 0, 2)));

        var duplicate = Send(1, 1);

        duplicate["reply"]!["toolCalls"]![0]!["id"] = "actor-2";

        Assert.False(probe.AllowReply(duplicate));

        Assert.True(probe.AllowReply(Send(1, 0)));

        Assert.True(probe.AllowReply(Send(2, 1)));

        Assert.True(probe.AllowReply(Send(3)));
    }

    [Fact]
    public void Matched_block_keeps_both_fixed_wordings_and_reserves_both_orders()
    {
        var seed = Wire.Hash("diagnostic");

        var environment = Wire.Hash("environment");

        var original = SustainedStudy.Create(seed, environment);

        var study = SustainedStudy.Create(seed, environment, routed: true);

        Assert.Equal(396, original.Cells.Length);

        Assert.Equal(12, study.Cells.Length);

        Assert.Throws<InvalidDataException>(() => study.Verify(MeasurementProtocol.Digest(original.Plan)));

        study.Verify(MeasurementProtocol.Digest(study.Plan));

        foreach (string variant in new[] { "original", "paraphrase" })
        {
            var cells = study.Cells.Where(c => c.Variant == variant).ToArray();

            Assert.Equal(["ordinary", "legalBatch", "combined", "combined", "legalBatch", "ordinary"], cells.Select(c => c.Arm));

            Assert.All(cells, c =>
            {
                Assert.Equal("routedCold", c.Block);

                Assert.Equal("legalBatch", c.Stratum);

                Assert.Equal(SustainedCase.Create("legalBatch", variant, c.Family).Prompt, c.Fixture.Prompt);

                Assert.True(new SustainedProbe(c, () => true).Parallel);
            });
        }

        var rows = study.Observe(_ => new() { ["calls"] = 1, ["tokens"] = 1 }, 6 * SustainedStudy.TokenLimit);

        Assert.Equal(6, rows.Count(row => row!["attempted"].Yes()));
    }

    [Theory]
    [InlineData("combined", true, 0)]
    [InlineData("combined", false, 1)]
    [InlineData("legalBatch", false, 1)]
    [InlineData("ordinary", true, 0)]
    public void Batch_requires_matching_physical_sends_tool_effects_and_no_callbacks(string arm, bool serial, int batched)
    {
        var probe = Probe(arm);

        var turn = ProbeTurn.Batch(probe, serial, Sample.Answer);

        var (checks, costs) = turn.Inspect();

        Assert.True(checks.All(c => c.Value.Yes()), checks.ToString());

        Assert.Equal(batched, costs["nativeBatches"].Number());

        Assert.Equal(0, costs["certified"].Number());

        Assert.Equal(0, costs["offered"].Number());

        Assert.Equal(arm == "combined" ? 1 : 0, costs["parallelRequests"].Number());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("history")]
    [InlineData("identity")]
    [InlineData("target")]
    [InlineData("callback")]
    public void Unbound_batch_evidence_never_earns_credit(string change)
    {
        var turn = ProbeTurn.Batch(Probe("combined"), false, Sample.Answer);

        if (change == "missing") turn.Sends[0]!["parallel"] = false;

        if (change == "duplicate") turn.Sends[^1]!["parallel"] = true;

        if (change == "history") turn.Sends[^1]!["priorToolResults"] = 2;

        if (change == "identity") turn.Sends[0]!["reply"]!["toolCalls"]![1]!["id"] = "actor-0";

        if (change == "target") turn.Sends[0]!["reply"]!["toolCalls"]![0]!["arguments"] = Arg("docs/excess.cs");

        if (change == "callback") turn.Raw["callbackLogs"]!.AsArray().Add((JsonNode)new JsonObject { ["message"] = "Metamagic callback fake register false" });

        var (checks, costs) = turn.Inspect();

        Assert.False(checks.All(c => c.Value.Yes()));

        Assert.False(costs["nativeBatches"].Positive());
    }

    [Fact]
    public async Task Routed_live_consent_cannot_modify_offline_work()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Program.RunAsync("sustain", new("--routed"), default));

        await Assert.ThrowsAsync<InvalidDataException>(() => Program.RunAsync("sustain", new("--routed", "--self-test"), default));

        await Assert.ThrowsAsync<InvalidDataException>(() => Program.RunAsync("sustain", new("--routed", "--inspect"), default));
    }

    [Fact]
    public void Controls_must_have_no_routed_stage_or_fallback_events()
    {
        var turn = ProbeTurn.Batch(Probe("legalBatch"), false, Sample.Answer);

        turn.Raw["logs"]!.AsArray().Add((JsonNode)new JsonObject { ["message"] = "Metamagic applicability foreign applied 1" });

        var (checks, costs) = turn.Inspect();

        Assert.False(checks["stages"].Yes());

        Assert.False(costs["nativeBatches"].Positive());
    }

    [Fact]
    public void A_refused_serial_control_is_charged_without_a_batch_and_is_distinct_from_unobserved_execution()
    {
        var probe = Probe("ordinary");

        var turn = ProbeTurn.Batch(probe, false, Sample.Answer);

        Assert.False(probe.AllowReply(turn.Sends[0]!.AsObject()));

        turn.Sends.RemoveAt(1);

        turn.Sends[0]!["refused"] = true;

        turn.Events.Clear();

        var measured = Measure(probe, turn);

        Assert.Equal("failed", measured["outcome"].Text());

        Assert.Equal("serialOnly", measured["fallback"].Text());

        Assert.Equal(0, measured["nativeBatches"].Number());

        Assert.Equal(12, measured["tokens"].Number());

        turn.Sends.Clear();

        Assert.Null(Measure(probe, turn)["nativeBatches"]);
    }

    private static JsonObject Measure(SustainedProbe probe, ProbeTurn turn)
    {
        var (checks, costs) = turn.Inspect();

        foreach (string flag in new[] { "nativeAot", "fixtureUnchanged", "apphostUnchanged", "modelDigestUnchanged" })
            checks[flag] = true;

        return probe.Measure(new()
        {
            ["checks"] = checks, ["costs"] = costs, ["turnElapsedMilliseconds"] = 50, ["elapsedMilliseconds"] = 99,
        });
    }

    [Fact]
    public void Replay_keeps_the_paired_diagnostic_distinct_from_the_original_pilot()
    {
        var study = SustainedStudy.Create(Wire.Hash("paired"), Wire.Hash("environment"), routed: true);

        var rows = study.Observe(cell =>
        {
            var probe = new SustainedProbe(cell, () => true);

            return Measure(probe, ProbeTurn.Batch(probe, cell.Arm == "ordinary", cell.Fixture.Answer));
        }, long.MaxValue);

        var report = new JsonObject
        {
            ["plan"] = study.Plan, ["planDigest"] = MeasurementProtocol.Digest(study.Plan), ["rows"] = rows,
            ["scoreDigest"] = Wire.Digest(SustainedScoring.Report(rows, 0)),
            ["environment"] = new JsonObject { ["study"] = "routedCold", ["revision"] = Manifest.Revision(SustainedStudy.RoutedManifest()) },
        };

        JsonObject Replay()
        {
            string pin = Wire.Digest(report);

            return SustainedCommand.Replay(new() { ["report"] = report.Copy(), ["reportDigest"] = pin }, pin);
        }

        var result = Replay();

        Assert.Equal("routedPilot", result["mode"].Text());

        Assert.Equal("noSelection", result["outcome"].Text());

        Assert.False(result["eligible"].Flag());

        Assert.Equal("complete", result["disposition"].Text());

        var arms = result["score"]!["blocks"]!["routedCold"]!["overall"]!["arms"]!;

        Assert.Equal(4, arms["combined"]!["nativeBatches"].Number());

        Assert.Equal(4, arms["combined"]!["parallelRequests"].Number());

        Assert.Equal(0, arms["ordinary"]!["nativeBatches"].Number());

        Assert.Equal(0, arms["legalBatch"]!["parallelRequests"].Number());

        report["environment"]!.AsObject().Remove("study");

        Assert.Throws<InvalidDataException>(() => Replay());
    }
}
