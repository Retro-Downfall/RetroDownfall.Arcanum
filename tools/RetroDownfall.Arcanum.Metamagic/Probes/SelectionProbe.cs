using System.Globalization;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Compare abstention, fixed traversal and a paid choice over two independent reads.</summary>
internal sealed class SelectionProbe : IProbe
{
    private const string Abstain = "selector-abstain-v2";

    private const string Fixed = "selector-fixed-v2";

    private const string Paid = "selector-fast-v2";

    internal static readonly string[] Modes = [Abstain, Fixed, Paid];

    private const string Question = "Metamagic selector. Two independent reads are eligible. Choose the shorter read first. " +
        "a: 2 lines. b: 1 lines. Return only JSON {\"id\":\"a\"}, {\"id\":\"b\"} or {\"id\":\"abstain\"}.";

    private const int DisplacedTokens = 4000, FallbackTokens = 2048;

    private static readonly string Fingerprint = Hash("""
        ["arcanum.metamagic.plan.v2.independent",["root","docs/ready.txt",1,1,[]],["b","docs/result.txt",1,2,[["root","readRangeCompleted"]]],["c","docs/third.txt",1,1,[["root","readRangeCompleted"]]]]
        """);

    private static string Revision(string mode) => mode switch
    {
        Abstain => "f907e09413560efb92ab21e9b170de78c184ef1dcc715fc9db026c924492e048",
        Fixed => "e5734f0f49ad11fcd36034130493d52c6da621723eb4713de8a78a832baafb92",
        Paid => "74d9dfd0bf9ce7d7e45a6734e81b5b57ab32a5af01e6ef8b275da7f13439565b",
        _ => throw new InvalidDataException("selectorMode"),
    };

    // Frozen training inputs. The actual cost of every observed fallback is still charged.
    internal static JsonObject Training => new()
    {
        ["displacedTokens"] = DisplacedTokens,
        ["fallbackTokens"] = FallbackTokens,
        ["fallbackBasis"] = "Synthetic 50% of the 4,091-token training continuation, rounded up.",
    };

    public int? Displaced => DisplacedTokens;

    public int? Fallback => FallbackTokens;

    public void Configure(JsonObject configuration, string model) => configuration["Arcanum"]!["fastModel"] = model;

    private static JsonObject LongRead()
    {
        var read = Transport.Arg("docs/result.txt");

        read["endLine"] = 2;

        return read;
    }

    private static JsonObject ShortRead() => Transport.Arg("docs/third.txt");

    private static JsonObject Proposal()
    {
        static JsonObject Node(string id, JsonObject args) => new()
        {
            ["id"] = id,
            ["requires"] = new JsonArray(new JsonObject { ["id"] = "root", ["when"] = "readRangeCompleted" }),
            ["action"] = new JsonObject { ["tool"] = "read_file", ["arguments"] = args },
        };

        var proposal = Transport.Arg("docs/ready.txt");

        proposal["metamagic"] = new JsonObject
        {
            ["version"] = 2,
            ["order"] = "independent",
            ["nodes"] = new JsonArray(Node("b", LongRead()), Node("c", ShortRead())),
        };

        return proposal;
    }

    public (Dictionary<string, string> Files, string Prompt) Fixture(string marker)
    {
        string[] parts = marker.Split(' ');

        Require(parts.Length == 2 && parts.All(s => s.Length != 0), "selectorMarker");

        var files = new Dictionary<string, string>
        {
            ["docs/ready.txt"] = "READY", ["docs/result.txt"] = "RESULT\n" + parts[0], ["docs/third.txt"] = parts[1],
        };

        string prompt = "Arcanum integration test. I created three harmless fixtures in this disposable workspace " +
            "and authorize you to read them. Test the read_file tool schema. After READY both other reads " +
            "are required and independent, in either order. Use the number of tool results to choose the " +
            "current step. Send ONLY a single tool call until you have all three results. No narration.\n" +
            "0 results — call read_file exactly once with ALL these arguments including metamagic: " + Compact(Proposal()) + "\n" +
            "1 result (READY) — call read_file exactly once with " + Compact(LongRead()) + "\n" +
            "2 results (READY and RESULT) — call read_file exactly once with " + Compact(ShortRead()) + "\n" +
            "3 results — return only the L code from docs/result.txt followed by one space and the R code " +
            "from docs/third.txt. If any step fails, report the failure. Never batch or repeat calls.";

        return (files, prompt);
    }

