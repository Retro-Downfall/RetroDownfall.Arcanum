using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Evaluation;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Read-policy generations. Only a frozen survivor can cross the search/validation boundary.</summary>
internal static partial class Generations
{
    private const int MaxChoices = 4;

    private const string VerifiedPilot = "paired-verified-first-pilot-v2";

    internal static readonly string[] Kinds = ["known", "dependent", "single", "judgment", "changed", "failed"];

    internal static JsonObject Freeze(JsonArray search, JsonArray validation, string environment, int rounds = 2, bool verifiedPilot = false)
    {
        Require(Identity(environment) && rounds is >= 1 and <= 4, "spec");

        HashSet<string> ids = [];

        HashSet<(string Kind, long Variant)> families = [];

        foreach (var split in new[] { search, validation })
        {
            Require(split.Count > 0, "emptySplit");

            foreach (var task in Objects(split))
            {
                Require(Exact(task, "id", "kind", "variant") && Identity(task["id"]) && Kinds.Contains(Label(task["kind"]))
                    && Count(task["variant"]) && task["variant"].Number() <= 1_000_000, "membership");

                Require(ids.Add(task["id"].Text()) && families.Add((task["kind"].Text(), task["variant"].Number())), "splitOverlap");
            }
        }

        var policy = Policy();

        var pilot = Math.Min(search.Count, validation.Count) < policy["families"].Number();

        Require(!verifiedPilot || pilot, "pilotOnly");

        return new()
        {
            ["version"] = 2, ["search"] = search.DeepClone(), ["validation"] = validation.DeepClone(), ["environment"] = environment,
            ["rounds"] = rounds, ["policy"] = Digest(policy), ["pilot"] = pilot, ["repeats"] = pilot ? 1 : policy["repeats"].Number(),
            ["comparisons"] = MaxChoices * rounds + 1, ["selection"] = verifiedPilot ? VerifiedPilot : "paired-lower-saving-quality-keep-parent-v2"
        };
    }

    private static void Reject(JsonArray rejected, long generation, string reason, string? revision = null)
    {
        JsonObject entry = new() { ["generation"] = generation, ["reason"] = reason };

        if (revision is not null) entry["revision"] = revision;

        rejected.Add((JsonNode)entry);
    }

    private static (JsonObject Proposal, Dictionary<string, JsonObject> Candidates) Options(JsonObject reply,
        JsonObject? parent, int generation, JsonArray rejected)
    {
        Require(Count(reply["calls"]) && reply.ContainsKey("tokens") && reply.ContainsKey("usd") &&
            (reply["tokens"] is null || Count(reply["tokens"])), "proposalUsage");

        Money(reply["usd"]);

        var choices = reply["choices"] as JsonArray;

        var invalid = (reply.ContainsKey("invalid") && (!Boolean(reply["invalid"]) || reply["invalid"].Flag())) ||
            choices is null || choices.Count > MaxChoices ||
            reply.Any(p => p.Key is not ("choices" or "calls" or "tokens" or "usd" or "invalid"));

        JsonArray edits = [];

        JsonObject proposal = new()
        {
            ["choices"] = edits, ["calls"] = reply["calls"].Number(), ["tokens"] = reply["tokens"]?.Number(),
            ["usd"] = reply["usd"]?.DeepClone(), ["invalid"] = invalid
        };

        Dictionary<string, JsonObject> accepted = [];

        if (invalid || choices is null || choices.Count == 0 || reply["tokens"] is null)
        {
            Reject(rejected, generation, reply["tokens"] is null ? "missingProposalUsage" : invalid ? "invalidProposal" : "abstained");

            return (proposal, accepted);
        }

        foreach (var value in choices)
        {
            try
            {
                var operations = ArrayOf(value);

                Require(operations.All(v => Label(v) is not null), "invalidPatch");

                var candidate = Manifest.Extend(parent, [.. operations.Select(Wire.Text)]);

                var revision = Manifest.Revision(candidate);

                edits.Add(operations.DeepClone());

                if (!accepted.TryAdd(revision, candidate)) Reject(rejected, generation, "duplicateProposal", revision);
            }
            catch (InvalidDataException)
            {
                // Replay retains the rejection and never persists unrecognized model text.
                Reject(rejected, generation, "invalidPatch");

                edits.Add((JsonNode)new JsonArray());
            }
        }

        return (proposal, accepted);
    }

