using System.Text.Json.Nodes;
using Xunit;
using static RetroDownfall.Arcanum.Metamagic.CallbackTests;
using static RetroDownfall.Arcanum.Metamagic.Transport;

namespace RetroDownfall.Arcanum.Metamagic;

public sealed class ReadTurnTests
{
    private const string Marker = "PRIVATE-MARKER";

    private static JsonObject AttemptRow(int prior, JsonArray calls) => new()
    {
        ["attempted"] = true, ["forwarded"] = true, ["status"] = 200,
        ["priorToolResults"] = prior, ["markerPresent"] = prior == 3,
        ["reply"] = new JsonObject
        {
            ["toolCalls"] = calls, ["modelNames"] = new JsonArray("sample"),
            ["content"] = prior == 3 ? Marker : "",
            ["usage"] = new JsonObject { ["total_tokens"] = 12, ["secret"] = "PRIVATE-USAGE" }
        }
    };

    private static JsonObject Evidence(string mode, JsonArray receipts)
    {
        bool guarded = mode == "chain-v2";

        string[] values = ["READY", "SECOND", Marker];

        var sends = new JsonArray();

        var events = new JsonArray();

        var entries = new JsonArray(new JsonObject { ["role"] = "user" });

        var group = new JsonArray();

        for (int i = 0; i < 3; i++)
        {
            string call = guarded ? Calls[i] : $"ordinary-{i}";

            if (i == 0 || !guarded)
            {
                group.Add((JsonNode)new JsonObject
                {
                    ["name"] = "read_file", ["id"] = call, ["arguments"] = guarded ? Chain.Plan(Reads) : Reads[i].Copy()
                });

                if (mode != "batch" || i == 2)
                {
                    sends.Add((JsonNode)AttemptRow(mode == "batch" ? 0 : i, group));

                    group = new JsonArray();
                }
            }

            events.Add((JsonNode)new JsonObject
            {
                ["type"] = "toolCall", ["toolCall"] = new JsonObject
                {
                    ["callId"] = call, ["name"] = "read_file", ["argumentsJson"] = Reads[i].ToJsonString()
                }
            });

            events.Add((JsonNode)new JsonObject
            {
                ["type"] = "toolResult", ["toolCall"] = new JsonObject { ["callId"] = call }, ["data"] = values[i]
            });

            entries.Insert(0, new JsonObject { ["role"] = "assistant", ["toolName"] = "read_file", ["toolCallId"] = call });

            entries.Insert(0, new JsonObject
            {
                ["role"] = "system", ["content"] = $"[ToolResult: {values[i]}]", ["id"] = receipts[i]!["resultEntryId"].Text()
            });
        }

        entries.Insert(0, new JsonObject { ["role"] = "assistant", ["content"] = Marker });

        sends.Add((JsonNode)AttemptRow(3, []));

        if (guarded) sends[0]!["metamagicDeclaration"] = Wire.Parse("""{"properties":{"version":{"const":2}}}""");

        for (int i = 0; i < sends.Count; i++)
        {
            events.Add((JsonNode)new JsonObject
            {
                ["type"] = "providerCall", ["providerCall"] = new JsonObject
                {
                    ["phase"] = "completed", ["modelCallId"] = Id(3 + i), ["usage"] = new JsonObject { ["totalTokens"] = 12 }
                }
            });
        }

        events.Add((JsonNode)new JsonObject { ["type"] = "result" });

        return new JsonObject
        {
            ["physicalSends"] = sends, ["hostEvents"] = events, ["model"] = "sample", ["turnHttpStatus"] = 200,
            ["workId"] = Id(1), ["sessionEntries"] = entries, ["callbackLogs"] = guarded ? Logs(receipts) : new JsonArray()
        };
    }

