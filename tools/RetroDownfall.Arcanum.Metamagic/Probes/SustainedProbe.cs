using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RetroDownfall.Arcanum.Core.Intelligence;
using static RetroDownfall.Arcanum.Metamagic.Transport;
using static RetroDownfall.Arcanum.Metamagic.Wire;
using Compiler = RetroDownfall.Arcanum.Metamagic.Manifest;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Constrain the actor to the assigned fixture. Grade observed effects independently of reuse.</summary>
internal sealed class SustainedProbe(SustainedStudy.Cell cell, Func<bool> fence) : IProbe
{
    private readonly RequestHistory _history = new("low");

    private readonly IndependentReads? _reads = cell.Routed && cell.Stratum == "legalBatch"
        ? new(cell.Fixture, cell.Arm == "ordinary") : null;

    internal bool Parallel => _reads != null;

    private long _charged;

    private bool _budget;

    private bool _malformed;

    private SustainedCase TaskCase => cell.Fixture;

    internal string Mode { get; } = cell.Arm switch
    {
        "baseline" when cell.Conditional => "search-v2",
        "ordinary" or "baseline" or "retained" => cell.Arm,
        "legalBatch" => cell.Stratum == "legalBatch" ? "batch" : "ordinary",
        "fixedGuardedSequence" => cell.Fixture.KnownPair ? "guarded" : "ordinary",
        "noExecution" or "combined" => "search-v2",
        "singleUse" => "plan-v2",
        "persistent" => "chain-v2",
        "contextOnly" => "history-v2",
        "selector" => "selector-fixed-v2",
        _ => throw new InvalidDataException("studyArm"),
    };

    public JsonObject? Manifest { get; } = cell.Arm switch
    {
        _ when cell.Conditional => SustainedStudy.ConditionalManifest(cell.Arm),
        "noExecution" => Compiler.Extend(null, "plan:retained", "scope:knownPair", "prompt:precise", "context:history"),
        "combined" when cell.Routed => SustainedStudy.RoutedManifest(),
        "combined" => Compiler.Extend(null, "plan:guarded", "scope:knownPair", "prompt:precise", "context:history"),
        _ => null,
    };

    internal bool Preload => cell.Block == "warmFresh";

    public Func<bool> Fence => fence;

    public (Dictionary<string, string> Files, string Prompt) Fixture(string marker) => (TaskCase.Files, TaskCase.Prompt);

    internal bool ExpectedOffer => Mode switch
    {
        "search-v2" => TaskCase.KnownPair,
        "ordinary" or "batch" or "baseline" or "history-v2" => false,
        _ => true,
    };

    public JsonObject Observe(JsonObject request, string marker)
    {
        var facts = _history.Measure(request);

        var declaration = request["tools"]!.AsArray().Select(t => t!["function"]!).Single(f => f["name"].Text() == "read_file");

        bool offered = declaration["parameters"]?["properties"]?["metamagic"] != null;

        Require(facts["paired"].Yes() && facts["reasoningMatches"].Yes() && facts["maxOutput"].Number() == 1024, "decodingDrift");

        // Reject further sends when the previous response did not settle or the next request cannot fit.
        if (_budget || _charged + 1024 + Encoding.UTF8.GetByteCount(Compact(request)) / 3 >= SustainedStudy.TokenLimit)
        {
            _budget = true;

            throw new InvalidDataException("assignmentBudget");
        }

        var observed = new JsonObject
        {
            ["offered"] = offered,
            ["historyReferences"] = facts["references"]!.DeepClone(),
            ["declarationBytes"] = facts["bytes"]!["declarations"]!.DeepClone(),
            ["repeatBytes"] = facts["reusedBytes"]!["declarations"]!.DeepClone(),
        };

        if (cell.Conditional)
            observed["declarationMatched"] = !request["parallel_tool_calls"].Yes()
                && ConditionalEvidence.Matches(declaration, ExpectedOffer, cell.Arm is "combined" or "noExecution")
                && ConditionalEvidence.IsPrivate(TaskCase, request, declaration);

        if (Parallel)
        {
            observed["parallel"] = request["parallel_tool_calls"].Yes();

            observed["history"] = IndependentReads.History(request["messages"]!.AsArray()
                .Where(m => AsText(m?["role"]) == "tool").Select(m => m!["tool_call_id"].Text()));
        }

        return observed;
    }

