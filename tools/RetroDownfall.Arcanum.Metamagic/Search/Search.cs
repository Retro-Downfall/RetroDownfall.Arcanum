using System.Text.Json.Nodes;
using RetroDownfall.Arcanum.Core.Intelligence;
using static RetroDownfall.Arcanum.Metamagic.Evaluation;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>The original six-arm search. Only the observer can see membership. Core compiles each offered edit.</summary>
internal static class Search
{
    private static readonly JsonObject Graphs = Object(Policy()["graphs"]);

    private static readonly JsonObject Data = CompileCatalogue();

    internal static string CoreDigest(string kind, JsonObject value) => Hash($"arcanum.metamagic.{kind}.v1\0{Compact(value)}");

    private static JsonObject CompileCatalogue()
    {
        var data = Contract("Metamagic.Search.v1.json");

        Require(Digest(data) == "1e66686c59bb7155e76f93f0e5b0fac83928f04a7e870cb09e07de504b88f112", "menuChanged");

        foreach (var (name, graph) in Object(data["graphs"]))
        {
            var harness = MetamagicHarness.Decode(Compact(graph));

            Require(harness.IsSuccess && harness.Value.Digest == Graphs[name].Text(), "uncompiledGraph");

            if (data["options"]![name] is not JsonObject options) continue;

            foreach (var (choice, patch) in options)
            {
                var edit = MetamagicPatch.Decode(Compact(patch));

                Require(edit.IsSuccess && edit.Value.ParentDigest == harness.Value.Digest, "staleParent");

                var next = harness.Value.Apply(edit.Value);

                // The intentionally invalid naked redirect is a negative control in the reviewed menu.
                Require(choice == "redirect" ? next.IsFailure : next.IsSuccess && next.Value.Digest == Graphs[choice].Text(), "invalidPatch");
            }
        }

        return data;
    }

    internal static JsonObject Catalogue() => Data.Copy();

    internal static JsonObject Menu(string parent, JsonArray feedback)
    {
        Require(Data["options"]![parent] is JsonObject, "terminalParent");

        Require(feedback.Count <= 4 && Objects(feedback).All(r => Exact(r, "choice", "decision") &&
            Label(r["choice"]) is { } choice && Data["graphs"]![choice] is not null &&
            Label(r["decision"]) is "pass" or "fail" or "inconclusive"), "feedback");

        return new()
        {
            ["version"] = 1, ["parent"] = Graphs[parent].Text(), ["graph"] = Data["graphs"]![parent]!.DeepClone(),
            ["choices"] = new JsonArray([.. Object(Data["options"]![parent]).Select(p => (JsonNode?)p.Key)]),
            ["feedback"] = feedback.DeepClone()
        };
    }

    internal static JsonObject Resolve(JsonObject request, string choice)
    {
        var parent = Object(Data["options"]).Select(p => p.Key).FirstOrDefault(p => Graphs[p].Text() == Label(request["parent"]));

        Require(parent is not null && Digest(request) == Digest(Menu(parent, ArrayOf(request["feedback"]))) &&
            Data["options"]![parent]![choice] is not null, "invalidProposal");

        Require(choice != "redirect", "missingGuard");

        return Object(Data["options"]![parent]![choice]).Copy();
    }