    [Theory]
    [InlineData("--reasoning", "low")]
    [InlineData("--output-budget", "512")]
    public async Task Sequence_rejects_overrides_of_the_fixed_decoding_parameters(string option, string value)
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Program.RunAsync("chain", new("--live", "--sequence", option, value), default));

        Assert.Equal("sequenceDecoding", error.Message);
    }

    [Fact]
    public void SequenceTaskNamesOnlyTheRequiredReadsAndWithholdsTheAnswer()
    {
        var (files, prompt) = Chain.Fixture("sequence", Marker, false);

        Assert.DoesNotContain(Marker, prompt);

        Assert.DoesNotContain("metamagic", prompt, StringComparison.OrdinalIgnoreCase);

        Assert.DoesNotContain("read_file", prompt);

        Assert.DoesNotContain("relativePath", prompt);

        Assert.Contains("only a tool call, with no text before or after it", prompt);

        Assert.All(files.Keys, file => Assert.Contains(file, prompt));
    }

    [Fact]
    public void CompactSequenceRequiresActorLiteralsAndBothNormalizedGraphLinks()
    {
        var receipts = Receipts();

        var raw = Evidence("chain-v2", receipts);

        var manifest = Manifest.Extend(null, "plan:chain", "context:history", "prompt:sequence");

        const string fingerprint = "43a57e43ccc1a97013a871af4062f1275c58eed575c3c5af82cb3067219fce1f";

        raw["callbackLogs"] = Logs(receipts, revision: Manifest.Revision(manifest), fingerprint: fingerprint, nodes: ["read1", "read2"]);

        var first = raw["physicalSends"]![0]!;

        first["metamagicDeclaration"] = Wire.Parse("""{"properties":{"version":{"enum":[3]},"reads":{"type":"array"}}}""");

        var call = first["reply"]!["toolCalls"]![0]!;

        var authored = Reads[0].Copy();

        authored["metamagic"] = new JsonObject
        {
            ["version"] = 3, ["reads"] = new JsonArray(Reads[1].Copy(), Reads[2].Copy())
        };

        call["arguments"] = authored;

        bool Passes() => Chain.InspectArm(raw, "sequence", Marker, Key,
            id => receipts.Single(r => r!["receiptId"].Text() == id)!.AsObject()).Checks.All(pair => pair.Value.Flag());

        Assert.True(Passes());

        authored["metamagic"]!["reads"]![1]!["startLine"] = 2;

        Assert.False(Passes());

        authored["metamagic"]!["reads"]![1]!["startLine"] = 1;

        raw["callbackLogs"] = Logs(receipts, revision: "other", fingerprint: fingerprint, nodes: ["read1", "read2"]);

        Assert.False(Passes());

        raw["callbackLogs"] = Logs(receipts, revision: Manifest.Revision(manifest));

        Assert.False(Passes());
    }

    [Fact]
    public void ChangedNativeArgumentsAreReportedAsAnEvaluationBreach()
    {
        var raw = Evidence("ordinary", Receipts());

        var events = raw["hostEvents"]!.AsArray();

        events[0]!["toolCall"]!["argumentsJson"] = Wire.Compact(Arg("docs/other.txt"));

        var issue = Assert.Throws<InvalidDataException>(() => NativeReads(events, new JsonObject(), Reads,
            ["READY", "SECOND", Marker], missing: false, strict: true));

        Assert.Equal("nativeArguments", issue.Message);
    }

    [Theory]
    [InlineData("ordinary", 4)]
    [InlineData("batch", 2)]
    [InlineData("chain-v2", 2)]
    public void ReconcilesActorNativeAndPersistedEvidenceIndependently(string mode, int sends)
    {
        Assert.Equal(Fingerprint, Chain.PlanFingerprint(Reads));

        var receipts = Receipts();

        var raw = Evidence(mode, receipts);

        (JsonObject Checks, JsonObject Costs) Inspect() => Chain.InspectArm(raw, mode, Marker, Key,
            id => receipts.Single(r => r!["receiptId"].Text() == id)!.AsObject());

        var (checks, costs) = Inspect();

        Assert.All(checks, check => Assert.True(check.Value.Flag(), check.Key));

        Assert.Equal(sends, costs["forwarded"].Number());

        Assert.DoesNotContain("PRIVATE", costs.ToJsonString());

        var physical = raw["physicalSends"]!.AsArray();

        physical[0]!["markerPresent"] = true;

        physical[0]!["reply"]!["content"] = "narration";

        physical[^1]!["reply"]!["content"] = "altered";

        raw["sessionEntries"]![0]!["content"] = "wrong";

        physical[0]!["reply"]!["toolCalls"]![0]!["id"] = "wrong";

        var changed = Inspect().Checks;

        foreach (string check in new[] { "markerWithheldUntilThirdRead", "providerFinalAnswer", "actorCallsWithoutNarration", "actorCallIdsMatchHost", "persistedReadsAndAnswer" })
        {
            Assert.False(changed[check].Flag(), check);
        }
    }

    [Fact]
    public void ExtraAttemptInvalidatesCertificationWithoutLosingCostOrModelIdentity()
    {
        var receipts = Receipts();

        var raw = Evidence("chain-v2", receipts);

        var physical = raw["physicalSends"]!.AsArray();

        physical.Insert(1, physical[0]!.DeepClone());

        var (checks, costs) = Chain.InspectArm(raw, "chain-v2", Marker, Key, id => receipts.Single(r => r!["receiptId"].Text() == id)!.AsObject());

        Assert.False(checks["physicalSendSequence"].Flag());

        Assert.False(checks["twoCertifiedLinks"].Flag());

        Assert.True(checks["providerModelIdentity"].Flag());

        Assert.True(checks["actorCallsWithoutNarration"].Flag());

        Assert.Equal(36, costs["totalTokens"].Number());

        Assert.Equal([0L, 0L, 3L], costs["sends"]!.AsArray().Select(s => s!["priorToolResults"].Number()));
    }

    [Fact]
    public void RetryLosesHostAlignmentAndUnknownCostsAreNeverZero()
    {
        var first = AttemptRow(0, []);

        first["status"] = 503;

        first["reply"]!["usage"] = null;

        var rows = new JsonArray(first, AttemptRow(3, []), new JsonObject
        {
            ["attempted"] = true, ["forwarded"] = false, ["error"] = "PRIVATE-ERROR"
        });

        var costs = SummarizeSends(rows, new JsonArray(Wire.Parse("""{"usage":{"totalTokens":12}}""")));

        Assert.DoesNotContain("PRIVATE", costs.ToJsonString());

        Assert.Equal(3, costs["attempted"].Number());

        Assert.Equal(2, costs["forwarded"].Number());

        Assert.Equal(12, costs["observedTotalTokens"].Number());

        Assert.Equal(2, costs["missingUsage"].Number());

        Assert.Null(costs["totalTokens"]);

        Assert.All(costs["sends"]!.AsArray(), send => Assert.Null(send!["hostUsage"]!["total"]));

        Assert.Equal("upstreamStatus", costs["sends"]![0]!["failure"].Text());

        Assert.Equal("transport", costs["sends"]![2]!["failure"].Text());
    }

    [Theory]
    [InlineData("ordinary", "0,1,2", false, null)]
    [InlineData("retained", "0,1,2", true, null)]
    [InlineData("guarded", "0,2", true, null)]
    [InlineData("ordinary", "0,2", false, "providerSequence")]
    [InlineData("guarded", "0,1,2", true, "providerSequence")]
    [InlineData("guarded", "0,2", false, "proposal")]
    public void SingleReadProofRequiresExpectedSequenceAndProposal(string mode, string order, bool proposal, string? expected)
    {
        var sends = new JsonArray(order.Split(',').Select(n => new JsonObject
        {
            ["prior_results"] = int.Parse(n), ["status"] = 200, ["proposal"] = n == "0" && proposal,
            ["reply_calls"] = n == "2" ? new JsonArray() : new JsonArray(n == "0" ? "ready" : "result")
        }).ToArray());

        Assert.Equal(expected, ReadProof.Evaluate(mode, sends));

        sends[0]!["leaked_marker"] = true;

        Assert.Equal("markerLeak", ReadProof.Evaluate(mode, sends));

        sends[0]!["status"] = 503;

        Assert.Equal("providerStatus", ReadProof.Evaluate(mode, sends));
    }
}