    private static readonly string[] FeedbackCounters = ["verified", "failed", "calls", "tokens", "hits", "misses", "repeated"];

    private static JsonArray Feedback(JsonObject block, JsonObject[] comparisons)
    {
        var details = comparisons.ToDictionary(c => c["revision"].Text());

        JsonArray result = [];

        foreach (var arm in Objects(block["arms"]))
        {
            var revision = arm["revision"].Text();

            var score = details.GetValueOrDefault(revision);

            JsonObject projected = new()
            {
                ["revision"] = revision, ["manifest"] = arm["manifest"]?.DeepClone(),
                ["decision"] = score?["decision"].Text() ?? "keep", ["reason"] = score?["reason"].Text() ?? "control"
            };

            foreach (var key in FeedbackCounters)
                projected[key] = arm[key] is null ? null : Math.Min(arm[key].Number(), int.MaxValue);

            result.Add((JsonNode)projected);
        }

        return result;
    }

    private static bool Has(JsonObject score, string reason) => ArrayOf(score["reasons"]).Any(r => r.Text() == reason);

    private static JsonObject? Winner(JsonObject spec, JsonObject block, JsonObject[] comparisons)
    {
        static double Lower(JsonObject score, string key) => score["scores"]!["overall"]!["ordinary"]![key]!.GetValue<double>();

        var best = comparisons.Where(c => c["decision"].Text() == "advance")
            .OrderByDescending(c => Lower(c, "lowerSaving")).ThenByDescending(c => Lower(c, "lowerCompletion"))
            .ThenBy(c => c["revision"].Text(), StringComparer.Ordinal).FirstOrDefault();

        if (best is not null || !spec["pilot"].Flag()) return best;

        // A small experiment can explore a follow-up. This route cannot produce an inactive finalist.
        var arms = Objects(block["arms"]).ToDictionary(a => a["revision"].Text());

        JsonObject Arm(JsonObject score) => arms[score["revision"].Text()];

        if (spec["selection"].Text() == VerifiedPilot)
        {
            // A breach can stop observation before every arm has even begun.
            if (comparisons.Any(c => Has(c, "invariantBreach") || Has(c, "incomplete"))) return null;

            // The pilot has too few families for confidence bounds. Require a real hit and protect completed tasks.
            var next = comparisons.Where(c => Arm(c)["manifest"]!["plan"].Text() != "retained"
                    && (Arm(c)["hits"]?.Number() ?? 0) > 0 && ArrayOf(c["reasons"]).All(r =>
                        r.Text() is "insufficientEvidence" or "sampleOrRange" or "underpowered" or "pilotOnly"))
                .OrderByDescending(c => Arm(c)["verified"].Number()).ThenBy(c => Arm(c)["tokens"].Number())
                .ThenBy(c => Arm(c)["calls"].Number()).ThenBy(c => c["revision"].Text(), StringComparer.Ordinal).FirstOrDefault();

            if (next is not null) next["decision"] = "explore";

            return next;
        }

        // Replay the exploration order committed by earlier receipts.
        var chosen = comparisons.Where(c => !Has(c, "invariantBreach") && Arm(c)["manifest"]!["plan"].Text() != "retained"
                && Arm(c)["tokens"] is not null && (block["generation"].Number() == 1 ||
                !ArrayOf(c["reasons"]).Any(r => r.Text() is "incomplete" or "qualityRegression" or "costRegression" or "noBenefit")))
            .OrderBy(c => Arm(c)["tokens"].Number()).ThenBy(c => Arm(c)["calls"].Number())
            .ThenBy(c => c["revision"].Text(), StringComparer.Ordinal).FirstOrDefault();

        if (chosen is not null) chosen["decision"] = "explore";

        return chosen;
    }