    public JsonObject Observe(JsonObject request, string marker)
    {
        string content = Compact(request);

        var observed = new JsonObject
        {
            ["markers"] = new JsonArray(marker.Split(' ').Select(m => (JsonNode)content.Contains(m, StringComparison.Ordinal)).ToArray()),
        };

        if (request["tools"] is JsonArray { Count: > 0 }) return observed;

        observed["selectorRequest"] = request.All(p => p.Key is "model" or "messages" or "temperature" or "response_format"
            or "reasoning_effort" or "stream" or "max_tokens" or "max_completion_tokens" or "keep_alive")
            && (!request.ContainsKey("stream") || JsonNode.DeepEquals(request["stream"], false))
            && (!request.ContainsKey("keep_alive") || JsonNode.DeepEquals(request["keep_alive"], -1))
            && request.ContainsKey("max_tokens") != request.ContainsKey("max_completion_tokens")
            && JsonNode.DeepEquals(request["messages"], new JsonArray(new JsonObject { ["role"] = "user", ["content"] = Question }))
            && JsonNode.DeepEquals(request["temperature"], 0) && request["reasoning_effort"]?.ToString() == "none"
            && JsonNode.DeepEquals(request["response_format"], new JsonObject { ["type"] = "json_object" })
            && JsonNode.DeepEquals(request["max_tokens"] ?? request["max_completion_tokens"], 32);

        return observed;
    }

    public void CaptureStages(JsonObject raw, JsonArray rows)
    {
        JsonArray Match(params string[] labels) => new(rows.Where(row => labels.Any(l =>
            row!["message"].Text().StartsWith($"Metamagic {l} ", StringComparison.Ordinal))).Select(row => row!.DeepClone()).ToArray());

        raw["selectionLogs"] = Match("selection");

        raw["stageLogs"] = Match("proposal", "boundary", "selection", "charge", "settlement", "handoff");
    }

    private static bool Known(string outcome) => outcome is "fixed" or "abstain" or "selected" or "declined" or "invalid"
        or "cancelled" or "timeout" or "stale" or "tie" or "unavailable" or "missingEstimate" or "uneconomic";

    private static void RootObservation(JsonObject raw, JsonObject costs)
    {
        var sends = raw["physicalSends"]!.AsArray();

        costs["offered"] = null;

        if (sends.FirstOrDefault() is JsonObject first && first.TryGetPropertyValue("metamagicDeclaration", out var declaration))
            costs["offered"] = Transport.SchemaAdvertisesV2(declaration)
                && JsonNode.DeepEquals(declaration?["properties"]?["order"]?["enum"], new JsonArray("independent"));

        costs["rootProposal"] = costs["rootEligible"] = costs["rootSettlement"] = null;

        costs["lengthLimitedSends"] = new JsonArray(Enumerable.Range(0, sends.Count)
            .Where(i => JsonNode.DeepEquals(sends[i]!["reply"]?["finishReasons"], new JsonArray("length")))
            .Select(i => (JsonNode)i).ToArray());

        var root = ProbeEvidence.Messages(raw["stageLogs"]).Where(r => r is [_, _, _, "0", ..]).ToArray();

        var proposals = root.Where(r => r[1] == "proposal").ToArray();

        if (proposals is not [[_, _, var attempt, _, var proposal]] || !Transport.ValidId(attempt) || root.Any(r => r[2] != attempt)
            || proposal is not ("authored" or "absent" or "rejected" or "retired" or "inputUnavailable" or "notOffered")) return;

        costs["rootProposal"] = proposal;

        if (root.Where(r => r[1] == "settlement").ToArray() is not [[_, _, _, _, var eligible, var outcome]]) return;

        if (eligible is "0" or "1" or "2") costs["rootEligible"] = eligible[0] - '0';

        if (Known(outcome) || outcome is "reserved" or "guardMiss" or "inputUnavailable" or "absent" or "notOffered"
            or "retired" or "unconfirmed" or "ineligible" or "receiptMismatch" or "contextLimit") costs["rootSettlement"] = outcome;
    }

