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
    public void Sequence_exposes_only_bounded_counter_values_for_the_captured_attempt()
    {
        var receipts = Receipts();

        var raw = Evidence("chain-v2", receipts);

        const string counts = "0 1 0 1 1 0 2 2 0 0 0 0 0";

        JsonObject Row(string text) => new() { ["message"] = text, ["secret"] = "PRIVATE-LOG" };

        var row = Row($"Metamagic metrics {Id(2)} {counts}");

        JsonNode? Metrics(params JsonObject[] rows)
        {
            raw["metricLogs"] = new JsonArray(rows.Select(r => r.DeepClone()).ToArray());

            return Chain.InspectArm(raw, "sequence", Marker, Key,
                id => receipts.Single(r => r!["receiptId"].Text() == id)!.AsObject()).Costs["sequenceMetrics"];
        }

        var report = Assert.IsType<JsonObject>(Metrics(row));

        Assert.Equal(1, report["accepted"].Number());

        Assert.Equal(2, report["dispatched"].Number());

        Assert.Equal(2, report["exact"].Number());

        Assert.Equal(0, report["eof"].Number());

        Assert.DoesNotContain("PRIVATE", report.ToJsonString());

        Assert.DoesNotContain(Id(2), report.ToJsonString());

        Assert.Null(Metrics());

        Assert.Null(Metrics(row, row));

        Assert.Null(Metrics(Row($"Metamagic metrics {Id(3)} {counts}")));

        Assert.Null(Metrics(Row($"Metamagic metrics {Id(2)} -1 1 0 1 1 0 2 2 0 0 0 0 0")));

        Assert.Null(Metrics(Row($"Metamagic metrics {Id(2)} 0 1 0 1 1 0 2 2 1 0 0 0 0")));

        Assert.Null(Metrics(Row($"Metamagic metrics {Id(2)} {counts} PRIVATE")));

        Assert.Null(Metrics(Row($"Metamagic metrics {Id(2)} 0 1 1 1 1 0 2 2 0 0 0 0 0")));

        Assert.Null(Metrics(Row($"Metamagic metrics {Id(2)} 0 1 0 1 1 0 2 2 0 0 0 1 0")));

        var logs = raw["callbackLogs"]!.AsArray();

        logs[0]!["message"] = logs[0]!["message"].Text().Replace("|3 planComplete", "|2 planComplete");

        Assert.Null(Metrics(row));
    }

    [Theory]
    [InlineData(2, true, true)]
    [InlineData(3, true, false)]
    [InlineData(2, false, false)]
    public void Sequence_metrics_allow_one_paging_candidate_per_contiguous_read_run(
        int opportunities, bool contiguous, bool valid)
    {
        var raw = Evidence("ordinary", Receipts());

        for (int i = 0; i < 3; i++)
        {
            var call = raw["physicalSends"]![i]!["reply"]!["toolCalls"]![0]!;

            call["arguments"] = new JsonObject
            {
                ["relativePath"] = contiguous ? "docs/log.txt" : $"docs/log-{i}.txt",
                ["startLine"] = i * 100 + 1,
                ["endLine"] = i * 100 + 100,
            };

            raw["callbackLogs"]!.AsArray().Insert(0, new JsonObject
            {
                ["message"] = $"Metamagic callback {Id(i + 20)} fallback {Id(1)}|{Id(2)}|revision|{Id(3)}|{i + 1} noPlan"
            });
        }

        // One initial request example is possible independently of tool results.
        raw["metricLogs"] = new JsonArray(new JsonObject
        {
            ["message"] = $"Metamagic metrics {Id(2)} {opportunities} 3 3 0 0 0 0 0 0 0 0 0 0"
        });

        var (_, costs) = Chain.InspectArm(raw, "sequence", Marker, Key, _ => throw new InvalidDataException());

        Assert.Equal(valid, costs["sequenceMetrics"] is JsonObject);
    }

    [Theory]
    [InlineData("list_directory", "search_workspace", true)]
    [InlineData("search_workspace", "list_directory", false)]
    [InlineData("write_file", "search_workspace", false)]
    public void Sequence_metrics_count_only_eligible_discovery_batches(string first, string last, bool valid)
    {
        var raw = Evidence("batch", Receipts());

        var calls = raw["physicalSends"]![0]!["reply"]!["toolCalls"]!.AsArray();

        calls.RemoveAt(2);

        calls[0]!["name"] = first;

        calls[1]!["name"] = last;

        raw["callbackLogs"] = new JsonArray(new JsonObject
        {
            ["message"] = $"Metamagic callback {Id(20)} fallback {Id(1)}|{Id(2)}|revision|{Id(3)}|1 noPlan"
        });

        raw["metricLogs"] = new JsonArray(new JsonObject
        {
            ["message"] = $"Metamagic metrics {Id(2)} 2 0 0 0 0 0 0 0 0 0 1 0 0"
        });

        var (_, costs) = Chain.InspectArm(raw, "sequence", Marker, Key, _ => throw new InvalidDataException());

        Assert.Equal(valid, costs["sequenceMetrics"] is JsonObject);
    }

    [Theory]
    [InlineData(false, 3, 0)]
    [InlineData(true, 2, 1)]
    public void Sequence_diagnostics_distinguish_unbound_proposals_from_absent_plans(bool unbound, int missing, int proposed)
    {
        var raw = Evidence("ordinary", Receipts());

        if (unbound) raw["physicalSends"]![0]!["reply"]!["toolCalls"]![0]!["arguments"] = Chain.Plan(Reads);

        for (int i = 1; i <= 3; i++)
            raw["callbackLogs"]!.AsArray().Insert(0, new JsonObject
            {
                ["message"] = $"Metamagic callback {Id(i + 20)} fallback {Id(1)}|{Id(2)}|revision|{Id(3)}|{i} noPlan"
            });

        raw["metricLogs"] = new JsonArray(new JsonObject
        {
            ["message"] = $"Metamagic metrics {Id(2)} 0 3 {missing} {proposed} 0 0 0 0 0 0 0 0 0"
        });

        var (_, costs) = Chain.InspectArm(raw, "sequence", Marker, Key, _ => throw new InvalidDataException());

        var report = Assert.IsType<JsonObject>(costs["sequenceMetrics"]);

        Assert.Equal(missing, report["noPlan"].Number());

        Assert.Equal(proposed, report["proposed"].Number());

        Assert.Equal(0, report["accepted"].Number());

        Assert.Equal(0, report["rejected"].Number());
    }

    private const string SequenceFingerprint = "43a57e43ccc1a97013a871af4062f1275c58eed575c3c5af82cb3067219fce1f";

    [Fact]
    public void Sequence_metrics_allow_five_confirmations_in_two_sends_without_granting_a_three_read_proof()
    {
        var receipts = Receipts();

        var raw = SequenceEvidence(receipts);

        var logs = raw["callbackLogs"]!.AsArray();

        var events = raw["hostEvents"]!.AsArray();

        var reads = raw["physicalSends"]![0]!["reply"]!["toolCalls"]![0]!["arguments"]!["metamagic"]!["reads"]!.AsArray();

        string revision = logs[0]!["message"].Text().Split('|')[2];

        for (int i = 2; i < 5; i++)
        {
            reads.Add(Arg($"docs/next{i}.txt"));

            var id = Id(20 + i);

            logs.Insert(1, new JsonObject
            {
                ["message"] = $"Metamagic callback {id} register {Id(1)}|{Id(2)}|{revision}|{Id(3)}|{i + 1}|{Id(10 + i)}|{Id(39 + i)}|plan|action|tag"
            });

            logs.Insert(1, new JsonObject { ["message"] = $"Metamagic callback {id} confirmed {Id(40 + i)} seal" });

            var call = events[4]!.DeepClone();

            call["toolCall"]!["callId"] = "metamagic_" + Id(10 + i).Replace("-", "");

            events.Insert(6, call);
        }

        logs[0]!["message"] = logs[0]!["message"].Text().Replace("|3 planComplete", "|6 planComplete");

        raw["metricLogs"] = new JsonArray(new JsonObject { ["message"] = $"Metamagic metrics {Id(2)} 1 1 0 1 1 0 5 4 1 0 0 0 0" });

        var (checks, costs) = Chain.InspectArm(raw, "sequence", Marker, Key, _ => throw new InvalidDataException());

        Assert.False(checks["twoCertifiedLinks"].Flag());

        Assert.Equal(5, Assert.IsType<JsonObject>(costs["sequenceMetrics"])["dispatched"].Number());
    }

    private static JsonObject SequenceEvidence(JsonArray receipts)
    {
        var raw = Evidence("chain-v2", receipts);

        var manifest = Manifest.Extend(null, "plan:chain", "context:history", "prompt:sequence");

        raw["callbackLogs"] = Logs(receipts, revision: Manifest.Revision(manifest), fingerprint: SequenceFingerprint, nodes: ["read1", "read2"]);

        var first = raw["physicalSends"]![0]!;

        first["metamagicDeclaration"] = Wire.Parse("""{"properties":{"version":{"enum":[3]},"reads":{"type":"array"}}}""");

        var call = first["reply"]!["toolCalls"]![0]!;

        var authored = Reads[0].Copy();

        authored["metamagic"] = new JsonObject
        {
            ["version"] = 3, ["reads"] = new JsonArray(Reads[1].Copy(), Reads[2].Copy())
        };

        call["arguments"] = authored;

        return raw;
    }

    [Fact]
    public void CompactSequenceRequiresActorLiteralsAndBothNormalizedGraphLinks()
    {
        var receipts = Receipts();

        var raw = SequenceEvidence(receipts);

        var authored = raw["physicalSends"]![0]!["reply"]!["toolCalls"]![0]!["arguments"]!;

        var manifest = Manifest.Extend(null, "plan:chain", "context:history", "prompt:sequence");

        bool Passes() => Chain.InspectArm(raw, "sequence", Marker, Key,
            id => receipts.Single(r => r!["receiptId"].Text() == id)!.AsObject()).Checks.All(pair => pair.Value.Flag());

        Assert.True(Passes());

        authored["metamagic"]!["reads"]![1]!["startLine"] = 2;

        Assert.False(Passes());

        authored["metamagic"]!["reads"]![1]!["startLine"] = 1;

        raw["callbackLogs"] = Logs(receipts, revision: "other", fingerprint: SequenceFingerprint, nodes: ["read1", "read2"]);

        Assert.False(Passes());

        raw["callbackLogs"] = Logs(receipts, revision: Manifest.Revision(manifest));

        Assert.False(Passes());
    }

    private static JsonObject SequenceArm(string mode, int input, int elapsed)
    {
        var receipts = Receipts();

        var raw = mode == "ordinary" ? Evidence(mode, receipts) : SequenceEvidence(receipts);

        if (mode == "sequence")
            raw["metricLogs"] = new JsonArray(new JsonObject { ["message"] = $"Metamagic metrics {Id(2)} 0 1 0 1 1 0 2 2 0 0 0 0 0" });

        foreach (var send in raw["physicalSends"]!.AsArray())
        {
            send!["elapsedMilliseconds"] = 4;

            send["reply"]!["usage"] = new JsonObject
            {
                ["prompt_tokens"] = input, ["completion_tokens"] = 2, ["total_tokens"] = input + 2
            };
        }

        foreach (var frame in raw["hostEvents"]!.AsArray())
        {
            if (frame!["providerCall"] is JsonObject call)
                call["usage"] = new JsonObject { ["inputTokens"] = input, ["outputTokens"] = 2, ["totalTokens"] = input + 2 };
        }

        var (checks, costs) = Chain.InspectArm(raw, mode, Marker, Key,
            id => receipts.Single(r => r!["receiptId"].Text() == id)!.AsObject());

        Assert.All(checks, pair => Assert.True(pair.Value.Flag(), pair.Key));

        return new JsonObject
        {
            ["mode"] = mode, ["providerVersion"] = "1.2.3", ["disposition"] = "passed",
            ["turnElapsedMilliseconds"] = elapsed, ["costs"] = costs, ["checks"] = checks
        };
    }

    [Theory]
    [InlineData(10, 60, 24, 40)]
    [InlineData(30, 120, -16, -20)]
    public void Sequence_comparison_reports_signed_total_costs_for_successful_paired_turns(
        int input, int elapsed, int tokens, int milliseconds)
    {
        var arms = new JsonArray(SequenceArm("ordinary", 10, 100), SequenceArm("sequence", input, elapsed));

        var comparison = Chain.Comparison(arms, inspection: false, sequence: true);

        var savings = Assert.IsType<JsonObject>(comparison["netSavings"]);

        Assert.Equal(2, savings["inferenceCalls"].Number());

        Assert.Equal(tokens, savings["tokens"].Number());

        Assert.Equal(milliseconds, savings["turnMilliseconds"].Number());

        Assert.DoesNotContain("PRIVATE", comparison.ToJsonString());
    }

    [Fact]
    public void Sequence_comparison_requires_the_baseline_and_every_send_to_be_matched()
    {
        var ordinary = SequenceArm("ordinary", 10, 100);

        var sequence = SequenceArm("sequence", 10, 60);

        void Unknown(params JsonObject[] arms)
        {
            var comparison = Chain.Comparison(new JsonArray(arms.Select(a => a.DeepClone()).ToArray()), false, true);

            Assert.True(comparison.ContainsKey("netSavings"));

            Assert.Null(comparison["netSavings"]);
        }

        Unknown(sequence);

        Unknown(ordinary, sequence, sequence);

        foreach (var mutation in new Action<JsonObject>[]
        {
            arm => arm["disposition"] = "inconclusive",
            arm => arm["providerVersion"] = "1.2.4",
            arm => arm["turnElapsedMilliseconds"] = null,
            arm => arm["costs"]!["sequenceMetrics"] = null,
            arm => arm["costs"]!["totalTokens"] = 0,
            arm => arm["costs"]!["sends"]![1]!["hostUsage"]!["total"] = null,
            arm => arm["costs"]!["sends"]![1]!["hostUsage"]!["input"] = 11,
            arm => arm["costs"]!["sends"]![0]!["elapsedMilliseconds"] = null,
            arm => arm["costs"]!["sends"]!.AsArray().Add(arm["costs"]!["sends"]![0]!.DeepClone())
        })
        {
            var copy = sequence.Copy();

            mutation(copy);

            Unknown(ordinary, copy);
        }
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