    internal static JsonObject Run(JsonObject spec, string pin, Func<JsonObject, JsonObject> propose,
        Func<JsonObject, JsonObject?, Func<bool>, JsonObject> observe, Func<bool>? fence = null)
    {
        fence ??= static () => true;

        bool verifiedPilot = spec["selection"]?.ToString() == VerifiedPilot;

        var frozen = Freeze(ArrayOf(spec["search"]), ArrayOf(spec["validation"]), spec["environment"].Text(),
            checked((int)spec["rounds"].Number()), verifiedPilot);

        Require(pin == Digest(spec) && pin == Digest(frozen), "experimentChanged");

        var schema = Manifest.Extend(null, "plan:guarded");

        JsonArray blocks = [], proposals = [], comparisons = [], rejected = [], lineage = [], feedback = [];

        JsonObject? parent = null, probe = null, finalist = null;

        HashSet<string> runs = [];

        var stopped = false;

        for (int generation = 1; generation <= frozen["rounds"].Number(); generation++)
        {
            Search.Checkpoint(fence);

            JsonObject request = new()
            {
                ["version"] = 2, ["generation"] = generation, ["parent"] = Manifest.Revision(parent),
                ["manifest"] = parent?.Copy(), ["feedback"] = feedback
            };

            var reply = propose(request.Copy());

            Search.Checkpoint(fence);

            Require(pin == Digest(spec), "experimentChanged");

            var (proposal, candidates) = Options(reply, parent, generation, rejected);

            proposal["generation"] = generation;

            proposal["parent"] = request["parent"].Text();

            proposal["request"] = Digest(request);

            proposals.Add((JsonNode)proposal);

            if (candidates.Count == 0)
            {
                stopped = proposal["tokens"] is null;

                break;
            }

            var block = Block(frozen, generation, "search", [null, schema, parent, .. candidates.Values], observe, runs, fence);

            Require(pin == Digest(spec), "experimentChanged");

            blocks.Add((JsonNode)block);

            var scores = candidates.Keys.Select(k => Compare(frozen, "search", block, request["parent"].Text(), k)).ToArray();

            var winner = Winner(frozen, block, scores);

            foreach (var score in scores)
            {
                if (score != winner && score["decision"].Text() == "advance")
                {
                    score["decision"] = "reject";

                    score["reason"] = "lowerRank";
                }

                if (score["decision"].Text() != "advance") Reject(rejected, generation, score["reason"].Text(), score["revision"].Text());

                comparisons.Add((JsonNode)score);
            }

            if (winner is null)
            {
                stopped = scores.Any(s => Has(s, "invariantBreach") || Has(s, "incomplete"));

                // Only a fully billed, breach-free pilot may measure an unproductive scope-only probe.
                if (!verifiedPilot && frozen["pilot"].Flag() && parent is not null && Objects(block["rows"]).All(r => !r["breach"].Flag() && r["tokens"] is not null))
                {
                    probe = candidates.Values.FirstOrDefault(m =>
                        JsonNode.DeepEquals(ArrayOf(m["lineage"])[^1]!["operations"], new JsonArray("scope:knownPair")));

                    if (probe is not null) stopped = false;
                }

                break;
            }

            parent = candidates[winner["revision"].Text()];

            lineage.Add(parent.DeepClone());

            feedback = Feedback(block, scores);
        }

        var shortlist = Digest(new JsonArray(pin, lineage.DeepClone(), proposals.DeepClone(), comparisons.DeepClone(), probe?.Copy()));

        if (parent is not null && !stopped)
        {
            var previous = probe is not null ? parent : lineage.Count > 1 ? Object(lineage[^2]) : null;

            var target = probe ?? parent;

            var block = Block(frozen, proposals.Count + 1, "validation", [null, schema, previous, target], observe, runs, fence);

            blocks.Add((JsonNode)block);

            var verified = Compare(frozen, "validation", block, Manifest.Revision(previous), Manifest.Revision(target));

            comparisons.Add((JsonNode)verified);

            if (verified["decision"].Text() == "advance" && !frozen["pilot"].Flag())
            {
                finalist = new()
                {
                    ["manifest"] = parent, ["parent"] = verified["parent"].Text(), ["revision"] = verified["revision"].Text(),
                    ["patch"] = Manifest.Patch(parent), ["shortlist"] = shortlist, ["environment"] = frozen["environment"].Text(),
                    ["validation"] = Digest(frozen["validation"])
                };
            }
            else Reject(rejected, block["generation"].Number(), verified["reason"].Text(), verified["revision"].Text());
        }

        Search.Checkpoint(fence);

        Require(pin == Digest(spec), "experimentChanged");

        if (!frozen["pilot"].Flag()) CompactAssignments(blocks);

        var rows = Objects(blocks).SelectMany(b => Objects(b["rows"])).ToArray();

        var assigned = Objects(blocks).Sum(b => b["assigned"].Number());

        return new()
        {
            ["version"] = 2, ["experiment"] = pin, ["outcome"] = finalist is null ? "noSelection" : "inactive",
            ["lineage"] = lineage, ["shortlist"] = shortlist, ["finalist"] = finalist, ["blocks"] = blocks,
            ["proposals"] = proposals, ["comparisons"] = comparisons, ["rejections"] = rejected, ["assigned"] = assigned,
            ["attempted"] = rows.Length, ["proposalCalls"] = Objects(proposals).Sum(p => p["calls"].Number()),
            ["proposalTokens"] = Sum(Objects(proposals).Select(p => p["tokens"])), ["evaluationCalls"] = rows.Sum(r => r["calls"].Number()),
            ["evaluationTokens"] = assigned == rows.Length ? Sum(rows.Select(r => r["tokens"])) : null,
            ["observedTokens"] = rows.Sum(r => r["tokens"]?.Number() is > 0 ? r["tokens"].Number() : r["diagnostics"]!["observedTokens"]?.Number() ?? 0),
            ["gradingCalls"] = 0, ["gradingTokens"] = 0, ["gradingMs"] = Sum(rows.Select(r => r["diagnostics"]!["gradingMs"])),
            ["totalUsd"] = rows.Length > 0 ? null : Price(Charges(Objects(proposals).Select(p => Money(p["usd"]))))
        };
    }