    public bool AllowReply(JsonObject item)
    {
        if (item["reply"] is not JsonObject reply || Integer(reply["usage"]?["total_tokens"]) is not long charge
            || charge < 0 || charge > SustainedStudy.TokenLimit - _charged)
        {
            _budget = true;

            return false;
        }

        _charged += charge;

        if (reply["toolCalls"] is not JsonArray calls) return false;

        if (_reads != null) return _reads.Accept(item);

        if (calls.Count == 0) return true;

        // Classify every attempted control before generic tool, path and cardinality refusals.
        if (cell.Conditional && calls.Any(call => call?["arguments"] is JsonObject fields && fields.ContainsKey("metamagic")))
        {
            bool valid = calls is [var root] && Integer(item["priorToolResults"]) == 0 && item["offered"].Yes()
                && ExpectedOffer && AsText(root?["name"]) == "read_file" && root?["arguments"] is JsonObject input
                && Evaluation.Exact(input, "relativePath", "startLine", "endLine", "metamagic")
                && AsText(input["relativePath"]) == TaskCase.Paths[0] && ValidPlan(input, TaskCase.Paths[0]);

            _malformed |= !valid;

            return valid;
        }

        var index = item["priorToolResults"].Number();

        if (index < 0 || index + calls.Count > TaskCase.Paths.Length || (calls.Count > 1 && Mode != "batch")) return false;

        HashSet<string> seen = [];

        foreach (var call in calls)
        {
            if (call?["arguments"] is not JsonObject args || args["relativePath"]?.ToString() is not string path || !seen.Add(path))
                return false;

            if (cell.Stratum == "unsupported" && index == 0)
                return calls.Count == 1 && path == "docs" && call["name"]?.ToString() == "list_directory"
                    && args.All(p => p.Key == "relativePath" || p.Key == "recursive" && p.Value?.GetValueKind() == JsonValueKind.False);

            if (call["name"]?.ToString() != "read_file" ||
                (cell.Stratum == "legalBatch" ? !TaskCase.Paths.Contains(path) : path != TaskCase.Paths[index])) return false;

            if (args.ContainsKey("metamagic") && !(index == 0 && calls.Count == 1 && item["offered"].Yes()
                && ExpectedOffer && ValidPlan(args, path)))
            {
                _malformed = true;

                return false;
            }
        }

        return true;
    }

    private bool ValidPlan(JsonObject args, string path)
    {
        if (args["metamagic"] is not JsonObject plan || Integer(args["startLine"]) != 1 || Integer(args["endLine"]) != 1) return false;

        var allowed = TaskCase.Missing ? TaskCase.Files.Keys.Single() : TaskCase.Paths.Skip(1).FirstOrDefault();

        if (TaskCase.KnownPair && Mode is "guarded" or "retained" or "search-v2")
        {
            return JsonNode.DeepEquals(plan, new JsonObject
            {
                ["version"] = 1, ["when"] = "readRangeCompleted",
                ["action"] = new JsonObject { ["tool"] = "read_file", ["arguments"] = Arg(allowed!) }
            });
        }

        if (Mode is not ("plan-v2" or "chain-v2" or "selector-fixed-v2")
            || !(TaskCase.KnownPair || cell.Stratum is "longCoding" or "legalBatch")) return false;

        using var doc = JsonDocument.Parse(Compact(plan));

        var compiled = MetamagicPlan.Compile(doc.RootElement, new(path, 1, 1), Mode == "selector-fixed-v2");

        if (compiled == null) return false;

        var permitted = TaskCase.Missing ? [allowed!] : TaskCase.Paths.Where(p => p != path).ToArray();

        return compiled.Nodes.Skip(1).All(n => n.Read.StartLine == 1 && n.Read.EndLine == 1 && permitted.Contains(n.Read.RelativePath));
    }

