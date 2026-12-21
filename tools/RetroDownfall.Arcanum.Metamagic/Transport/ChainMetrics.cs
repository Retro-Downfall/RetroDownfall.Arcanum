using System.Globalization;
using System.Text.Json.Nodes;
using RetroDownfall.Arcanum.Core.Intelligence;
using static RetroDownfall.Arcanum.Metamagic.Transport;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Chain
{
    // Keep metrics outside the closed callback transcript. Neither a missing summary nor a failed
    // diagnostic lookup changes the outcome of the independently authenticated execution proof.
    private static async Task<JsonArray?> MetricLogsAsync(InstalledHost host, CancellationToken token)
    {
        try
        {
            var page = await PayloadAsync(host.Port, "/api/logs?search=Metamagic+metrics+&limit=2", host.Key, token, timeout: 10);

            return page["hasMore"] is JsonValue flag && flag.TryGetValue<bool>(out var more) && !more
                && page["entries"] is JsonArray entries ? (JsonArray)entries.DeepClone() : null;
        }
        catch (Exception error) when (!token.IsCancellationRequested && ReadFixture.CaptureFailure(error))
        {
            return null;
        }
    }

    private static JsonObject? SequenceMetrics(JsonObject raw, JsonArray sends)
    {
        if (raw["metricLogs"] is not JsonArray rows || rows is not [JsonObject row] ||
            AsText(row["message"]) is not { Length: <= 256 } message)
            return null;

        var fields = message.Split(' ');

        if (fields is not ["Metamagic", "metrics", var attempt, ..] || !ValidId(attempt) || fields.Length != 16)
            return null;

        string[] names = ["opportunities", "singleReads", "noPlan", "proposed", "accepted", "rejected", "dispatched",
            "exact", "eof", "guardMisses", "batches", "selections", "corrections"];

        var metrics = new JsonObject();

        for (int i = 0; i < names.Length; i++)
        {
            long limit = names[i] switch
            {
                "opportunities" => 2L * sends.Count + 1,
                "dispatched" or "exact" or "eof" or "guardMisses" => (MetamagicPlan.MaxDepth - 1L) * sends.Count,
                _ => sends.Count
            };

            if (!int.TryParse(fields[i + 3], NumberStyles.None, CultureInfo.InvariantCulture, out int count)
                || count < 0 || count > limit) return null;

            metrics[names[i]] = count;
        }

        int Value(string name) => metrics[name]!.GetValue<int>();

        try
        {
            var groups = sends.Select(s => s?["reply"]?["toolCalls"] as JsonArray).ToArray();

            static bool Proposed(JsonArray? calls) => calls?.Any(c => c?["arguments"] is JsonObject args &&
                args.Any(a => a.Key.Equals("metamagic", StringComparison.OrdinalIgnoreCase))) == true;

            var reads = groups.Where(g => g is [JsonObject call] && AsText(call["name"]) == "read_file").ToArray();

            int proposed = groups.Count(Proposed);

            int searches = groups.Count(g => g is [.., JsonObject last] && AsText(last["name"]) == "search_workspace"
                && g.All(call => AsText(call?["name"]) is "list_directory" or "search_workspace"));

            int paging = Math.Min(Value("noPlan") / 2, PossiblePagingRuns(groups));

            int dispatched = raw["hostEvents"]!.AsArray().Count(e => AsText(e?["type"]) == "toolCall" &&
                AsText(e?["toolCall"]?["callId"])?.StartsWith("metamagic_", StringComparison.Ordinal) == true);

            if (Value("singleReads") != reads.Length || Value("noPlan") > reads.Count(g => !Proposed(g)) ||
                Value("proposed") != proposed || Value("opportunities") > 2L * searches + paging + 1 ||
                Value("selections") > Math.Min(searches, 1) || Value("selections") * 2 > Value("opportunities") ||
                Value("accepted") + Value("rejected") > proposed || Value("dispatched") != dispatched ||
                dispatched > (MetamagicPlan.MaxDepth - 1L) * Value("accepted") ||
                Value("exact") + Value("eof") > dispatched || Value("batches") > groups.Count(g => g?.Count > 1) ||
                Value("corrections") > 1 || Value("corrections") > Value("rejected")) return null;

            return MatchesAttempt(raw, attempt, dispatched, Value("exact") + Value("eof"), Value("corrections")) ? metrics : null;
        }
        catch (Exception error) when (ProbeEvidence.Missing(error))
        {
            return null;
        }
    }

    // The wire bounds possible suggestions. Only the host knows whether both
    // native results were complete, current and eligible for projection.
    private static int PossiblePagingRuns(JsonArray?[] groups)
    {
        int count = 0;

        MetamagicLiteral? previous = null;

        bool counted = false;

        foreach (var group in groups)
        {
            if (group is not [JsonObject call] || AsText(call["name"]) != "read_file"
                || call["arguments"] is not JsonObject { Count: 3 } args
                || AsText(args["relativePath"]) is not { } path
                || Integer(args["startLine"]) is not { } start || Integer(args["endLine"]) is not { } end)
            {
                previous = null;

                counted = false;

                continue;
            }

            var current = new MetamagicLiteral(path, checked((int)start), checked((int)end));

            if (!counted && previous is not null && MetamagicReadPair.ContinuePaging(previous, current) is not null)
            {
                count++;

                counted = true;
            }

            previous = current;
        }

        return count;
    }

    private static bool MatchesAttempt(JsonObject raw, string attempt, int dispatched, int confirmations, int corrections)
    {
        var work = AsText(raw["workId"]);

        if (!ValidId(work) || raw["callbackLogs"] is not JsonArray { Count: > 0 and <= 200 } logs) return false;

        var seen = new HashSet<string>();

        string? pending = null, revision = null;

        int registrations = 0, confirmed = 0, round = 0;

        bool fallback = false;

        foreach (var parts in ProbeEvidence.Messages(logs))
        {
            if (parts is not ["Metamagic", "callback", var id, var verb, var detail, ..] || !ValidId(id)) return false;

            if (verb is "register" or "fallback")
            {
                var fields = detail.Split('|');

                if (pending is not null || !seen.Add(id) || fields.Length != (verb == "register" ? 10 : 5) ||
                    parts.Length != (verb == "register" ? 5 : 6) || fields[0] != work || fields[1] != attempt ||
                    fields[2].Length == 0 || fields[2] != (revision ??= fields[2])) return false;

                // Repair is another provider send in the same tool round. It cannot repeat a registration.
                if (fields[4] == (round + 1).ToString(CultureInfo.InvariantCulture)) round++;
                else if (fallback && verb == "fallback" && corrections > 0 &&
                    fields[4] == round.ToString(CultureInfo.InvariantCulture)) corrections--;
                else return false;

                fallback = verb == "fallback";

                if (verb == "register")
                {
                    pending = id;

                    registrations++;
                }
            }
            else if (pending == id && verb is "confirmed" or "retired")
            {
                pending = null;

                if (verb == "confirmed" && parts.Length == 6 && ValidId(detail)) confirmed++;
                else if (verb != "retired" || parts.Length != 5) return false;
            }
            else return false;
        }

        return pending is null && registrations >= dispatched && confirmed == confirmations;
    }

    // RunAsync supplies the same prompt, marker, pinned apphost and model to this pair. Only compare
    // complete turns. A confirmed callback is evidence of an action, never a cost estimate.
    private static JsonObject? NetSavings(JsonArray arms)
    {
        if (arms is not [JsonObject baseline, JsonObject sequence] || AsText(baseline["mode"]) != "ordinary" ||
            AsText(sequence["mode"]) != "sequence" || AsText(baseline["providerVersion"]) is not { Length: > 0 } version ||
            AsText(sequence["providerVersion"]) != version || sequence["costs"]?["sequenceMetrics"] is not JsonObject ||
            CompleteTurn(baseline) is not { } before || CompleteTurn(sequence) is not { } after) return null;

        return new JsonObject
        {
            ["inferenceCalls"] = before.Calls - after.Calls, ["tokens"] = before.Tokens - after.Tokens,
            ["turnMilliseconds"] = before.Elapsed - after.Elapsed
        };
    }

    private static (int Calls, long Tokens, long Elapsed)? CompleteTurn(JsonObject arm)
    {
        if (AsText(arm["disposition"]) != "passed" || arm["checks"] is not JsonObject checks ||
            !IsTrue(checks["providerCompletions"]) || !checks.All(check => IsTrue(check.Value)) ||
            Integer(arm["turnElapsedMilliseconds"]) is not (> 0 and var elapsed) ||
            arm["costs"] is not JsonObject costs || costs["sends"] is not JsonArray { Count: > 0 } sends ||
            Integer(costs["attempted"]) != sends.Count || Integer(costs["forwarded"]) != sends.Count ||
            Integer(costs["missingUsage"]) != 0 || Integer(costs["rejected"]) != 0) return null;

        long tokens = 0;

        foreach (var row in sends)
        {
            if (row is not JsonObject send || !IsTrue(send["attempted"]) || !IsTrue(send["forwarded"]) ||
                send["failure"] is not null || Integer(send["status"]) != 200 ||
                Integer(send["elapsedMilliseconds"]) is not (>= 0 and var duration) || duration > elapsed ||
                !IsTrue(send["totalMatchesHost"]) || send["usage"] is not JsonObject wire || send["hostUsage"] is not JsonObject host ||
                Integer(wire["total"]) is not (> 0 and var total) || Integer(host["total"]) != total ||
                Integer(wire["input"]) is not (>= 0 and var input) || Integer(host["input"]) != input ||
                Integer(wire["output"]) != total - input || input > total || Integer(host["output"]) != total - input ||
                total > long.MaxValue - tokens) return null;

            tokens += total;
        }

        return Integer(costs["totalTokens"]) == tokens && Integer(costs["observedTotalTokens"]) == tokens
            ? (sends.Count, tokens, elapsed) : null;
    }
}
