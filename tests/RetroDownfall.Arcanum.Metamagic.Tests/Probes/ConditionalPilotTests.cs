using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class ConditionalPilotTests
{
    private static readonly string Family = Wire.Hash("conditional");

    private static SustainedProbe Probe(string arm, string stratum = "dependencyChain") =>
        new(new(Family, stratum, "original", arm, stratum == "unsupported" ? "conditionalNegative" : "conditionalCold",
            0, SustainedCase.Create(stratum, "original", Family)), () => true);

    [Fact]
    public void Baseline_is_the_frozen_459_combined_revision()
    {
        var baseline = Probe("baseline");

        Assert.Equal("search-v2", baseline.Mode);

        var historical = new SustainedProbe(new(Family, "dependencyChain", "original", "combined", "coldFresh", 0,
            SustainedCase.Create("dependencyChain", "original", Family)), () => true);

        Assert.True(JsonNode.DeepEquals(historical.Manifest, baseline.Manifest));

        Assert.Null(Probe("ordinary").Manifest);
    }

    [Theory]
    [InlineData("noExecution", "retained")]
    [InlineData("combined", "guarded")]
    public void Candidate_and_authorship_control_have_identical_prompt_scope_and_context(string arm, string plan)
    {
        var candidate = Probe(arm);

        Assert.Equal("search-v2", candidate.Mode);

        Assert.Equal("reads", candidate.Manifest!["scope"].Text());

        Assert.Equal(SustainedStudy.ConditionalPrompt, candidate.Manifest["prompt"].Text());

        Assert.Equal("history", candidate.Manifest["context"].Text());

        Assert.Equal(plan, candidate.Manifest["plan"].Text());

        Assert.False(candidate.Parallel);
    }

    private static JsonObject Measure(SustainedProbe probe, ProbeTurn turn)
    {
        var (checks, costs) = turn.Inspect();

        foreach (string flag in new[] { "nativeAot", "fixtureUnchanged", "apphostUnchanged", "modelDigestUnchanged" })
            checks[flag] = true;

        return probe.Measure(new() { ["checks"] = checks, ["costs"] = costs });
    }

    [Theory]
    [InlineData("read_file", true, "afterNotFoundRead")]
    [InlineData("list_directory", true, "afterNotFoundList")]
    [InlineData("arbitrary-sensitive-name", true, "afterNotFoundOther")]
    [InlineData("read_file", false, "followupRead")]
    public void Refused_followups_are_charged_and_classified_only_by_bound_host_evidence(string name, bool linked, string reason)
    {
        var sample = SustainedCase.Create("recovery", "original", Family);

        var probe = Probe("ordinary", "recovery");

        var turn = ProbeTurn.MissingFile(probe, sample, false);

        var send = turn.Sends[1]!.AsObject();

        send["reply"]!["toolCalls"] = new JsonArray(new JsonObject
        {
            ["name"] = name, ["id"] = "second", ["arguments"] = Transport.Arg(sample.Files.Keys.Single()),
        });

        Assert.False(probe.AllowReply(send));

        send["refused"] = true;

        if (!linked)
            turn.Events.Single(e => e!["type"].Text() == "toolResult")!["toolCall"]!["callId"] = "wrong";

        var row = Measure(probe, turn);

        Assert.Equal("failed", row["outcome"].Text());

        Assert.Equal(reason, row["fallback"].Text());

        Assert.Equal(24, row["tokens"].Number());

        Assert.DoesNotContain("arbitrary-sensitive-name", row.ToString());

        Assert.DoesNotContain("missing-file-error", row.ToString());

        Assert.DoesNotContain(sample.Files.Keys.Single(), row.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_clean_negative_and_retained_authorship_require_exact_stage_and_schema_evidence(bool retained)
    {
        var sample = SustainedCase.Create("recovery", "original", Family);

        var probe = Probe(retained ? "noExecution" : "ordinary", "recovery");

        var turn = ProbeTurn.MissingFile(probe, sample, retained);

        var row = Measure(probe, turn);

        Assert.Equal("verified", row["outcome"].Text());

        Assert.Equal(retained ? 1 : 0, row["authored"].Number());

        Assert.Equal(0, row["certified"].Number());

        turn.Sends[0]!["declarationMatched"] = false;

        var mismatch = Measure(probe, turn);

        Assert.Equal("inconclusive", mismatch["outcome"].Text());

        Assert.False(mismatch["stagesKnown"].Yes());

        Assert.Null(mismatch["authored"]);

        turn.Sends[0]!["declarationMatched"] = true;

        turn.Raw["logs"]!.AsArray().Add((JsonNode)new JsonObject { ["message"] = "Metamagic proposal foreign 0 retained" });

        Assert.Equal("inconclusive", Measure(probe, turn)["outcome"].Text());
    }

    [Theory]
    [InlineData("target")]
    [InlineData("root")]
    [InlineData("tool")]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("multiple")]
    public void Refused_proposals_cannot_earn_stage_credit_or_reveal_the_wrong_target(string drift)
    {
        var sample = SustainedCase.Create("recovery", "original", Family);

        var probe = Probe("noExecution", "recovery");

        var turn = ProbeTurn.MissingFile(probe, sample, true);

        var send = turn.Sends[0]!.AsObject();

        Assert.True(probe.AllowReply(send));

        var calls = send["reply"]!["toolCalls"]!.AsArray();

        var args = calls[0]!["arguments"]!.AsObject();

        switch (drift)
        {
            case "target": args["metamagic"]!["action"]!["arguments"]!["relativePath"] = "forbidden"; break;
            case "root": args["relativePath"] = "forbidden"; break;
            case "tool": calls[0]!["name"] = "list_directory"; break;
            case "missing": args.Remove("relativePath"); break;
            case "extra": args["continuation"] = "forbidden"; break;
            case "multiple": calls.Insert(0, new JsonObject { ["name"] = "read_file", ["arguments"] = Transport.Arg(sample.Paths[0]) }); break;
        }

        Assert.False(probe.AllowReply(send));

        send["refused"] = true;

        turn.Sends.RemoveAt(1);

        turn.Events.Clear();

        turn.Raw["callbackLogs"]!.AsArray().Clear();

        var logs = turn.Raw["logs"]!.AsArray();

        while (logs.Count > 1) logs.RemoveAt(0);

        var row = Measure(probe, turn);

        Assert.Equal("failed", row["outcome"].Text());

        Assert.Equal(1, row["proposed"].Number());

        Assert.Equal(1, row["malformed"].Number());

        Assert.Equal(0, row["authored"].Number());

        Assert.Equal(0, row["certified"].Number());

        Assert.Equal(12, row["tokens"].Number());

        Assert.Equal("malformed", row["fallback"].Text());

        Assert.DoesNotContain("forbidden", row.ToString());
    }

    [Fact]
    public void Actor_abstentions_distinguish_a_known_absence_from_nonexecution()
    {
        var study = SustainedStudy.Create(Family, Wire.Hash("evidence"), conditional: true);

        var rows = study.Observe(cell =>
        {
            string reason = (cell.Stratum, cell.Variant, cell.Repeat) switch
            {
                ("recovery", _, _) => "afterNotFoundRead",
                ("novelJudgment", _, _) or ("unsupported", _, _) => "scopeMiss",
                ("contextHeavy", "original", _) => "retained",
                ("contextHeavy", "paraphrase", _) => "guardMiss",
                ("dependencyChain", "original", 0) => "malformed",
                _ => "noPlan",
            };

            bool enabled = cell.Arm != "ordinary" && reason != "scopeMiss";

            return new()
            {
                ["outcome"] = "failed", ["calls"] = 2, ["tokens"] = 100, ["elapsedMs"] = 10,
                ["late"] = false, ["breach"] = false, ["fallback"] = enabled ? reason : "disabled",
                ["offered"] = enabled ? 1 : 0, ["executed"] = 0, ["malformed"] = reason == "malformed" ? 1 : 0,
                ["proposed"] = reason is "guardMiss" or "retained" or "malformed" ? 1 : 0,
                ["stagesKnown"] = !(reason == "noPlan" && cell.Variant == "original"),
            };
        }, long.MaxValue);

        var blocks = SustainedScoring.Report(rows, 0)["blocks"]!;

        var arms = blocks["conditionalCold"]!["overall"]!["arms"]!;

        Assert.Equal(12, arms["combined"]!["abstentions"].Number());

        Assert.Equal(2, arms["combined"]!["actorAbstentions"].Number());

        Assert.Equal(0, arms["ordinary"]!["actorAbstentions"].Number());

        Assert.Equal(0, blocks["conditionalNegative"]!["overall"]!["arms"]!["combined"]!["actorAbstentions"].Number());
    }

    [Fact]
    public void First_successor_declaration_must_be_closed_and_literal()
    {
        var probe = Probe("combined");

        var request = Wire.Parse("""
            {"messages":[{"role":"user","content":"release"}],"max_tokens":1024,"reasoning_effort":"low","tools":[{"function":{
            "name":"read_file","parameters":{"properties":{"metamagic":{
            "type":"object","additionalProperties":false,"required":["version","when","action"],"properties":{
              "version":{"type":"integer","enum":[1]},"when":{"type":"string","enum":["readRangeCompleted"]},
              "action":{"type":"object","additionalProperties":false,"required":["tool","arguments"],"properties":{
                "tool":{"type":"string","enum":["read_file"]},
                "arguments":{"type":"object","additionalProperties":false,"required":["startLine","relativePath","endLine"],"properties":{
                  "relativePath":{"type":"string"},"startLine":{"type":"integer"},"endLine":{"type":"integer"}
                }}
              }}
            }}}}}}]}
            """);

        var function = request["tools"]![0]!["function"]!;

        function["description"] = Manifest.LiteralInstruction;

        Assert.True(probe.Observe(request, "")["declarationMatched"].Yes());

        Assert.False(Probe("baseline").Observe(request, "")["declarationMatched"].Yes());

        Assert.False(Probe("combined", "novelJudgment").Observe(request, "")["declarationMatched"].Yes());

        request["parallel_tool_calls"] = true;

        Assert.False(probe.Observe(request, "")["declarationMatched"].Yes());

        request.Remove("parallel_tool_calls");

        var control = function["parameters"]!["properties"]!["metamagic"]!["properties"]!;

        var successor = control["action"]!["properties"]!["arguments"]!["properties"]!.AsObject();

        successor["continuation"] = new JsonObject();

        Assert.False(probe.Observe(request, "")["declarationMatched"].Yes());

        successor.Remove("continuation");

        control["when"]!["enum"] = new JsonArray("readRangeEmpty");

        Assert.False(probe.Observe(request, "")["declarationMatched"].Yes());
    }

    [Fact]
    public async Task Conditional_is_an_explicit_live_only_mode()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Program.RunAsync("sustain", new("--conditional"), default));

        await Assert.ThrowsAsync<InvalidDataException>(() => Program.RunAsync("sustain", new("--conditional", "--self-test"), default));

        await Assert.ThrowsAsync<InvalidDataException>(() => Program.RunAsync("sustain", new("--conditional", "--inspect"), default));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Program.RunAsync("sustain", new("--live", "--conditional", "--routed"), default));

        Assert.Equal("exclusiveModes", error.Message);
    }
}