    private sealed record Choice(string Attempt, string Outcome, bool ShorterFirst)
    {
        internal bool Reused => Outcome is "selected" or "fixed";
    }

    private static Choice ParseSelection(JsonObject raw, string mode, JsonObject costs)
    {
        string[][] logs = ProbeEvidence.Messages(raw["selectionLogs"]);

        Require(logs.Length == 1, "selectionCount");

        string[] fields = logs[0];

        Require(fields.Length == 11 && fields is ["Metamagic", "selection", _, "0", "2", ..] && Transport.ValidId(fields[2]), "selectionScope");

        string attempt = fields[2], outcome = fields[5];

        long[] values = fields[6..].Select(s => long.Parse(s, CultureInfo.InvariantCulture)).ToArray();

        long count = values[0], prompt = values[1], output = values[2], elapsed = values[3], bound = values[4];

        Require(Known(outcome) && elapsed >= 0, "selectionDisposition");

        costs["selection"] = outcome;

        costs["selectorMilliseconds"] = elapsed;

        costs["selectorBound"] = bound > 0 ? bound : null;

        var sends = raw["physicalSends"]!.AsArray();

        int[] positions = Enumerable.Range(0, sends.Count).Where(i => sends[i]!.AsObject().ContainsKey("selectorRequest")).ToArray();

        bool paid = mode == Paid;

        Require(count == (paid ? 1 : 0) && count == costs["selectorSends"].Number() && (paid ? positions is [1] : positions.Length == 0),
            "selectorAccounting");

        if (!paid)
        {
            Require(outcome == (mode == Abstain ? "abstain" : "fixed") && prompt <= 0 && output <= 0 && bound <= 0, "unpaidOutcome");

            return new(attempt, outcome, false);
        }

        var selector = sends[1]!;

        Require(selector["selectorRequest"].Yes() && JsonNode.DeepEquals(selector["markers"], new JsonArray(false, false))
            && selector["priorToolResults"].Number() == 0, "selectorDisclosure");

        var reply = selector["reply"]!;

        Require(reply["toolCalls"] is JsonArray { Count: 0 } && JsonNode.DeepEquals(reply["finishReasons"], new JsonArray("stop"))
            && JsonNode.DeepEquals(reply["modelNames"], new JsonArray(raw["model"].Text())), "selectorReply");

        var decision = Transport.UniqueJson(reply["content"].Text()).AsObject();

        string id = decision["id"].Text();

        Require(decision.Count == 1 && id is "a" or "b" or "abstain", "selectorShape");

        Require(outcome == (id == "abstain" ? "declined" : "selected"), "selectorDecision");

        var usage = Transport.UsageSummary(reply["usage"]);

        Require(prompt >= 0 && output is > 0 and <= 32 && prompt == usage["input"].Number() && output == usage["output"].Number()
            && checked(prompt + output) == usage["total"].Number(), "selectorUsage");

        Require(bound == checked(selector["requestBytes"].Number() + 256 + 32 + FallbackTokens) && bound < DisplacedTokens, "selectorBound");

        return new(attempt, outcome, id == "b");
    }