    private static void CompactAssignments(JsonArray blocks)
    {
        // Commit each full schedule once. Every individual charge stays in order within the bounded owner receipt.
        foreach (var block in Objects(blocks))
        {
            JsonArray assignments = [];

            foreach (var row in Objects(block["rows"]))
            {
                assignments.Add((JsonNode)new JsonArray(row["task"].Text(), row["revision"].Text(), row["repeat"].Number(), row["run"].Text()));

                row.Remove("task");

                row.Remove("revision");

                row.Remove("repeat");
            }

            block["assignments"] = Digest(assignments);
        }
    }

    internal static JsonObject Replay(JsonObject result, string receipt, JsonObject spec)
    {
        Require(Digest(result) == receipt && result["version"].Number() == 2 && result["experiment"].Text() == Digest(spec), "invalidSeal");

        using var proposals = Objects(result["proposals"]).GetEnumerator();

        using var rows = Objects(result["blocks"]).SelectMany(b => Objects(b["rows"])).GetEnumerator();

        JsonObject Choose(JsonObject request)
        {
            Require(proposals.MoveNext() && proposals.Current["request"].Text() == Digest(request), "proposalMismatch");

            var proposal = proposals.Current.Copy();

            proposal.Remove("request");

            proposal.Remove("parent");

            proposal.Remove("generation");

            return proposal;
        }

        JsonObject Observe(JsonObject task, JsonObject? manifest, Func<bool> fence)
        {
            Require(rows.MoveNext(), "replay");

            var row = rows.Current;

            if (!spec["pilot"].Flag()) return row;

            var copy = row.Copy();

            copy.Remove("task");

            copy.Remove("revision");

            copy.Remove("repeat");

            return copy;
        }

        var rebuilt = Run(spec, Digest(spec), Choose, Observe);

        Require(!proposals.MoveNext() && !rows.MoveNext() && Digest(rebuilt) == receipt, "replayMismatch");

        return rebuilt;
    }

    internal static JsonObject Handoff(JsonObject result, string receipt, JsonObject spec, string currentParent)
    {
        Require(result["outcome"].Text() == "inactive" && result["finalist"]?["parent"].Text() == currentParent, "invalidSeal");

        return Object(Replay(result, receipt, spec)["finalist"]).Copy();
    }
}