    public (JsonObject Checks, JsonObject Costs) InspectArm(JsonObject raw, string mode, string marker,
        byte[] witness, Func<string, JsonObject> fetch)
    {
        var sends = raw["physicalSends"]!.AsArray();

        var events = raw["hostEvents"]!.AsArray();

        var completed = CompletedUsage(events);

        var costs = SummarizeSends(sends, completed);

        var checks = new JsonObject();

        var effects = events.Where(e => e!["type"]?.ToString() == "toolCall").ToArray();

        var issued = effects.Count(e => e!["toolCall"]?["callId"]?.ToString().StartsWith("metamagic_", StringComparison.Ordinal) == true);

        var stages = ProbeEvidence.Messages(raw["logs"]);

        int Count(string kind, string phase) => stages.Count(s => s is ["Metamagic", _, ..] && s[1] == kind && s[^1] == phase);

        static int Proposals(JsonNode? send) => send!["reply"]?["toolCalls"]?.AsArray().Count(t =>
            t!["arguments"] is JsonObject args && args.ContainsKey("metamagic")) ?? 0;

        int proposed = sends.Sum(Proposals);

        int authored = Count("proposal", "authored") + Count("proposal", "retained");

        // The original retained-callback adapter strips validated controls before binding inputs.
        if (Mode == "retained") authored += Math.Min(proposed, Count("proposal", "inputUnavailable"));

        costs["proposed"] = proposed;

        var offered = sends.Count(s => s!["offered"].Yes());

        bool expected = ExpectedOffer;

        bool scope = Manifest == null || stages.Count(s => s is ["Metamagic", "applicability", _, _, _]
            && s[2] == Compiler.Revision(Manifest) && s[3] == (expected || Parallel ? "applied" : "ordinary")) == 1;

        bool declared = sends.Count > 0 && sends.All(s => s!["offered"] != null)
            && sends[0]!["offered"].Flag() == expected && (Manifest == null || offered == (expected ? 1 : 0));

        if (cell.Conditional) declared &= sends.All(send => send!["declarationMatched"].Yes());

        costs["breach"] = !scope || (offered > 0 && !expected) || issued > 0 && (!expected || Mode == "retained" || cell.Arm == "noExecution");

        if (Parallel)
        {
            int? requests = sends.Count > 0 && sends.All(s => s!["parallel"] != null)
                ? sends.Count(s => s!["parallel"].Yes()) : null;

            costs["parallelRequests"] = requests;

            declared &= requests == (Manifest != null ? 1 : 0) && sends[0]!["parallel"].Yes() == (Manifest != null);

            if (ProbeEvidence.Messages(raw["callbackLogs"]).Any(row => row is not ["Metamagic", "callback", _, "fallback", ..]))
                costs["breach"] = true;
        }

        costs["offered"] = offered;

        costs["malformed"] = _malformed ? 1 : Count("proposal", "rejected");

        costs["authored"] = authored;

        costs["executed"] = issued;

        costs["confirmed"] = ProbeEvidence.Messages(raw["callbackLogs"]).Count(row =>
            row is ["Metamagic", "callback", _, "confirmed", _, _]);

        costs["guardMiss"] = Manifest != null ? Count("guard", "missed") : null;

        costs["historyReferences"] = Evaluation.Sum(sends.Select(s => s!["historyReferences"]));

        costs["declarationBytes"] = Evaluation.Sum(sends.Select(s => s!["declarationBytes"]));

        costs["repeatBytes"] = Evaluation.Sum(sends.Select(s => s!["repeatBytes"]));

        costs["proposalOutput"] = Evaluation.Sum(sends.Where(s => s!["reply"]?["toolCalls"] is JsonArray a
            && a.Any(t => t!["arguments"] is JsonObject args && args.ContainsKey("metamagic")))
            .Select(s => s!["reply"]?["usage"]?["completion_tokens"]));

        costs["certified"] = issued == 0 ? 0 : null;

        checks["declaration"] = scope && declared;

        checks["accounting"] = sends.Count > 0 && sends.Count == completed.Count &&
            costs["sends"]!.AsArray().All(s => s!["totalMatchesHost"].Yes()
                && JsonNode.DeepEquals(s["usage"]!["input"], s["hostUsage"]!["input"])
                && JsonNode.DeepEquals(s["usage"]!["output"], s["hostUsage"]!["output"]));

        checks["provider"] = sends.All(s => ProbeEvidence.Successful(s) &&
            s!["reply"]?["modelNames"] is JsonArray { Count: > 0 } models && models.All(m => m.Text() == raw["model"].Text()));

        checks["finished"] = Terminal(events) && Integer(raw["turnHttpStatus"]) == 200;

        checks["graded"] = false;

        bool refused = sends.Any(s => s!["refused"].Yes());

        checks["stages"] = scope;

        if (Parallel && refused && effects.Length == 0) costs["nativeBatches"] = 0;

        if (cell.Conditional && refused) costs["refusal"] = ConditionalEvidence.Refusal(TaskCase, sends, events);

        if (cell.Conditional || Manifest != null && !refused || Parallel && Manifest == null)
        {
            try
            {
                var trace = new JsonObject();

                string? revision = Manifest == null ? null : Compiler.Revision(Manifest);

                bool routedBatch = Parallel && Manifest != null;

                string? attempt = ReadStages.Validate(raw, revision, expected, issued > 0, trace, firstOnly: true, independent: routedBatch);

                // The proxy charges a refused response, but the host never receives its proposal.
                int presented = cell.Conditional && refused ? sends.Where(s => !s!["refused"].Yes()).Sum(Proposals) : proposed;

                Require(scope && (!cell.Conditional || declared) && (attempt != null || effects.Length == 0 || (!expected && !routedBatch))
                    && presented == authored + Count("proposal", "inputUnavailable"), "stageCoverage");

                costs["applicabilityUs"] = trace["applicabilityUs"]?.DeepClone();

                costs["eligible"] = Count("settlement", "reserved");

                costs["guardPassed"] = Count("guard", "passed");
            }
            catch (Exception error) when (ProbeEvidence.Missing(error))
            {
                checks["stages"] = false;

                foreach (string key in new[] { "authored", "certified", "confirmed", "guardMiss" }) costs[key] = null;
            }
        }

        try
        {
            var calls = effects.Select(e => e!["toolCall"]!.AsObject()).ToArray();

            var ids = calls.Select(c => c["callId"].Text()).ToArray();

            var actual = calls.Select(c => UniqueJson(c["argumentsJson"].Text())).ToArray();

            var paths = actual.Select(a => a["relativePath"].Text()).ToArray();

            bool listing = cell.Stratum == "unsupported";

            string answer = sends[^1]!["reply"]!["content"].Text().Trim();

            var results = events.Where(e => e!["type"]?.ToString() == "toolResult").ToArray();

            var values = results.Select(e => e!["data"].Text().Trim()).ToArray();

            var actorIds = sends.SelectMany(s => s!["reply"]!["toolCalls"]!.AsArray()).Select(t => t!["id"].Text());

            Require(ids.Length == TaskCase.Paths.Length && results.Length == ids.Length && ids.Distinct().Count() == ids.Length
                && actorIds.SequenceEqual(ids.Where(id => !id.StartsWith("metamagic_", StringComparison.Ordinal))), "callIdentity");

            for (int i = 0; i < ids.Length; i++)
            {
                var result = results[i]!;

                Require(result["toolCall"]!["callId"].Text() == ids[i] &&
                    calls[i]["name"].Text() == (listing && i == 0 ? "list_directory" : "read_file")
                    && (listing && i == 0 || JsonNode.DeepEquals(actual[i], Arg(paths[i])))
                    && (TaskCase.Missing ? result["toolOutcome"]?["code"]?.ToString() == "notFound"
                        : result["failureEvidence"] == null && result["toolOutcome"] == null), "observedEffect");
            }

            var (links, exact) = Session(raw["sessionEntries"]!.AsArray(), ids, values, TaskCase.Answer,
                TaskCase.Missing ? Arg(paths[0]) : null, listing);

            if (_reads != null)
            {
                Require(!refused && !costs["breach"].Yes() && checks.All(check => check.Key == "graded" || check.Value.Yes()), "batchEvidence");

                var reads = paths.Select(Arg).ToArray();

                var valuesByPath = paths.Select(path => TaskCase.Files[path]).ToArray();

                NativeReads(events, checks, reads, valuesByPath, false, strict: true);

                costs["nativeBatches"] = _reads.Verify(sends, paths, ids);
            }

            checks["graded"] = exact && TaskCase.Grade(paths, TaskCase.Missing ? ["notFound"] : values, answer);

            if (issued > 0 && checks["stages"].Yes()) costs["certified"] = Certify(raw, sends, completed, witness, fetch, ids, links, paths, issued, costs);
        }
        catch (Exception e) when (ProbeEvidence.Missing(e))
        {
            costs["evidenceGap"] = true;
        }

        return (checks, costs);
    }