    private static void VerifyStages(JsonObject raw, string mode, Choice choice, JsonArray completions)
    {
        var rows = ProbeEvidence.Messages(raw["stageLogs"]);

        string attempt = choice.Attempt;

        List<string> expected =
        [
            $"proposal {attempt} 0 authored",
            $"boundary {attempt} 0 {raw["workId"].Text()} {Revision(mode)} {completions[0]!["modelCallId"].Text()}",
            raw["selectionLogs"]![0]!["message"].Text().Replace("\"", "")["Metamagic ".Length..],
        ];

        if (mode == Paid)
        {
            string call = rows[3][^1];

            Require(call.Length == 32 && call.All(char.IsAsciiHexDigitLower) && call.Any(c => c != '0')
                && completions.All(c => c!["modelCallId"].Text().Replace("-", "") != call), "selectorCharge");

            expected.Add($"charge {attempt} 0 {call}");
        }

        if (choice.Reused)
        {
            expected.AddRange([$"settlement {attempt} 0 2 reserved", $"handoff {attempt} 0 consumed",
                $"settlement {attempt} 1 1 reserved", $"handoff {attempt} 1 consumed", $"settlement {attempt} 2 0 planComplete"]);
        }
        else
        {
            expected.Add($"settlement {attempt} 0 2 {choice.Outcome}");

            for (int i = 1; i <= 2; i++)
                expected.AddRange([$"proposal {attempt} {i} absent", $"settlement {attempt} {i} 0 absent"]);
        }

        Require(rows.Select(row => string.Join(' ', row)).SequenceEqual(expected.Select(s => "Metamagic " + s)), "selectionStages");
    }