    internal static JsonObject Freeze(JsonObject search, JsonObject? validation = null, int rounds = 1)
    {
        Require(rounds is 1 or 2, "rounds");

        if (search["split"].Text() == "pilot") Require(validation is null && rounds == 1, "pilot");
        else
        {
            Require(search["split"].Text() == "search" && validation is not null && validation["split"].Text() == "validation" &&
                search["partitioned"].Flag() && new[] { "catalog", "policy", "environment", "cache", "partitioned" }
                    .All(k => JsonNode.DeepEquals(search[k], validation[k])), "partition");

            foreach (var key in Keys)
            {
                var members = Objects(search["tasks"]).Select(t => t[key].Text()).ToHashSet();

                Require(!Objects(validation["tasks"]).Any(t => members.Contains(t[key].Text())), "overlap");
            }
        }

        foreach (var plan in new[] { search, validation }.OfType<JsonObject>())
        {
            ValidatePlan(plan, Digest(plan));

            Require(plan["incumbent"].Text() == "baseline" && plan["candidate"].Text() == "combined", "policy");
        }

        return new()
        {
            ["version"] = 1, ["search"] = search.Copy(), ["validation"] = validation?.Copy(), ["rounds"] = rounds,
            ["menu"] = Digest(Data), ["selection"] = "one-champion-lower-saving-quality-digest-v1", ["comparisons"] = 3 * rounds + 1
        };
    }

    internal static JsonObject Proposal(JsonArray choices, int calls, long? tokens, string? usd)
    {
        Require(calls is 0 or 1 && tokens is null or >= 0, "proposalUsage");

        Money(usd);

        return new() { ["choices"] = choices.DeepClone(), ["calls"] = calls, ["tokens"] = tokens, ["usd"] = usd };
    }

    internal static JsonObject Fixture(JsonObject request) => Proposal(ArrayOf(request["choices"]), 0, 0, "0");

    internal static void Checkpoint(Func<bool> fence)
    {
        if (!fence()) throw new OperationCanceledException("lostOwnershipOrStopped");
    }

    private static List<string> Accept(JsonObject request, JsonObject reply, string parent, int generation, JsonArray rejected)
    {
        List<string> accepted = [];

        void Reject(string reason)
        {
            JsonObject item = new() { ["generation"] = generation, ["reason"] = reason };

            if (reason == "missingGuard") item["patch"] = CoreDigest("patch", Object(Data["options"]![parent]!["redirect"]));

            rejected.Add((JsonNode)item);
        }

        if (reply["tokens"] is null) Reject("missingProposalUsage");
        else if (reply["choices"] is not JsonArray choices || choices.Count > 4) Reject("invalidProposal");
        else if (choices.Count == 0) Reject(reply["invalid"]?.Flag() == true ? "invalidProposal" : "abstained");
        else
        {
            foreach (var value in choices)
            {
                var choice = Label(value);

                try
                {
                    Require(choice is not null, "invalidProposal");

                    Resolve(request, choice);

                    Require(!accepted.Contains(choice), "duplicateProposal");

                    accepted.Add(choice);
                }
                catch (InvalidDataException ex)
                {
                    Reject(ex.Message == "missingGuard" || ex.Message == "duplicateProposal" ? ex.Message : "invalidProposal");
                }
            }
        }

        return accepted;
    }

