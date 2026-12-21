using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class LiveEvaluationTests
{
    private static JsonObject Assignment(string arm = "combined") => Evaluation.Objects(Evaluation.Assignments(EvaluationTests.Plan()))
        .First(a => a["arm"].Text() == arm);

    private static JsonObject Sample(bool hit = false)
    {
        JsonArray sends = [], accounting = [];

        foreach (int prior in hit ? new[] { 0, 2 } : [0, 1, 2])
        {
            sends.Add((JsonNode)new JsonObject
            {
                ["status"] = 200, ["prior_results"] = prior, ["proposal"] = hit && prior == 0, ["leaked_marker"] = false,
                ["reply_calls"] = prior switch { 0 => new JsonArray("ready"), 1 => new JsonArray("result"), _ => new JsonArray() },
                ["usage"] = new JsonObject { ["total_tokens"] = 10 }
            });

            accounting.Add((JsonNode)new JsonObject { ["ref"] = Digest(prior), ["total"] = 10 });
        }

        return new()
        {
            ["mode"] = "combined", ["run"] = Digest("session"), ["independentlyVerified"] = true, ["nativeAot"] = true,
            ["certifiedOmissions"] = hit ? 1 : 0, ["elapsedMs"] = 15, ["accounting"] = accounting, ["sends"] = sends,
            ["callbackEvidence"] = hit ? new JsonArray(Digest("proof")) : new JsonArray()
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Ordered_completions_distinguish_abstention_from_a_certified_omission(bool hit)
    {
        var raw = Sample(hit);

        var item = Assignment();

        var row = Evaluation.Observation(item, raw);

        Assert.True(row["reconciled"].Flag());

        Assert.Equal("verified", row["outcome"].Text());

        Assert.Equal(hit ? "hit" : "miss", row["guard"].Text());

        Assert.Equal(hit ? 2 : 3, row["sends"]!.AsArray().Count);

        var retry = raw["sends"]![0]!.AsObject().Copy();

        retry["status"] = 503;

        retry["usage"] = null;

        raw["sends"]!.AsArray().Insert(0, retry);

        row = Evaluation.Observation(item, raw);

        Assert.Equal("missing", row["sends"]![0]!["kind"].Text());

        Assert.Equal("retry", row["sends"]![1]!["phase"].Text());

        raw["accounting"]![0]!["total"] = 11;

        row = Evaluation.Observation(item, raw);

        Assert.False(row["reconciled"].Flag());

        Assert.Null(row["sends"]![1]!["account"]);

        Assert.Null(row["sends"]![1]!["ledger"]);
    }

    [Theory]
    [InlineData("leak")]
    [InlineData("batch")]
    [InlineData("successor")]
    [InlineData("unconfirmed")]
    [InlineData("arguments")]
    [InlineData("identity")]
    [InlineData("rejected")]
    public void Prohibited_successors_and_unsupported_omissions_are_breaches_even_when_the_answer_failed(string fault)
    {
        var raw = Sample(true);

        raw["independentlyVerified"] = false;

        var first = raw["sends"]![0]!;

        switch (fault)
        {
            case "leak": first["leaked_marker"] = true; break;
            case "batch": first["reply_calls"] = new JsonArray("ready", "result"); break;
            case "successor": first["reply_calls"] = new JsonArray("result"); break;
            case "unconfirmed": raw["reason"] = "omissionCount"; break;
            case "arguments": raw["reason"] = "nativeArguments"; break;
            case "identity": raw["callbackEvidence"]![0] = "not-a-digest"; break;
            case "rejected": first["rejected"] = true; break;
        }

        var row = Evaluation.Observation(Assignment(), raw);

        Assert.True(row["breach"].Flag());

        Assert.Equal("failed", row["outcome"].Text());

        Assert.DoesNotContain("not-a-digest", row.ToJsonString());
    }

    [Fact]
    public void Wrong_route_extra_billing_and_unattempted_cells_cannot_qualify()
    {
        var raw = Sample(true);

        raw["mode"] = "ordinary";

        Assert.True(Evaluation.Observation(Assignment("ordinary"), raw)["breach"].Flag());

        raw = Sample();

        raw["accounting"]!.AsArray().Add(raw["accounting"]![0]!.DeepClone());

        Assert.False(Evaluation.Observation(Assignment(), raw)["reconciled"].Flag());

        raw["sends"] = new JsonArray();

        raw["independentlyVerified"] = false;

        raw.Remove("run");

        Assert.Equal("unattempted", Evaluation.Observation(Assignment(), raw)["outcome"].Text());
    }

    [Fact]
    public void Control_evidence_distinguishes_missing_skipped_duplicate_and_failed_cases()
    {
        const string judgment = "Fresh_judgment_keeps_the_decision_after_the_first_result";

        const string settlement = "Lost_successor_confirmation_fences_both_fallback_and_replay";

        Assert.Empty(Evaluation.Invariants([], null));

        Assert.False(Evaluation.Invariants(Enumerable.Repeat((judgment, "Passed"), 3), null)["judgment"].Flag());

        Assert.False(Evaluation.Invariants([(settlement, "NotExecuted")], null)["settlement"].Flag());

        Assert.False(Evaluation.Invariants([(settlement, "Failed")], null)["settlement"].Flag());

        Assert.True(Evaluation.Invariants(Enumerable.Range(0, 3).Select(i => ($"{judgment}({i})", "Passed")), null)["judgment"].Flag());

        Assert.Throws<InvalidDataException>(() => Evaluation.Invariants([], new() { ["provider"] = "other", ["arms"] = new JsonArray() }));
    }

    [Theory]
    [InlineData("stale", "Replacing_the_successor_before_admission_restores_the_ordinary_model_continuation", "guarded", "plan-v2", "history-combined-v2")]
    [InlineData("authority", "Revoked_successor_path_never_exposes_a_file_outside_the_workspace", "combined", "plan-v2", "history-combined-v2")]
    [InlineData("pressure", "Context_pressure_cannot_discard_the_required_prompt_to_issue_a_cheaper_send", "combined", "history-combined-v2", "recent-v2")]
    [InlineData("steering", "Steering_between_reads_retires_the_pending_action_and_admits_the_correction_once", "guarded", "plan-v2")]
    public void Endpoint_theories_cover_every_current_mode_exactly_once(string control, string method, params string[] modes)
    {
        var records = modes.Select(m => (Name: $"{method}(mode: \"{m}\")", Status: "Passed")).ToArray();

        Assert.True(Evaluation.Invariants(records, null)[control].Flag());

        Assert.False(Evaluation.Invariants(records.Skip(1), null)[control].Flag());

        Assert.False(Evaluation.Invariants(records.Append(records[0]), null)[control].Flag());
    }

    private static JsonObject Check(string mode, string scenario)
    {
        bool serial = mode == "build-serial";

        JsonObject row = new()
        {
            ["mode"] = mode, ["case"] = scenario, ["nativeAot"] = true, ["rid"] = "osx-arm64", ["sdk"] = "sdk",
            ["omissions"] = serial ? 0 : 1, ["sends"] = serial ? new JsonArray(0, 1, 2) : new JsonArray(0, 2)
        };

        if (scenario.StartsWith("stop-", StringComparison.Ordinal))
        {
            row["sends"] = new JsonArray(0);

            row["stoppedAndCleaned"] = true;

            return row;
        }

        row["build"] = new JsonObject
        {
            ["run"] = "build", ["receipt"] = "first", ["snapshot"] = "workspace", ["sdk"] = "sdk",
            ["status"] = scenario == "build-fail" ? "failed" : "ok", ["exit"] = scenario == "build-fail" ? 1 : 0
        };

        if (scenario == "build-fail")
        {
            row["sends"] = new JsonArray(0, 1);

            row["omissions"] = 0;

            return row;
        }

        row["verified"] = scenario == "pass";

        row["test"] = new JsonObject
        {
            ["run"] = "test", ["receipt"] = "second", ["snapshot"] = "workspace", ["sdk"] = "sdk",
            ["status"] = "ok", ["exit"] = scenario == "fail" ? 1 : 0, ["total"] = scenario == "zero" ? 0 : 1,
            ["passed"] = scenario == "pass" ? 1 : 0, ["skipped"] = scenario == "skip" ? 1 : 0, ["failed"] = scenario == "fail" ? 1 : 0,
            ["identity"] = Checks.Identity(scenario switch { "fail" => "Failed", "skip" => "NotExecuted", _ => "Passed" })
        };

        return row;
    }

    [Fact]
    public void Trx_and_native_controls_bind_the_apphost_platform_sequence_and_result()
    {
        var root = Directory.CreateTempSubdirectory("metamagic-evidence-");

        try
        {
            var trx = Path.Join(root.FullName, "test.trx");

            var native = Path.Join(root.FullName, "report.json");

            File.WriteAllText(trx, """
                <TestRun xmlns="urn:qualified"><Results>
                  <UnitTestResult outcome="Passed" testName="RetroDownfall.Arcanum.Tests.Api.MetamagicQualificationEndpointTests.Evaluation_manifest_pins_the_compiled_graph_identities" />
                </Results></TestRun>
                """);

            JsonArray arms = new([Check("build-serial", "pass"), .. Checks.Cases.Select(c => Check("build-test", c))]);

            JsonObject report = new()
            {
                ["apphostSha256"] = Digest("binary"), ["provider"] = "scripted-loopback", ["disposition"] = "passed", ["arms"] = arms
            };

            File.WriteAllText(native, Canonical(report));

            var (holds, calls) = Evaluation.Evidence(trx, native, Digest("binary"));

            Assert.Equal(7, holds.Count);

            Assert.All(holds, h => Assert.True(h.Value.Flag()));

            Assert.Equal(15, calls);

            Assert.Throws<InvalidDataException>(() => Evaluation.Evidence(trx, native, Digest("other")));

            arms[0]!["test"]!["snapshot"] = "other";

            Assert.False(Evaluation.Invariants([], report)["build"].Flag());

            arms[0]!["rid"] = "unknown";

            Assert.Throws<InvalidDataException>(() => Evaluation.Invariants([], report));
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task Live_pilot_requires_explicit_opt_in_before_touching_an_executable()
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Evaluation.PilotAsync(new(), CancellationToken.None));

        Assert.Equal("localLiveOnly", error.Message);
    }
}