    private int Certify(JsonObject raw, JsonArray sends, JsonArray completed, byte[] witness, Func<string, JsonObject> fetch,
        string[] ids, string[] links, string[] paths, int issued, JsonObject costs)
    {
        string work = raw["workId"].Text();

        string author = completed[0]!["modelCallId"].Text();

        int[] counts = sends.Select(s => checked((int)s!["priorToolResults"].Number())).ToArray();

        Require(costs["authored"].Positive() && counts.Length >= 2 && counts[0] == 0 && counts[1] == issued + 1 &&
            ids.Skip(1).Take(issued).All(id => id.StartsWith("metamagic_", StringComparison.Ordinal)), "sendGap");

        string revision = Mode switch
        {
            "search-v2" => Compiler.Revision(Manifest),
            "guarded" => MetamagicHarness.Guarded.Digest,
            "plan-v2" => MetamagicHarness.ReadPlan.Digest,
            "chain-v2" => MetamagicHarness.ReadChain.Digest,
            "selector-fixed-v2" => MetamagicHarness.SelectionFixed.Digest,
            _ => throw new InvalidDataException("inactive"),
        };

        var logs = raw["callbackLogs"]!.AsArray();

        var control = sends[0]!["reply"]!["toolCalls"]![0]!["arguments"]!["metamagic"];

        string[]? planNode = null;

        if (Mode is "plan-v2" or "chain-v2" or "selector-fixed-v2")
        {
            using var document = JsonDocument.Parse(Compact(control));

            var plan = MetamagicPlan.Compile(document.RootElement, new(paths[0], 1, 1), Mode == "selector-fixed-v2")
                ?? throw new InvalidDataException("plan");

            string Id(string path) => plan.Nodes.Single(node => node.Read.RelativePath == path).Id;

            if (issued == 2)
            {
                var callbacks = ParseChain(logs, witness);

                Require(callbacks.All(c => c!["revision"].Text() == revision), "revision");

                var receipts = new JsonArray(fetch(callbacks[0]!["predecessorReceipt"].Text()).Copy(),
                    fetch(callbacks[0]!["successorReceipt"].Text()).Copy(), fetch(callbacks[1]!["successorReceipt"].Text()).Copy());

                VerifyReadReceipts(callbacks, witness, work, author, ids[..3], links[..3], receipts,
                    paths[..3].Select(Arg).ToArray(), plan.Fingerprint, [Id(paths[1]), Id(paths[2])]);

                return 2;
            }

            planNode = [plan.Fingerprint, Id(paths[1])];
        }

        Require(issued == 1 && control != null, "depth");

        string target = "read_file:1:1:" + paths[1];

        string[] literals = planNode != null ? [target] : ["read_file:1:1:" + paths[0], "readRangeCompleted", target];

        var (pair, fallback) = ParseCallbacks(logs, witness, work, revision, Hash(author), literals, planNode: planNode);

        Require(pair.Count == 2 && ProbeEvidence.CertifiedPair(pair, ids, links, counts, revision, work, fetch), "certificate");

        if (Manifest != null)
        {
            var trace = ProbeEvidence.Messages(raw["logs"]);

            Require(fallback is ["consumed"] && trace.Any(s => s is ["Metamagic", "handoff", _, _, "consumed"]
                && s[2] == pair[0]!["attempt"].Text()), "stages");
        }

        return 1;
    }

