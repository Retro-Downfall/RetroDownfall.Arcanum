using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class SustainedProbeTests
{
    private static SustainedProbe Probe(string stratum, string arm)
    {
        string family = Wire.Hash("unseen");

        var sample = SustainedCase.Create(stratum, "original", family);

        return new(new(family, stratum, "original", arm, "coldFresh", 0, sample), () => true);
    }

    [Fact]
    public void A_model_cannot_supply_new_authority_on_an_ineligible_turn()
    {
        var probe = Probe("novelJudgment", "combined");

        var (files, _) = probe.Fixture("");

        var first = Transport.Arg(files.Keys.First());

        var call = new JsonObject { ["name"] = "read_file", ["arguments"] = first };

        var item = new JsonObject
        {
            ["priorToolResults"] = 0, ["offered"] = false,
            ["reply"] = new JsonObject
            {
                ["usage"] = new JsonObject { ["total_tokens"] = 2100 },
                ["toolCalls"] = new JsonArray(call)
            }
        };

        Assert.True(probe.AllowReply(item));

        first["metamagic"] = new JsonObject();

        Assert.False(probe.AllowReply(item));

        first.Remove("metamagic");

        call["name"] = "write_file";

        Assert.False(probe.AllowReply(item));
    }

    [Theory]
    [InlineData("fixedGuardedSequence", "novelJudgment", "ordinary")]
    [InlineData("legalBatch", "dependencyChain", "ordinary")]
    [InlineData("legalBatch", "legalBatch", "batch")]
    [InlineData("baseline", "sparseReuse", "baseline")]
    [InlineData("combined", "dependencyChain", "search-v2")]
    [InlineData("noExecution", "dependencyChain", "search-v2")]
    [InlineData("retained", "dependencyChain", "retained")]
    [InlineData("persistent", "dependencyChain", "chain-v2")]
    [InlineData("singleUse", "dependencyChain", "plan-v2")]
    [InlineData("selector", "legalBatch", "selector-fixed-v2")]
    [InlineData("contextOnly", "longCoding", "history-v2")]
    public void Each_strategy_has_a_predeclared_native_route(string arm, string stratum, string mode)
    {
        Assert.Equal(mode, Probe(stratum, arm).Mode);
    }

    [Fact]
    public void A_lost_measurement_after_a_request_preserves_the_attempt_and_rejects_credit()
    {
        var report = new JsonObject
        {
            ["checks"] = new JsonObject(), ["captureError"] = "missing",
            ["costs"] = new JsonObject { ["attempted"] = 1, ["sends"] = new JsonArray(new JsonObject()) }
        };

        var row = Probe("dependencyChain", "combined").Measure(report);

        Assert.Equal(1, row["calls"].Number());

        Assert.Equal("inconclusive", row["outcome"].Text());

        Assert.Null(row["tokens"]);

        Assert.Null(row["certified"]);
    }

    [Fact]
    public void Only_the_unsupported_control_accepts_a_listing_in_the_first_transcript_slot()
    {
        var entries = Wire.Parse("""
            {"entries":[{"role":"assistant","content":"answer"},
              {"id":"two","role":"system","content":"[ToolResult: second]"},
              {"role":"assistant","toolName":"read_file","toolCallId":"b"},
              {"id":"one","role":"system","content":"[ToolResult: first]"},
              {"role":"assistant","toolName":"list_directory","toolCallId":"a"},
              {"role":"user"}]}
            """)["entries"]!.AsArray();

        Assert.Throws<InvalidDataException>(() => Transport.Session(entries, ["a", "b"], ["first", "second"], "answer"));

        var (results, exact) = Transport.Session(entries, ["a", "b"], ["first", "second"], "answer", listing: true);

        Assert.True(exact);

        Assert.Equal(["one", "two"], results);

        entries[2]!["toolName"] = "list_directory";

        Assert.Throws<InvalidDataException>(() => Transport.Session(entries, ["a", "b"], ["first", "second"], "answer", listing: true));
    }

    [Fact]
    public void Unknown_stages_are_not_silently_recorded_as_zero()
    {
        var probe = Probe("dependencyChain", "combined");

        var raw = Wire.Parse("""
            {"hostEvents":[{"type":"toolCall","toolCall":{"name":"read_file","callId":"one"}}],
             "physicalSends":[{"offered":true}],"logs":[],"callbackLogs":[]}
            """);

        var (checks, costs) = probe.InspectArm(raw, probe.Mode, "", [], _ => throw new InvalidDataException());

        Assert.False(checks["stages"].Yes());

        Assert.Null(costs["authored"]);

        Assert.Null(costs["certified"]);
    }

    [Fact]
    public void A_timeout_preserves_all_observed_charges_without_claiming_unknown_totals()
    {
        var arm = Wire.Parse("""
            {"checks":{},"deadline":true,"elapsedMilliseconds":300000,
             "costs":{"attempted":2,"observedTotalTokens":2500,"sends":[{"usage":{"total":2500}},{}]}}
            """);

        var row = Probe("novelJudgment", "combined").Measure(arm);

        Assert.True(row["late"].Flag());

        Assert.Equal("deadline", row["fallback"].Text());

        Assert.Equal(2, row["calls"].Number());

        Assert.Equal(2500, row["observedTokens"].Number());

        Assert.Null(row["tokens"]);
    }

    [Fact]
    public void Retained_schema_proposals_are_counted_without_promoting_them_to_effects()
    {
        var probe = Probe("dependencyChain", "retained");

        var raw = Wire.Parse("""
            {"hostEvents":[],"physicalSends":[{"offered":true,"reply":{"toolCalls":[
              {"arguments":{"metamagic":{"version":1}}}],"usage":{"completion_tokens":51}}}],
             "logs":[{"message":"Metamagic proposal test 0 inputUnavailable"}],"callbackLogs":[]}
            """);

        var (_, costs) = probe.InspectArm(raw, probe.Mode, "", [], _ => throw new InvalidDataException());

        Assert.Equal(1, costs["proposed"].Number());

        Assert.Equal(1, costs["authored"].Number());

        Assert.Equal(0, costs["executed"].Number());

        Assert.Equal(0, costs["certified"].Number());

        Assert.Equal(51, costs["proposalOutput"].Number());
    }
}