    internal static JsonObject Run(JsonObject spec, string pin, Func<JsonObject, JsonObject> propose,
        Func<JsonObject, int, (JsonArray Rows, JsonObject Holds, string? Price)> observe, Func<bool>? fence = null)
    {
        fence ??= static () => true;

        var frozen = Freeze(Object(spec["search"]), spec["validation"] as JsonObject, checked((int)spec["rounds"].Number()));

        Require(pin == Digest(spec) && pin == Digest(frozen), "experimentChanged");

        var parent = "baseline";

        JsonArray feedback = [], lineage = [], rejected = [], proposals = [], blocks = [], comparisons = [];

        HashSet<string> runs = [];

        List<decimal?> charges = [];

        JsonObject? EvaluateBlock(JsonObject plan, int generation, IEnumerable<string> options, string incumbent)
        {
            Checkpoint(fence);

            var anchor = Digest(plan);

            var (rows, controls, grading) = observe(plan, generation);

            Checkpoint(fence);

            Require(pin == Digest(spec) && anchor == Digest(plan), "experimentChanged");

            ValidateRows(plan, rows);

            var items = Objects(rows).ToArray();

            Require(items.All(r => runs.Add(r["run"].Text())), "reusedRun");

            var sends = items.SelectMany(r => Objects(r["sends"])).ToArray();

            var complete = items.All(r => r["reconciled"].Flag() && r["outcome"].Text() is not ("unattempted" or "inconclusive"));

            charges.Add(Money(grading));

            charges.Add(complete ? Charges(sends.Select(s => Money(s["usd"]))) : null);

            JsonObject block = new()
            {
                ["generation"] = generation, ["split"] = plan["split"].Text(), ["manifest"] = anchor,
                ["assigned"] = rows.Count, ["attempted"] = items.Count(r => r["outcome"].Text() != "unattempted"),
                ["calls"] = sends.Length, ["tokens"] = complete ? Sum(sends.Select(s => s["tokens"])) : null,
                ["observedTokens"] = sends.Sum(s => s["tokens"]?.Number() ?? 0), ["gradingUsd"] = grading, ["evaluationUsd"] = Price(charges[^1])
            };

            blocks.Add((JsonNode)block);

            List<JsonObject> passing = [];

            foreach (var choice in options)
            {
                // All comparisons use the very same assigned cells and runs.
                var comparison = plan.Copy();

                comparison["incumbent"] = incumbent;

                comparison["candidate"] = choice;

                var score = ScoreValidated(comparison, anchor, rows, controls, null, grading, checked((int)frozen["comparisons"].Number()));

                var overall = Object(score["overall"]);

                block["arms"] = overall["arms"]!.DeepClone();

                var decision = score["decision"].Text();

                var reasons = ArrayOf(score["reasons"]);

                if (choice is "combined" or "guarded" && block["arms"]![choice]!["hits"].Number() == 0)
                {
                    decision = "fail";

                    reasons.Add((JsonNode)"guardNeverHit");
                }

                JsonObject critical = [];

                foreach (var (key, value) in Object(score["critical"]))
                {
                    critical[key] = new JsonArray(value!["ordinary"]!.DeepClone(), value["incumbent"]!.DeepClone());
                }

                JsonObject item = new()
                {
                    ["generation"] = generation, ["split"] = plan["split"].Text(), ["choice"] = choice, ["parent"] = Graphs[incumbent].Text(),
                    ["patch"] = CoreDigest("patch", Resolve(Menu(incumbent, []), choice)), ["revision"] = Graphs[choice].Text(),
                    ["decision"] = decision, ["reasons"] = reasons.DeepClone(), ["ordinary"] = overall["ordinary"]!.DeepClone(),
                    ["incumbent"] = overall["incumbent"]!.DeepClone(), ["critical"] = critical
                };

                comparisons.Add((JsonNode)item);

                if (decision == "pass") passing.Add(item);
                else rejected.Add((JsonNode)new JsonObject { ["generation"] = generation, ["choice"] = choice, ["reason"] = reasons[^1].Text() });
            }

            var ranked = passing.OrderByDescending(x => x["ordinary"]!["lowerSaving"]!.GetValue<double>())
                .ThenByDescending(x => x["ordinary"]!["lowerCompletion"]!.GetValue<double>())
                .ThenBy(x => x["revision"].Text(), StringComparer.Ordinal).ToArray();

            foreach (var other in ranked.Skip(1))
            {
                rejected.Add((JsonNode)new JsonObject { ["generation"] = generation, ["choice"] = other["choice"].Text(), ["reason"] = "lowerRank" });
            }

            return ranked.FirstOrDefault();
        }

        JsonObject? champion = null;

        var search = Object(frozen["search"]);

        for (var generation = 1; generation <= frozen["rounds"].Number(); generation++)
        {
            Checkpoint(fence);

            var request = Menu(parent, feedback);

            var reply = propose(request.Copy());

            Checkpoint(fence);

            Require(pin == Digest(spec), "experimentChanged");

            Require(Count(reply["calls"]) && reply["calls"].Number() <= 1 && (reply["tokens"] is null || Count(reply["tokens"])), "proposalUsage");

            proposals.Add((JsonNode)new JsonObject
            {
                ["generation"] = generation, ["parent"] = Graphs[parent].Text(), ["calls"] = reply["calls"].Number(),
                ["tokens"] = reply["tokens"]?.Number(), ["usd"] = reply["usd"]?.DeepClone()
            });

            charges.Add(Money(reply["usd"]));

            var accepted = Accept(request, reply, parent, generation, rejected);

            if (accepted.Count == 0) break;

            var best = EvaluateBlock(search, generation, accepted, parent);

            if (best is null) break;

            champion = best;

            parent = best["choice"].Text();

            lineage.Add((JsonNode)parent);

            if (parent == "combined") break;

            feedback = new([.. Objects(comparisons).Where(c => c["generation"].Number() == generation)
                .Select(c => new JsonObject { ["choice"] = c["choice"].Text(), ["decision"] = c["decision"].Text() })]);
        }

        var shortlist = Digest(new JsonArray(pin, lineage.DeepClone(), champion?.DeepClone()));

        JsonObject? finalist = null;

        long? volume = null;

        if (champion is not null && frozen["validation"] is JsonObject validation)
        {
            var previous = lineage.Count > 1 ? lineage[^2].Text() : "baseline";

            var verified = EvaluateBlock(validation, blocks.Count + 1, [parent], previous);

            if (verified is not null)
            {
                finalist = new()
                {
                    ["choice"] = parent, ["graph"] = Data["graphs"]![parent]!.DeepClone(), ["parent"] = Graphs[previous].Text(),
                    ["revision"] = Graphs[parent].Text(), ["patch"] = verified["patch"].Text(), ["shortlist"] = shortlist,
                    ["environment"] = search["environment"]!.DeepClone(), ["workload"] = search["catalog"].Text(),
                    ["scoring"] = search["policy"].Text(), ["validation"] = blocks[^1]!["manifest"].Text()
                };

                volume = Volume(Object(blocks[^1]!["arms"]), parent, Charges(charges));
            }
        }

        Checkpoint(fence);

        Require(pin == Digest(spec), "experimentChanged");

        return new()
        {
            ["version"] = 1, ["experiment"] = pin, ["parent"] = parent, ["lineage"] = lineage, ["shortlist"] = shortlist,
            ["outcome"] = finalist is null ? "noSelection" : "inactive", ["finalist"] = finalist, ["proposals"] = proposals,
            ["comparisons"] = comparisons, ["blocks"] = blocks, ["rejections"] = rejected,
            ["proposalCalls"] = Objects(proposals).Sum(p => p["calls"].Number()), ["proposalTokens"] = Sum(Objects(proposals).Select(p => p["tokens"])),
            ["attempted"] = Objects(blocks).Sum(b => b["attempted"].Number()), ["evaluationCalls"] = Objects(blocks).Sum(b => b["calls"].Number()),
            ["evaluationTokens"] = Sum(Objects(blocks).Select(b => b["tokens"])), ["totalUsd"] = Price(Charges(charges)), ["breakEvenTasks"] = volume
        };
    }

    internal static JsonObject Handoff(JsonObject result, string receipt, JsonObject spec, string currentParent)
    {
        Require(Digest(result) == receipt && result["version"].Number() == 1 && result["experiment"].Text() == Digest(spec)
            && result["outcome"].Text() == "inactive", "invalidSeal");

        var candidate = Object(result["finalist"]);

        var choice = candidate["choice"].Text();

        var search = Object(spec["search"]);

        Require(candidate["parent"].Text() == currentParent && JsonNode.DeepEquals(candidate["graph"], Data["graphs"]![choice]) &&
            candidate["revision"].Text() == Graphs[choice].Text() && JsonNode.DeepEquals(candidate["environment"], search["environment"]) &&
            candidate["workload"].Text() == search["catalog"].Text() && candidate["validation"].Text() == Digest(spec["validation"]) &&
            candidate["scoring"].Text() == Digest(Policy()), "staleFinalist");

        return candidate.Copy();
    }
}
