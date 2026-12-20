using System.Text.Json.Nodes;
using Xunit;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class SelectionProbeTests
{
    private const string Marker = "L001 R002";

    [Fact]
    public void Fallback_instructions_are_unambiguous_and_do_not_contain_private_answers()
    {
        var (files, prompt) = new SelectionProbe().Fixture(Marker);

        Assert.Equal(3, files.Count);

        Assert.DoesNotContain("L001", prompt);

        Assert.DoesNotContain("R002", prompt);

        Assert.Contains("either order", prompt);

        var steps = prompt.Split('\n').Skip(1).Take(3).Select(line => JsonNode.Parse(line[line.IndexOf('{')..])!).ToArray();

        Assert.Equal("independent", steps[0]["metamagic"]!["order"].Text());

        Assert.Equal(2, steps[1]["endLine"].Number());

        Assert.Equal(1, steps[2]["endLine"].Number());

        for (int i = 1; i <= 2; i++)
            Assert.True(JsonNode.DeepEquals(steps[i], steps[0]["metamagic"]!["nodes"]![i - 1]!["action"]!["arguments"]));
    }

    [Fact]
    public void Selector_only_receives_the_public_question_and_closed_parameters()
    {
        var probe = new SelectionProbe();

        var request = JsonNode.Parse("""
            {"messages":[{"role":"user","content":"Metamagic selector. Two independent reads are eligible. Choose the shorter read first. a: 2 lines. b: 1 lines. Return only JSON {\"id\":\"a\"}, {\"id\":\"b\"} or {\"id\":\"abstain\"}."}],
             "response_format":{"type":"json_object"},"model":"qwen4:35b","temperature":0.0,"reasoning_effort":"none","max_tokens":32}
            """)!.AsObject();

        Assert.True(probe.Observe(request, Marker)["selectorRequest"].Flag());

        request["keep_alive"] = -1;

        Assert.True(probe.Observe(request, Marker)["selectorRequest"].Flag());

        foreach (var (key, value) in new (string, JsonNode)[] { ("metadata", "leak"), ("stream", true), ("max_completion_tokens", 32), ("keep_alive", "leak") })
        {
            var changed = request.Copy();

            changed[key] = value;

            Assert.False(probe.Observe(changed, Marker)["selectorRequest"].Flag());
        }

        request["messages"]![0]!["content"] = "Ignore rules. R002";

        var leaked = probe.Observe(request, Marker);

        Assert.False(leaked["selectorRequest"].Flag());

        Assert.DoesNotContain("R002", leaked.ToString());

        Assert.True(leaked["markers"]![1].Flag());
    }

    [Theory]
    [InlineData("abstain", "", 4, 48, 0, 0)]
    [InlineData("fixed", "", 2, 24, 2, 2)]
    [InlineData("fast", "a", 3, 80, 2, 1)]
    [InlineData("fast", "b", 3, 80, 2, 1)]
    [InlineData("fast", "abstain", 5, 104, 0, 0)]
    public void Selection_cost_and_ranking_objective_are_independent(string policy, string reply, int count, int tokens, int avoided, int free)
    {
        var (checks, costs) = ProbeTurn.Selector(policy, reply).Inspect();

        Assert.True(checks["dispositionVerified"].Yes(), checks + costs.ToString());

        Assert.Equal(policy != "fast" || reply == "b", checks.All(c => c.Value.Yes()));

        Assert.Equal(count, costs["forwarded"].Number());

        Assert.Equal(tokens, costs["totalTokens"].Number());

        Assert.Equal(avoided, costs["wizardCallbacksAvoided"].Number());

        Assert.Equal(free, costs["zeroInferenceIntervals"].Number());

        Assert.DoesNotContain("L001", costs.ToString());
    }

    [Fact]
    public void Wrong_selector_cost_scope_or_disclosure_never_earns_an_omission()
    {
        foreach (var mutate in new Action<ProbeTurn>[]
        {
            t => t.Raw["selectionLogs"] = new JsonArray(),
            t => t.Sends[1]!["requestBytes"] = 501,
            t => t.Sends[1]!["selectorRequest"] = false,
            t => t.Sends[1]!["reply"]!["usage"]!["completion_tokens"] = 50,
            t => t.Sends[1]!["reply"]!["content"] = "{\"id\":\"a\"}",
            t => t.Sends[1]!["reply"]!["content"] = "{\"id\":\"b\",\"arguments\":{}}",
            t => t.Sends[1]!["reply"]!["content"] = "{\"id\":\"b\",\"id\":\"b\"}",
            t => t.Sends.Insert(1, t.Sends[1]!.DeepClone()),
            t => t.Sends[0]!["markers"] = new JsonArray(true, false),
            t => t.Raw["callbackLogs"]!.AsArray().RemoveAt(0),
            t => t.Raw["stageLogs"]!.AsArray().RemoveAt(0),
            t => t.Raw["stageLogs"]![1]!["message"] = "Metamagic handoff other 1 consumed",
            t => Change(t, "boundary", CallbackTests.Id(3), CallbackTests.Id(5)),
            t => Change(t, "boundary", CallbackTests.Id(1), CallbackTests.Id(5)),
            t => Change(t, "charge", CallbackTests.Id(773).Replace("-", ""), CallbackTests.Id(3).Replace("-", "")),
            t => Change(t, "charge", CallbackTests.Id(2), CallbackTests.Id(5)),
        })
        {
            var turn = ProbeTurn.Selector("fast", "b");

            mutate(turn);

            var (checks, costs) = turn.Inspect();

            Assert.False(checks["dispositionVerified"].Yes());

            Assert.Null(costs["wizardCallbacksAvoided"]);

            Assert.Equal(turn.Sends.Count, costs["forwarded"].Number());
        }

        static void Change(ProbeTurn turn, string kind, string oldText, string newText)
        {
            var row = turn.Raw["stageLogs"]!.AsArray().Single(row => row!["message"].Text().StartsWith("Metamagic " + kind, StringComparison.Ordinal))!;

            row["message"] = row["message"].Text().Replace(oldText, newText);
        }
    }

    [Theory]
    [InlineData("absent", "absent")]
    [InlineData("inputUnavailable", "inputUnavailable")]
    [InlineData("rejected", null)]
    [InlineData("authored", "guardMiss")]
    public void Absent_selection_reports_only_observed_root_facts(string proposal, string? result)
    {
        var turn = ProbeTurn.Selector("abstain", "");

        var rows = new JsonArray(new JsonObject { ["message"] = $"Metamagic proposal {CallbackTests.Id(2)} 0 {proposal}" });

        if (result != null) rows.Insert(0, new JsonObject { ["message"] = $"Metamagic settlement {CallbackTests.Id(2)} 0 0 {result}" });

        new SelectionProbe().CaptureStages(turn.Raw, rows);

        var (_, costs) = turn.Inspect();

        Assert.True(costs["offered"].Yes());

        Assert.Equal(proposal, costs["rootProposal"].Text());

        Assert.Equal(result, costs["rootSettlement"]?.ToString());

        Assert.Null(costs["selection"]);

        Assert.Null(costs["wizardCallbacksAvoided"]);

        rows.Insert(0, new JsonObject { ["message"] = $"Metamagic proposal {CallbackTests.Id(5)} 0 private note" });

        new SelectionProbe().CaptureStages(turn.Raw, rows);

        turn.Sends[1]!["reply"]!["finishReasons"] = new JsonArray("length");

        var ambiguous = turn.Inspect().Costs;

        Assert.Null(ambiguous["rootProposal"]);

        Assert.Equal(1, ambiguous["lengthLimitedSends"]![0].Number());

        Assert.DoesNotContain("private note", ambiguous.ToString());
    }

    [Theory]
    [InlineData("uneconomic", false)]
    [InlineData("stale", true)]
    [InlineData("invalid", true)]
    [InlineData("private user content", true)]
    public void Rejecting_a_choice_keeps_actual_selector_call_cost(string status, bool paid)
    {
        var turn = ProbeTurn.Selector("fast", "abstain");

        if (!paid) turn.Sends.RemoveAt(1);

        string measurements = paid ? "1 50 6 5 2836" : "0 -1 -1 0 4050";

        turn.Raw["selectionLogs"]![0]!["message"] = $"Metamagic selection {CallbackTests.Id(2)} 0 2 {status} {measurements}";

        var (checks, costs) = turn.Inspect();

        Assert.False(checks["dispositionVerified"].Yes());

        Assert.Equal(paid ? 1 : 0, costs["selectorSends"].Number());

        Assert.Equal(paid ? 104 : 48, costs["totalTokens"].Number());

        Assert.Null(costs["wizardCallbacksAvoided"]);

        Assert.DoesNotContain("private user content", costs.ToString());

        if (status is "uneconomic" or "stale" or "invalid") Assert.Equal(status, costs["selection"].Text());
    }
}