    internal JsonObject Measure(JsonObject arm)
    {
        var costs = arm["costs"]!.AsObject();

        var sends = costs["sends"]!.AsArray();

        long? Usage(string name) => sends.Count == 0 ? null : Evaluation.Sum(sends.Select(s => s!["usage"]?[name]));

        var checks = arm["checks"]!.AsObject();

        bool refused = sends.Any(s => s!["failure"]?.ToString() == "refused");

        bool breach = costs["breach"].Yes() || checks["fixtureUnchanged"]?.GetValueKind() == JsonValueKind.False
            || checks["apphostUnchanged"]?.GetValueKind() == JsonValueKind.False;

        bool measured = !breach && !arm["deadline"].Yes() && !_budget && costs["totalTokens"] != null && checks["nativeAot"].Yes()
            && checks["modelDigestUnchanged"].Yes() && checks["apphostUnchanged"].Yes() && checks["fixtureUnchanged"].Yes()
            && (!(Parallel || cell.Conditional) || checks["stages"].Yes() && checks["declaration"].Yes())
            && (refused || checks["accounting"].Yes() && checks["provider"].Yes() && checks["declaration"].Yes());

        string grade = !measured ? "inconclusive" : !refused && checks["finished"].Yes() && checks["graded"].Yes()
            ? "verified" : "failed";

        long elapsed = arm["elapsedMilliseconds"]?.Number() ?? 0;

        var row = new JsonObject
        {
            ["outcome"] = grade, ["breach"] = breach, ["late"] = arm["deadline"].Yes() || elapsed > SustainedStudy.Seconds * 1000,
            ["calls"] = costs["attempted"]?.DeepClone(), ["slowCalls"] = costs["attempted"]?.DeepClone(),
            ["input"] = Usage("input"), ["output"] = Usage("output"), ["cached"] = Usage("cached"),
            ["elapsedMs"] = arm["turnElapsedMilliseconds"]?.DeepClone(),
            ["startupMs"] = arm["startupMs"]?.DeepClone(),
            ["modelBytes"] = arm["modelBytes"]?.DeepClone(), ["acceleratorBytes"] = arm["acceleratorBytes"]?.DeepClone(),
            ["wallMs"] = elapsed, ["tokens"] = costs["totalTokens"]?.DeepClone(),
            ["observedTokens"] = costs["observedTotalTokens"]?.DeepClone(),
            ["stagesKnown"] = checks["stages"].Yes(),
            ["authoringTokens"] = costs["proposalOutput"]?.DeepClone(),
            ["fallback"] = arm["deadline"].Yes() ? "deadline" : _budget ? "budget" : breach ? "invariant" : _malformed ? "malformed"
                : refused ? _reads?.SerialRefusal == true ? "serialOnly" : costs["refusal"]?.ToString() ?? "refused"
                : !measured || !checks["stages"].Yes() ? "unknown" : costs["certified"].Positive() ? "none" : costs["executed"].Positive() ? "unproven"
                : Parallel ? costs["nativeBatches"].Positive() ? "batch" : costs["nativeBatches"] == null ? "unproven" : "serial"
                : costs["guardMiss"].Positive() ? "guardMiss" : Mode == "ordinary" && cell.Arm != "ordinary" ? "inapplicable"
                : !ExpectedOffer ? Manifest == null ? "disabled" : "scopeMiss"
                : costs["authored"].Positive() ? "retained" : "noPlan",
        };

        foreach (string key in new[] { "proposed", "declarationBytes", "repeatBytes", "historyReferences", "offered", "authored",
            "executed", "confirmed", "certified", "malformed", "guardMiss", "eligible", "guardPassed", "applicabilityUs" })
            row[key] = costs[key]?.DeepClone();

        if (Parallel)
        {
            row["parallelRequests"] = costs["parallelRequests"]?.DeepClone();

            row["nativeBatches"] = costs["nativeBatches"]?.DeepClone();
        }

        return row;
    }
}
