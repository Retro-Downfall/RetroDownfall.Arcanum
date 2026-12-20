using System.Text.Json;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Transport
{
    internal static bool SchemaAdvertisesV2(JsonNode? declaration)
    {
        if (declaration is JsonArray array) return array.Any(SchemaAdvertisesV2);

        if (declaration is not JsonObject item) return false;

        var version = (item["properties"] as JsonObject)?["version"] as JsonObject;

        return Integer(version?["const"]) == 2 ||
            (version?["enum"] as JsonArray)?.Any(v => Integer(v) == 2) == true ||
            item.Any(field => SchemaAdvertisesV2(field.Value));
    }

    internal static JsonArray CompletedUsage(JsonArray events) => new(events.Select(frame => frame?["providerCall"])
        .Where(call => AsText(call?["phase"]) == "completed").Select(c => c!.DeepClone()).ToArray());

    internal static JsonArray Accounting(JsonArray events) => new(CompletedUsage(events).Select(call =>
    {
        var usage = call!["usage"];

        long? total = usage?["totalTokens"] is null
            ? Integer(usage?["inputTokens"]) + Integer(usage?["outputTokens"])
            : Integer(usage["totalTokens"]);

        return new JsonObject { ["ref"] = Hash(call["modelCallId"].Text()), ["total"] = total >= 0 ? total : null };
    }).ToArray());

    private static long? Count(JsonNode? node) => Integer(node) is { } n && n >= 0 ? n : null;

    internal static JsonObject UsageSummary(JsonNode? usage, bool host = false)
    {
        var values = usage as JsonObject;

        return new JsonObject
        {
            ["input"] = Count(values?[host ? "inputTokens" : "prompt_tokens"]),
            ["output"] = Count(values?[host ? "outputTokens" : "completion_tokens"]),
            ["total"] = Count(values?[host ? "totalTokens" : "total_tokens"]),
            ["cached"] = Count(host ? values?["cachedInputTokens"] : (values?["prompt_tokens_details"] as JsonObject)?["cached_tokens"]),
            ["reasoning"] = Count(host ? values?["reasoningTokens"] : (values?["completion_tokens_details"] as JsonObject)?["reasoning_tokens"])
        };
    }

    private static string? Failure(JsonNode send)
    {
        if (IsTrue(send["rejected"])) return "rejected";

        if (IsTrue(send["refused"])) return "refused";

        if (!IsTrue(send["forwarded"]) || send["error"] is not null) return "transport";

        if (Integer(send["status"]) != 200) return "upstreamStatus";

        return IsTrue(send["incomplete"]) || IsTrue(send["observationError"]) ? "incomplete" : null;
    }

    internal static JsonObject SummarizeSends(JsonArray sends, JsonArray completions)
    {
        // Positional correlation is invalid after a retry. Keep observed costs, never transfer
        // a later completion's host usage to the unsuccessful attempt.
        bool aligned = sends.Count == completions.Count && sends.All(s => Failure(s!) is null);

        var rows = new JsonArray();

        int missing = 0;

        long observed = 0;

        for (int i = 0; i < sends.Count; i++)
        {
            var send = sends[i]!;

            var usage = UsageSummary(send["reply"]?["usage"]);

            var host = UsageSummary(aligned ? completions[i]?["usage"] : null, true);

            long? a = Count(usage["total"]), b = Count(host["total"]), prior = Count(send["priorToolResults"]);

            var row = new JsonObject
            {
                ["attempted"] = IsTrue(send["attempted"]), ["forwarded"] = IsTrue(send["forwarded"]),
                ["priorToolResults"] = prior, ["status"] = Count(send["status"]), ["failure"] = Failure(send),
                ["elapsedMilliseconds"] = Count(send["elapsedMilliseconds"]), ["usage"] = usage,
                ["hostUsage"] = host, ["totalMatchesHost"] = a is null || b is null ? null : a == b
            };

            if (send["wire"] is { } wire)
            {
                row["attribution"] = wire.DeepClone();

                row["firstTokenMs"] = Count(send["firstTokenMs"]);

                row["phase"] = prior is null or 0 ? "initial" : prior == 5 ? "final" : "continuation";
            }

            if (a is null) missing++;
            else observed = checked(observed + a.Value);

            rows.Add((JsonNode)row);
        }

        return new JsonObject
        {
            ["attempted"] = rows.Count(r => IsTrue(r!["attempted"])), ["forwarded"] = rows.Count(r => IsTrue(r!["forwarded"])),
            ["rejected"] = rows.Count(r => AsText(r!["failure"]) == "rejected"), ["observedTotalTokens"] = observed,
            ["missingUsage"] = missing, ["totalTokens"] = rows.Count > 0 && missing == 0 ? observed : null,
            ["currencyCost"] = null, ["sends"] = rows
        };
    }

    internal static bool Terminal(JsonArray events) =>
        events.Count > 0 && AsText(events[^1]?["type"]) == "result" && events.Count(e => AsText(e?["type"]) == "result") == 1 &&
        events.All(e => AsText(e?["type"]) != "error");

    internal static string[] NativeReads(JsonArray events, JsonObject checks, JsonObject[] reads, string[] values, bool missing, bool strict = false)
    {
        var exchanges = events.Where(frame => AsText(frame?["type"]) is "toolCall" or "toolResult" or "toolError").ToArray();

        bool paired = exchanges.Length == 2 * reads.Length &&
            exchanges.Select((e, i) => AsText(e?["type"]) == (i % 2 == 0 ? "toolCall" : "toolResult")).All(valid => valid);

        checks["nativeExchanges"] = paired;

        if (strict) Require(paired, "nativeExchanges");

        string[] calls = paired ? new string[reads.Length] : [];

        for (int i = 0; i < reads.Length; i++)
        {
            bool valid = false;

            if (paired)
            {
                var call = exchanges[2 * i]?["toolCall"];

                var result = exchanges[2 * i + 1]!;

                calls[i] = AsText(call?["callId"]) ?? "";

                bool arguments = false;

                try
                {
                    arguments = AsText(call?["name"]) == "read_file" &&
                        JsonNode.DeepEquals(UniqueJson(call!["argumentsJson"].Text()), reads[i]);

                    valid = arguments && AsText(result["toolCall"]?["callId"]) == calls[i] && AsText(result["data"])?.Trim() == values[i] &&
                        (missing ? reads.Length == 1 && AsText(result["toolOutcome"]?["code"]) == "notFound"
                            : result["failureEvidence"] is null && result["toolOutcome"] is null);
                }
                catch (Exception error) when (error is JsonException or InvalidOperationException or InvalidDataException)
                {
                    valid = false;
                }

                if (strict)
                {
                    Require(arguments, "nativeArguments");

                    Require(valid, "nativeOutcome");
                }
            }

            checks[$"nativeRead{i + 1}"] = valid;
        }

        checks["nativeCallIdsUnique"] = paired && calls.All(c => c.Length > 0) && calls.Distinct().Count() == calls.Length;

        if (strict) Require(IsTrue(checks["nativeCallIdsUnique"]), "nativeCallIdentity");

        return calls;
    }

    internal static (string[] Results, bool Exact) Session(JsonArray entries, string[] calls, string[] values,
        string marker, JsonObject? missingRead = null, bool listing = false)
    {
        var history = entries.Reverse().ToArray();

        static bool Role(JsonNode? entry, string role) => string.Equals(AsText(entry?["role"]), role, StringComparison.OrdinalIgnoreCase);

        Require(calls.Length == values.Length && history.Length == 2 + 2 * calls.Length && Role(history[0], "user"), "sessionEntries");

        var replies = history.Where(e => Role(e, "assistant") && string.IsNullOrEmpty(AsText(e?["toolCallId"])) &&
            !(missingRead is not null && AsText(e?["toolName"]) == "read_file")).ToArray();

        Require(replies.Length == 1, "sessionReplyCount");

        var effects = history.Skip(1).Where(e => !ReferenceEquals(e, replies[0])).ToArray();

        var results = new string[calls.Length];

        for (int i = 0; i < calls.Length; i++)
        {
            var call = effects[2 * i]!;

            var result = effects[2 * i + 1]!;

            bool linked = AsText(call["toolCallId"]) == calls[i];

            // Missing-file probes release their native invocation before dispatch. The persisted call
            // may lack an execution ID, so bind its exact contents only after verifying actor and host.
            if (missingRead is not null && call["toolCallId"] is null)
            {
                const string prefix = "[ToolCall: read_file(";

                var text = call["content"].Text();

                linked = text.StartsWith(prefix, StringComparison.Ordinal) && text.EndsWith(")]", StringComparison.Ordinal) &&
                    JsonNode.DeepEquals(UniqueJson(text[prefix.Length..^2]), missingRead);
            }

            Require(Role(call, "assistant") && AsText(call["toolName"]) == (listing && i == 0 ? "list_directory" : "read_file") && linked &&
                Role(result, "system") && AsText(result["content"]) == $"[ToolResult: {values[i]}]", "sessionInteraction");

            results[i] = result["id"].Text();
        }

        return (results, AsText(replies[0]?["content"])?.Trim() == marker);
    }

    internal static (string[] Calls, string[] Results) InspectReadTurn(JsonObject raw, JsonObject checks,
        JsonArray sends, JsonArray completions, JsonObject[] reads, string[] values, string marker,
        JsonObject[][] expectedCalls, int[] indices, bool missing = false)
    {
        var events = raw["hostEvents"] as JsonArray ?? [];

        var replies = sends.Select(s => s?["reply"]).ToArray();

        var groups = replies.Select(r => r?["toolCalls"] as JsonArray ?? []).ToArray();

        bool authored = groups.Length == expectedCalls.Length + 1 && groups[^1].Count == 0 && replies[^1] is not null &&
            expectedCalls.Select((expected, i) => expected.Length == groups[i].Count &&
                groups[i].Select((call, j) => AsText(call?["name"]) == "read_file" &&
                    JsonNode.DeepEquals(call?["arguments"], expected[j])).All(ok => ok)).All(ok => ok);

        checks["modelAuthoredExpectedCalls"] = authored;

        checks["actorCallsWithoutNarration"] = replies.Length > 0 &&
            replies.SkipLast(1).All(r => AsText(r?["content"])?.Trim() == "");

        checks["providerFinalAnswer"] = replies.Length > 0 && AsText(replies[^1]?["content"])?.Trim() == marker;

        checks["providerModelIdentity"] = replies.Length > 0 && replies.All(r =>
            r?["modelNames"] is JsonArray { Count: > 0 } names &&
            names.All(m => string.Equals(AsText(m), raw["model"].Text(), StringComparison.OrdinalIgnoreCase)));

        var ids = completions.Select(c => AsText(c?["modelCallId"])).ToArray();

        checks["providerCompletions"] = ids.Length == sends.Count && ids.All(id => !string.IsNullOrEmpty(id)) &&
            ids.Distinct().Count() == ids.Length;

        checks["terminalResult"] = Integer(raw["turnHttpStatus"]) == 200 && Terminal(events);

        var calls = NativeReads(events, checks, reads, values, missing);

        checks["actorCallIdsMatchHost"] = authored && calls.Length == reads.Length &&
            groups.SelectMany(group => group).Select(call => AsText(call?["id"])).SequenceEqual(indices.Select(i => calls[i]));

        try
        {
            var unlinked = missing && IsTrue(checks["nativeRead1"]) && IsTrue(checks["actorCallIdsMatchHost"]);

            var (results, exact) = Session(raw["sessionEntries"] as JsonArray ?? [], calls, values, marker, unlinked ? reads[0] : null);

            checks["persistedReadsAndAnswer"] = exact;

            return (calls, results);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or InvalidOperationException)
        {
            checks["persistedReadsAndAnswer"] = false;

            return (calls, []);
        }
    }
}
