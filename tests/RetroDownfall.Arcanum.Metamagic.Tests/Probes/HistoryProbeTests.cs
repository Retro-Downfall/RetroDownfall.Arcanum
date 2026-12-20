using System.Text.Json.Nodes;
using Xunit;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class HistoryProbeTests
{
    [Fact]
    public void Adjacent_reuse_is_counted_without_storing_input_text()
    {
        var request = JsonNode.Parse("""
            {"tools":[{"function":{"description":"secret"}}],"messages":[
             {"role":"system","content":"### Session Summary (compressed context)\nstale\n### Data\n"},
             {"role":"user","content":"run"},{"role":"assistant","tool_calls":[{"id":"r1"}]},
             {"role":"tool","content":"secret","tool_call_id":"r1"}],"max_tokens":777,"reasoning_effort":"none"}
            """)!.AsObject();

        request["messages"]![0]!["content"] = request["messages"]![0]!["content"].Text() + HistoryProbe.Guide;

        var observer = new RequestHistory("none");

        var first = observer.Measure(request);

        Assert.Equal(0, first["prefixBytes"].Number());

        Assert.True(first["paired"].Flag());

        Assert.True(first["reasoningMatches"].Flag());

        Assert.Equal(777, first["maxOutput"].Number());

        var again = observer.Measure(request);

        Assert.True(again["exactReplay"].Flag());

        foreach (var source in new[] { "toolHistory", "declarations", "summaries", "retrieval" })
            Assert.True(again["reusedBytes"]![source].Number() > 0);

        request["messages"]![3]!["content"] = "[Exact duplicate of read 1]";

        request["messages"]![3]!["tool_call_id"] = "wrong";

        var last = observer.Measure(request);

        Assert.False(last["paired"].Flag());

        Assert.Equal(1, last["references"].Number());

        Assert.True(last["prefixBytes"].Number() < again["prefixBytes"].Number());

        foreach (var report in new[] { first, again, last })
        {
            Assert.DoesNotContain("secret", report.ToString());

            Assert.DoesNotContain("stale", report.ToString());
        }
    }

    [Fact]
    public void Fixture_embedding_never_retrieves_the_answer()
    {
        var probe = new HistoryProbe("none", 1024);

        var (files, prompt) = probe.Fixture("HIDDEN");

        Assert.DoesNotContain("HIDDEN", prompt);

        var request = new JsonObject
        {
            ["input"] = new JsonArray(prompt, HistoryProbe.Guide, files["docs/result.txt"]),
            ["model"] = "fixture-vector",
        };

        foreach (var encoding in new[] { "float", "base64" })
        {
            request["encoding_format"] = encoding;

            var data = probe.Embedding(request)["data"]!;

            Assert.True(JsonNode.DeepEquals(data[0]!["embedding"], data[1]!["embedding"]));

            Assert.False(JsonNode.DeepEquals(data[2]!["embedding"], data[1]!["embedding"]));
        }

        Assert.DoesNotContain("HIDDEN", probe.Embeddings.ToString());

        request["model"] = "wrong";

        Assert.Throws<InvalidDataException>(() => probe.Embedding(request));
    }

    [Fact]
    public void Incomplete_or_unbilled_tasks_have_no_measured_savings()
    {
        var arm = JsonNode.Parse("""{"disposition":"passed","costs":{"totalTokens":120}}""")!.AsObject();

        Assert.Equal(0, HistoryProbe.Savings(arm, arm));

        var other = arm.Copy();

        other["costs"]!["totalTokens"] = null;

        Assert.Null(HistoryProbe.Savings(arm, other));

        other["costs"]!["totalTokens"] = 30;

        other["disposition"] = "inconclusive";

        Assert.Null(HistoryProbe.Savings(arm, other));
    }

    [Theory]
    [InlineData("baseline", 6)]
    [InlineData("history-v2", 6)]
    [InlineData("recent-v2", 6)]
    [InlineData("guarded", 5)]
    [InlineData("history-combined-v2", 5)]
    public void Retrieval_history_and_callback_reconcile_for_all_arms(string mode, int expected)
    {
        var turn = ProbeTurn.History(mode);

        var (checks, costs) = turn.Inspect();

        Assert.True(checks.All(c => c.Value.Yes()), checks.ToString());

        Assert.Equal(expected, costs["forwarded"].Number());

        Assert.Equal(12 * expected, costs["totalTokens"].Number());

        Assert.DoesNotContain("disposable-marker", costs.ToString());

        turn.Sends[^1]!["wire"]!["references"] = 5;

        Assert.False(turn.Inspect().Checks["historyAndRetrieval"].Yes());

        turn.Sends[0]!["wire"]!["maxOutput"] = 1023;

        Assert.False(turn.Inspect().Checks["budgetMatched"].Yes());
    }

    [Fact]
    public void Retry_charge_and_replay_attribution_are_kept_without_borrowing_a_later_usage_report()
    {
        var observer = new RequestHistory("none");

        var request = Wire.Parse("""{"messages":[{"role":"user","content":"secret"}]}""");

        var attempts = JsonNode.Parse("""
            [{"status":503,"attempted":true,"forwarded":true},
             {"status":200,"attempted":true,"forwarded":true,"reply":{"usage":{"total_tokens":120,
               "prompt_tokens_details":{"cached_tokens":10},"completion_tokens_details":{"reasoning_tokens":5}}}}]
            """)!.AsArray();

        foreach (var attempt in attempts) attempt!["wire"] = observer.Measure(request);

        var costs = Transport.SummarizeSends(attempts, new JsonArray(Wire.Parse("""{"usage":{"totalTokens":120}}""")));

        Assert.Equal(120, costs["observedTotalTokens"].Number());

        Assert.Null(costs["totalTokens"]);

        Assert.Null(costs["sends"]![0]!["hostUsage"]!["total"]);

        Assert.True(costs["sends"]![1]!["attribution"]!["exactReplay"].Yes());

        Assert.Equal(10, costs["sends"]![1]!["usage"]!["cached"].Number());

        Assert.Equal(5, costs["sends"]![1]!["usage"]!["reasoning"].Number());

        Assert.DoesNotContain("secret", costs.ToString());
    }
}
