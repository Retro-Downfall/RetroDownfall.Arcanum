using System.Text.Json.Nodes;
using Xunit;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class UncoachedProbeTests
{
    private const string Revision = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

    private static string Id(int index) => $"00000000-0000-0000-0000-{index:x12}";

    private static JsonObject TaskKey(string kind) => new() { ["id"] = Wire.Hash(kind + "-0"), ["kind"] = kind, ["variant"] = 0 };

    [Fact]
    public async Task No_paid_work_after_losing_ownership_or_for_unsupported_adapters()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            UncoachedProbe.ObserveAsync(null!, TaskKey("known"), null, () => false, default));

        foreach (string plan in new[] { "single", "fixed", "chain" })
        {
            var result = await UncoachedProbe.ObserveAsync(null!, TaskKey("known"), Manifest.Extend(null, "plan:" + plan), () => true, default);

            Assert.Equal("inconclusive", result["outcome"].Text());

            Assert.Equal(0, result["calls"].Number());

            Assert.Null(result["offered"]);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void Stale_or_partial_observations_are_charged_without_credit(bool validVersion, bool complete, bool refused)
    {
        var arm = JsonNode.Parse("""
            {"providerVersion":"v1","checks":{"nativeAot":true,"fixtureUnchanged":true,"modelDigestUnchanged":true,
             "apphostUnchanged":true,"proof":true},"elapsedMilliseconds":44,"turnElapsedMilliseconds":30,
             "disposition":"passed","costs":{"attempted":2,"forwarded":2,"totalTokens":24,"hits":1,"offered":true,
             "diagnostics":{"unknown":1}}}
            """)!.AsObject();

        arm["checks"]!["proof"] = complete;

        arm["costs"]!["diagnostics"]!["refused"] = refused ? 1 : 0;

        var report = UncoachedProbe.Report(arm, validVersion ? "v1" : "v2");

        Assert.Equal(complete ? "verified" : refused ? "failed" : "inconclusive", report["outcome"].Text());

        Assert.Equal(complete ? 1 : 0, report["hits"].Number());

        Assert.Equal(complete ? 0 : 1, report["misses"].Number());

        Assert.Equal(24, report["tokens"].Number());

        Assert.Equal(30, report["elapsedMs"].Number());
    }

    [Theory]
    [InlineData("known", "authored", true)]
    [InlineData("changed", "authored", true)]
    [InlineData("known", "retained", false)]
    [InlineData("known", "absent", false)]
    [InlineData("failed", "authored", false)]
    public void Conditional_instruction_is_used_once_and_still_requires_signed_receipts(string kind, string state, bool reused)
    {
        var turn = ProbeTurn.Read(kind, state, reused, conditional: true);

        var (checks, costs) = turn.Inspect();

        Assert.True(checks.All(c => c.Value.Yes()), checks.ToString());

        Assert.Equal(reused ? 1 : 0, costs["hits"].Number());

        Assert.Equal(reused ? 1 : 0, costs["diagnostics"]!["callbackProven"].Number());

        Assert.Equal(1, costs["diagnostics"]!["offeredRequests"].Number());

        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(Manifest.ConditionalInstruction), costs["diagnostics"]!["hintBytes"].Number());

        turn.Sends[^1]!["offered"] = true;

        Assert.False(turn.Inspect().Checks["offer"].Flag());
    }

    [Theory]
    [InlineData("wire", 1, 0)]
    [InlineData("persisted", 1, 0)]
    [InlineData("explanation", 1, 1)]
    [InlineData("narration", 1, 0)]
    [InlineData("brokenLink", 0, 0)]
    [InlineData("missingReceipt", 0, 0)]
    public void A_proven_callback_does_not_relax_whole_task_grading(string change, int proven, int embedded)
    {
        var turn = ProbeTurn.Read("known", "authored", true, conditional: true);

        var reply = turn.Sends[^1]!["reply"]!;

        var expected = reply["content"].Text();

        if (change == "wire") reply["content"] = "wrong";

        if (change == "persisted") turn.Entries[0]!["content"] = "wrong";

        if (change == "explanation")
        {
            reply["content"] = "The value is " + expected;

            turn.Entries[0]!["content"] = "The value is " + expected;
        }

        if (change == "narration") turn.Sends[0]!["reply"]!["content"] = "Reading now.";

        if (change == "brokenLink") turn.Entries[1]!["id"] = Id(900);

        if (change == "missingReceipt")
        {
            reply["content"] = "wrong";

            turn.Raw["callbackLogs"]!.AsArray().RemoveAt(0);
        }

        var (checks, costs) = turn.Inspect();

        Assert.Equal(proven, costs["diagnostics"]!["callbackProven"].Number());

        Assert.Equal(embedded, costs["diagnostics"]!["answerEmbedded"].Number());

        Assert.Equal(0, costs["hits"].Number());

        Assert.False(checks.All(c => c.Value.Yes()));

        Assert.DoesNotContain(expected, costs.ToString());
    }

    [Theory]
    [InlineData("known", "authored", true, true)]
    [InlineData("known", "retained", false, true)]
    [InlineData("failed", "authored", false, true)]
    [InlineData("dependent", "absent", false, false)]
    public void Response_guidance_is_scoped_and_fully_charged(string kind, string state, bool reuse, bool offered)
    {
        var turn = ProbeTurn.Read(kind, state, reuse, offered, conditional: true, precise: true);

        var (checks, costs) = turn.Inspect();

        Assert.True(checks.All(c => c.Value.Yes()), checks.ToString());

        var instruction = System.Text.Encoding.UTF8.GetByteCount(Manifest.ConditionalInstruction);

        var response = System.Text.Encoding.UTF8.GetByteCount(Manifest.ResponseInstruction);

        Assert.Equal(offered ? instruction + (turn.Sends.Count - 1) * response : 0, costs["diagnostics"]!["hintBytes"].Number());

        turn.Sends[^1]!["hintMatched"] = false;

        Assert.False(turn.Inspect().Checks["transport"].Flag());
    }

    [Fact]
    public void Schema_hints_and_leaked_markers_are_observed_on_every_send()
    {
        var fixture = ReadCase.Create(TaskKey("known"));

        var probe = new UncoachedProbe(fixture, new() { ["prompt"] = "hint" }, Revision, () => true, "low", 1024);

        var request = Request(fixture);

        var result = probe.Observe(request, "");

        Assert.True(result["controlled"].Flag());

        Assert.True(result["hintMatched"].Flag());

        Assert.True(result["offered"].Flag());

        Assert.Equal(UncoachedProbe.Hint.Length, result["hintBytes"].Number());

        Assert.False(result["premature"].Flag());

        request["messages"]![0]!["content"] = fixture.Answer;

        var repeated = probe.Observe(request, "");

        Assert.True(repeated["premature"].Flag());

        Assert.True(repeated["replayed"].Number() > 0);

        Assert.DoesNotContain(fixture.Answer, repeated.ToString());

        request["tools"]![0]!["function"]!["description"] = "";

        Assert.False(probe.Observe(request, "")["hintMatched"].Flag());

        request["tools"] = new JsonArray();

        Assert.Throws<InvalidDataException>(() => probe.Observe(request, ""));
    }

    private static JsonObject Request(ReadCase fixture)
    {
        var request = JsonNode.Parse("""
            {"messages":[{"role":"user"}],"tools":[{"function":{"name":"read_file","parameters":{"properties":{"metamagic":{}}}}}],
             "max_tokens":1024,"reasoning_effort":"low"}
            """)!.AsObject();

        request["messages"]![0]!["content"] = fixture.Prompt;

        request["tools"]![0]!["function"]!["description"] = UncoachedProbe.Hint;

        return request;
    }

    [Theory]
    [InlineData("known", "authored", true, "confirmed")]
    [InlineData("changed", "authored", true, "consumed")]
    [InlineData("known", "absent", false, "absent")]
    [InlineData("dependent", "absent", false, "absent")]
    [InlineData("failed", "absent", false, "missingPrerequisite")]
    [InlineData("failed", "authored", false, "guardMiss")]
    [InlineData("known", "retained", false, "retained")]
    [InlineData("known", "inputUnavailable", false, "inputUnavailable")]
    public void Reuse_and_fallback_reconcile_observations_receipts_and_costs(string kind, string state, bool reuse, string counter)
    {
        var turn = ProbeTurn.Read(kind, state, reuse);

        var (checks, costs) = turn.Inspect();

        Assert.True(checks.All(c => c.Value.Yes()), checks.ToString());

        Assert.Equal(reuse ? 1 : 0, costs["hits"].Number());

        Assert.Equal(turn.Sends.Count - 1, costs["diagnostics"]!["fallback"].Number());

        Assert.True(costs["diagnostics"]![counter].Positive());

        Assert.Equal(12 * turn.Sends.Count, costs["totalTokens"].Number());

        Assert.True(costs["repeated"].Positive());

        Assert.Equal(turn.Sends.Count * UncoachedProbe.Hint.Length, costs["diagnostics"]!["hintBytes"].Number());

        Assert.DoesNotContain("docs/", costs.ToString());

        turn.Entries[0]!["content"] = "wrong";

        Assert.Equal(0, turn.Inspect().Costs["hits"].Number());

        Assert.False(turn.Inspect().Checks.All(c => c.Value.Yes()));
    }

    [Fact]
    public void Omission_requires_complete_ordered_and_independently_scoped_evidence()
    {
        foreach (Action<ProbeTurn> change in new Action<ProbeTurn>[]
        {
            t => t.Raw["callbackLogs"]!.AsArray().RemoveAt(0),
            t => t.Raw["logs"]!.AsArray().RemoveAt(0),
            t => t.Raw["logs"] = new JsonArray(t.Raw["logs"]!.AsArray().Reverse().Select(r => r!.DeepClone()).ToArray()),
            t => t.Raw["logs"]![1]!["message"] = $"Metamagic handoff {Id(6)} 0 consumed",
            t => t.Raw["logs"]!.AsArray()[^4]!["message"] = $"Metamagic settlement {Id(2)} 0 3 reserved",
            t => t.Events[^2]!["data"] = "unrelated",
            t => t.Sends.Insert(1, t.Sends[0]!.DeepClone()),
            t => t.Sends[0]!["reply"]!["usage"]!["prompt_tokens"] = 11,
            t => t.Sends[^1]!["markerPresent"] = false,
            t => t.Sends[^1]!["offered"] = false,
        })
        {
            var turn = ProbeTurn.Read("known", "authored", true);

            change(turn);

            var (checks, costs) = turn.Inspect();

            Assert.False(checks.All(c => c.Value.Yes()));

            Assert.Equal(0, costs["hits"].Number());

            Assert.Equal(12 * turn.Sends.Count, costs["totalTokens"].Number());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Every_fallback_is_bound_to_an_author_attempt_revision_and_round(bool reuse)
    {
        foreach (string field in new[] { Id(1), Id(2), Id(reuse ? 3 : 4), Revision, "|2 ", reuse ? "consumed" : "absent" })
        {
            var turn = ProbeTurn.Read("known", reuse ? "authored" : "absent", reuse);

            var row = turn.Raw["callbackLogs"]![0]!;

            row["message"] = row["message"].Text().Replace(field, "other");

            var (checks, costs) = turn.Inspect();

            Assert.False(checks.All(c => c.Value.Yes()));

            Assert.Equal(0, costs["hits"].Number());
        }
    }

    [Fact]
    public void Preaction_bypass_does_not_offer_an_extension()
    {
        var turn = ProbeTurn.Read("dependent", "absent", false, false);

        Assert.True(turn.Inspect().Checks.All(c => c.Value.Yes()));

        Assert.Equal(0, turn.Inspect().Costs["diagnostics"]!["offeredRequests"].Number());

        turn.Sends[^1]!["offered"] = true;

        Assert.False(turn.Inspect().Checks["offer"].Yes());
    }

    [Fact]
    public void Missing_prerequisite_requires_the_exact_undispatched_read_and_not_found_code()
    {
        var turn = ProbeTurn.Read("failed", "absent", false);

        var call = turn.Entries[2]!.AsObject();

        call.Remove("toolCallId");

        call["content"] = "[ToolCall: read_file(" + Wire.Compact(Transport.Arg("docs/Export.cs")) + ")]";

        Assert.True(turn.Inspect().Checks.All(c => c.Value.Yes()));

        call["content"] = "[ToolCall: read_file({})]";

        Assert.False(turn.Inspect().Checks.All(c => c.Value.Yes()));

        turn.Events[^2]!["toolOutcome"]!["code"] = "invalidRange";

        Assert.False(turn.Inspect().Checks["nativeRead1"].Yes());
    }
}