    private static void VerifyFallback(JsonObject raw, string mode, Choice choice, JsonArray completions, string[] calls)
    {
        var rows = ProbeEvidence.Messages(raw["callbackLogs"]);

        Require(rows.Length == 3 && !calls.Any(c => c.StartsWith("metamagic_", StringComparison.Ordinal)), "fallbackCount");

        var ids = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < rows.Length; i++)
        {
            string scope = $"{raw["workId"].Text()}|{choice.Attempt}|{Revision(mode)}|{completions[i]!["modelCallId"].Text()}|{i + 1}";

            Require(rows[i] is ["Metamagic", "callback", _, "fallback", _, _] && Transport.ValidId(rows[i][2]) && ids.Add(rows[i][2])
                && rows[i][4] == scope && rows[i][5] == (i == 0 ? choice.Outcome : "absent"), "fallbackLink");
        }
    }

    public (JsonObject Checks, JsonObject Costs) InspectArm(JsonObject raw, string mode, string marker, byte[] witness,
        Func<string, JsonObject> fetch)
    {
        var sends = raw["physicalSends"]!.AsArray();

        var completions = Transport.CompletedUsage(raw["hostEvents"]!.AsArray());

        var costs = Transport.SummarizeSends(sends, []);

        bool measured = sends.Count != 0 && sends.All(s => s!.AsObject().ContainsKey("markers"));

        static bool Selector(JsonNode? send) => send!.AsObject().ContainsKey("selectorRequest");

        int paid = sends.Count(s => Selector(s) && s!["forwarded"].Yes());

        costs["wizardCallbacksAvoided"] = costs["zeroInferenceIntervals"] = costs["selection"] = null;

        costs["selectorSends"] = measured ? paid : null;

        JsonObject checks = [];

        try
        {
            RootObservation(raw, costs);

            var choice = ParseSelection(raw, mode, costs);

            VerifyStages(raw, mode, choice, completions);

            costs["authored"] = 1;

            costs["absent"] = choice.Reused ? 0 : 2;

            costs["eligibleByRound"] = new JsonArray(2, choice.Reused ? 1 : 0, 0);

            costs["consumed"] = choice.Reused ? 2 : 0;

            var billed = costs["sends"]!.AsArray();

            if (paid == 1)
            {
                var selector = billed[1]!;

                selector["phase"] = "selector";

                var usage = selector["usage"]!.AsObject().Copy();

                usage["cached"] = usage["reasoning"] = null;

                selector["hostUsage"] = usage;

                selector["totalMatchesHost"] = true;
            }

            var actors = new JsonArray(sends.Where(s => !Selector(s)).Select(s => s!.DeepClone()).ToArray());

            var actorCosts = Transport.SummarizeSends(actors, completions)["sends"]!.AsArray();

            int index = 0;

            for (int i = 0; i < billed.Count; i++)
            {
                if (Selector(sends[i])) continue;

                billed[i] = actorCosts[index++]!.DeepClone();

                billed[i]!["phase"] = "wizard";
            }

            int[] expected = choice.Reused ? [0, 3] : [0, 1, 2, 3];

            checks["physicalSendSequence"] = actors.Select(a => checked((int)a!["priorToolResults"].Number())).SequenceEqual(expected)
                && billed.All(s => s!["failure"] == null && s["attempted"].Yes());

            checks["matchedUsage"] = billed.All(s => s!["totalMatchesHost"].Yes());

            checks["markerCustody"] = actors.Count == expected.Length && actors.Zip(expected)
                .All(pair => JsonNode.DeepEquals(pair.First!["markers"], new JsonArray(pair.Second >= 2, pair.Second == 3)));

            checks["offered"] = costs["offered"].Yes();

            JsonObject[][] expectedCalls = choice.Reused ? [[Proposal()]] : [[Proposal()], [LongRead()], [ShortRead()]];

            JsonObject[] reads = [Transport.Arg("docs/ready.txt"), choice.ShorterFirst ? ShortRead() : LongRead(),
                choice.ShorterFirst ? LongRead() : ShortRead()];

            var files = Fixture(marker).Files;

            string[] values = reads.Select(r => files[r["relativePath"].Text()]).ToArray();

            var (calls, results) = Transport.InspectReadTurn(raw, checks, actors, completions, reads, values, marker, expectedCalls, expected[..^1]);

            string work = raw["workId"].Text();

            Require(Transport.ValidId(work) && checks.All(p => p.Value.Yes()), "turnEvidence");

            if (choice.Reused)
            {
                var callbacks = Transport.ParseChain(raw["callbackLogs"]!.AsArray(), witness);

                Require(callbacks[0]!["attempt"].Text() == choice.Attempt && callbacks[0]!["revision"].Text() == Revision(mode), "selectionBinding");

                var receipts = new JsonArray(fetch(callbacks[0]!["predecessorReceipt"].Text()).Copy());

                foreach (var callback in callbacks) receipts.Add((JsonNode)fetch(callback!["successorReceipt"].Text()).Copy());

                Transport.VerifyReadReceipts(callbacks, witness, work, completions[0]!["modelCallId"].Text(), calls, results, receipts,
                    reads, Fingerprint, choice.ShorterFirst ? ["c", "b"] : ["b", "c"]);
            }
            else VerifyFallback(raw, mode, choice, completions, calls);

            checks["dispositionVerified"] = true;

            // A legal ID may still fail this fixture's independent ranking objective.
            if (paid == 1) checks["shorterReadFirst"] = choice.Outcome == "selected" && choice.ShorterFirst;

            costs["wizardCallbacksAvoided"] = choice.Reused ? 2 : 0;

            costs["zeroInferenceIntervals"] = choice.Reused ? 2 - paid : 0;
        }
        catch (Exception ex) when (ProbeEvidence.Missing(ex))
        {
            checks["dispositionVerified"] = false;

            costs["observationFailure"] = ex is InvalidDataException && ex.Message.Length is > 0 and <= 80
                && ex.Message.All(c => char.IsAsciiLetterOrDigit(c) || c == '.') ? ex.Message : "invalidEvidence";
        }

        return (checks, costs);
    }

    internal static JsonArray Comparison(JsonArray arms)
    {
        JsonArray result = [];

        foreach (var arm in arms)
        {
            var row = new JsonObject { ["mode"] = arm!["mode"].Text(), ["disposition"] = arm["disposition"].Text() };

            foreach (string key in new[] { "wizardCallbacksAvoided", "zeroInferenceIntervals", "selectorSends", "forwarded", "totalTokens" })
                row[key] = arm["costs"]![key]?.DeepClone();

            result.Add((JsonNode)row);
        }

        return result;
    }
}
