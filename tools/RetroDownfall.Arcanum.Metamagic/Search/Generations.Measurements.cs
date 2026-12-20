using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Evaluation;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Generations
{
    private static readonly string[] Counters = ["calls", "tokens", "hits", "misses", "repeated", "elapsedMs"];

    private static readonly HashSet<string> Diagnostics =
    [
        "missingPrerequisite", "answerMismatch", "narrated", "transcriptMismatch", "requests", "refused", "inputTokens",
        "outputTokens", "cachedTokens", "declarationBytes", "hintBytes", "offeredRequests", "applicabilityUs", "authored",
        "absent", "rejected", "inputBound", "inputUnavailable", "guardPassed", "guardMiss", "consumed", "confirmed",
        "retired", "unknown", "retained", "notOffered", "zeroEligible", "declined", "fallback", "proposed", "lengthLimited",
        "observedTokens", "gradingMs", "answerEmbedded", "callbackProven"
    ];

    private static JsonObject Admit(JsonObject row, HashSet<string> runs)
    {
        Require(Exact(row, "run", "outcome", "offered", "breach", "diagnostics", "calls", "tokens", "hits", "misses", "repeated", "elapsedMs")
            && Identity(row["run"]) && Label(row["outcome"]) is "verified" or "failed" or "inconclusive" && Boolean(row["breach"])
            && (row["offered"] is null || Boolean(row["offered"])) && Count(row["calls"]) && Count(row["elapsedMs"])
            && Counters.All(k => row[k] is null || Count(row[k])), "observation");

        Require(runs.Add(row["run"].Text()), "reusedRun");

        Require(row["diagnostics"] is JsonObject details &&
            details.All(p => Diagnostics.Contains(p.Key) && (p.Value is null || Count(p.Value))), "diagnostics");

        Require(row["outcome"].Text() != "verified" || row["calls"].Number() > 0, "unobserved");

        return row.Copy();
    }

    internal static bool Incomplete(JsonObject row)
    {
        var details = Object(row["diagnostics"]);

        if (row["outcome"].Text() == "inconclusive" || row["offered"] is null || Counters.Any(k => row[k] is null)) return true;

        var hits = row["hits"].Number();

        return (hits > 0 && (!row["offered"].Flag() || row["outcome"].Text() != "verified" ||
                (details.ContainsKey("confirmed") && hits > (details["confirmed"]?.Number() ?? 0))))
            || (details.ContainsKey("requests") && details["requests"]?.Number() != row["calls"].Number())
            || (details.ContainsKey("observedTokens") && details["observedTokens"]?.Number() != row["tokens"].Number())
            || (details.ContainsKey("unknown") && details["unknown"]?.Number() != 0);
    }

    private static JsonObject Totals(IReadOnlyList<JsonObject> rows)
    {
        JsonObject totals = [];

        foreach (var key in Counters) totals[key] = Sum(rows.Select(r => r[key]));

        totals["assigned"] = rows.Count;

        totals["verified"] = rows.Count(r => r["outcome"].Text() == "verified");

        totals["failed"] = rows.Count(r => r["outcome"].Text() == "failed");

        totals["inconclusive"] = rows.Count(r => r["outcome"].Text() == "inconclusive");

        totals["p95Ms"] = P95(rows);

        totals["tokensPerAssigned"] = totals["tokens"]?.Number() / (double)rows.Count;

        return totals;
    }

    internal static JsonObject Block(JsonObject spec, int generation, string split, IEnumerable<JsonObject?> manifests,
        Func<JsonObject, JsonObject?, Func<bool>, JsonObject> observe, HashSet<string> runs, Func<bool> fence)
    {
        // A shared revision has one set of observations in this block only.
        Dictionary<string, JsonObject?> unique = [];

        foreach (var manifest in manifests) unique[Manifest.Revision(manifest)] = manifest;

        var revisions = unique.Keys.ToArray();

        var tasks = ArrayOf(spec[split]);

        var repeats = checked((int)spec["repeats"].Number());

        var assigned = checked(tasks.Count * repeats * revisions.Length);

        var groups = revisions.ToDictionary(key => key, _ => new List<JsonObject>());

        JsonArray rows = [], arms = [];

        for (int index = 0; index < tasks.Count; index++)
        {
            var task = Object(tasks[index]);

            for (int repeat = 0; repeat < repeats; repeat++)
            {
                for (int position = 0; position < revisions.Length; position++)
                {
                    var revision = revisions[(index + repeat) % 2 == 0 ? position : revisions.Length - 1 - position];

                    Search.Checkpoint(fence);

                    var raw = observe(task.Copy(), unique[revision]?.Copy(), fence);

                    Search.Checkpoint(fence);

                    var row = Admit(raw, runs);

                    row["revision"] = revision;

                    row["task"] = task["id"].Text();

                    row["repeat"] = repeat;

                    groups[revision].Add(row);

                    rows.Add((JsonNode)row);

                    if (row["breach"].Flag()) return Finish();
                }
            }
        }

        return Finish();

        JsonObject Finish()
        {
            foreach (var (revision, manifest) in unique)
            {
                if (groups[revision].Count == 0) continue;

                var totals = Totals(groups[revision]);

                totals["revision"] = revision;

                totals["manifest"] = manifest?.Copy();

                arms.Add((JsonNode)totals);
            }

            return new()
            {
                ["generation"] = generation, ["split"] = split, ["assigned"] = assigned, ["arms"] = arms, ["rows"] = rows
            };
        }
    }

    private static Dictionary<string, Cluster> Clusters(JsonObject[] rows) =>
        rows.GroupBy(r => r["task"].Text()).ToDictionary(g => g.Key, g => new Cluster(
            g.Average(r => r["outcome"].Text() == "verified" ? 1d : 0d),
            g.Average(r => (double)(r["tokens"]?.Number() ?? 0)), g.Average(r => (double)r["calls"].Number())));

    private static readonly string[] Priority =
        ["invariantBreach", "incomplete", "qualityRegression", "guardNeverHit", "costRegression", "noBenefit"];

    internal static JsonObject Compare(JsonObject spec, string split, JsonObject measurements, string incumbent, string candidate)
    {
        var rows = Objects(measurements["rows"]).ToArray();

        SortedSet<string> reasons = new(StringComparer.Ordinal);

        JsonObject scores = [];

        JsonObject Decision() => new()
        {
            ["generation"] = measurements["generation"].Number(), ["split"] = split, ["parent"] = incumbent, ["revision"] = candidate,
            ["decision"] = reasons.Count > 0 ? "reject" : "advance",
            ["reason"] = Priority.FirstOrDefault(reasons.Contains) ?? reasons.Min ?? "thresholdsMet",
            ["reasons"] = new JsonArray([.. reasons.Select(s => (JsonNode?)s)]), ["scores"] = scores
        };

        if (rows.Any(r => r["breach"].Flag()))
        {
            reasons.Add("invariantBreach");

            return Decision();
        }

        var kinds = Objects(spec[split]).ToDictionary(t => t["id"].Text(), t => t["kind"].Text());

        var strata = kinds.Values.Distinct().Order(StringComparer.Ordinal).ToArray();

        var alpha = Alpha(checked((int)spec["comparisons"].Number()), strata.Length);

        var arms = Objects(measurements["arms"]).ToDictionary(a => a["revision"].Text());

        var target = arms[candidate];

        var previous = arms[incumbent];

        var ordinary = Manifest.Revision(null);

        foreach (var group in strata.Prepend("overall"))
        {
            // Counterbalancing changes arm order. Pair by task and repeat before comparing outcomes.
            var sets = rows.Where(r => group == "overall" || kinds[r["task"].Text()] == group)
                .GroupBy(r => r["revision"].Text()).ToDictionary(g => g.Key,
                    g => g.OrderBy(r => r["task"].Text(), StringComparer.Ordinal).ThenBy(r => r["repeat"].Number()).ToArray());

            var current = sets[candidate];

            var clusters = Clusters(current);

            var after = Totals(current);

            JsonObject Test(string reference, string limits)
            {
                var before = sets[reference];

                Require(before.Length == current.Length, "unpaired");

                var test = Evaluation.Compare(Clusters(before), clusters, Totals(before), after, limits, alpha);

                if (test["decision"].Text() != "pass") reasons.Add(test["reason"].Text());

                for (int i = 0; i < before.Length; i++)
                {
                    Require(before[i]["task"].Text() == current[i]["task"].Text() && before[i]["repeat"].Number() == current[i]["repeat"].Number(), "unpaired");

                    if (before[i]["outcome"].Text() == "verified" && current[i]["outcome"].Text() == "failed")
                        reasons.Add("qualityRegression");
                }

                return test;
            }

            scores[group] = new JsonObject { ["ordinary"] = Test(ordinary, "ordinary"), ["incumbent"] = Test(incumbent, "incumbentLimits") };
        }

        if (rows.Any(Incomplete)) reasons.Add("incomplete");

        if (spec["selection"].Text() == VerifiedPilot)
        {
            // Pilot families have one assignment per arm. Keep out-of-range charges distinct from a small sample.
            long cap = Policy()["maxFamilyTokens"].Number();

            if (rows.Any(r => r["tokens"] is not { } cost || cost.Number() <= 0 || cost.Number() > cap)) reasons.Add("incomplete");
        }

        if (target["manifest"]!["plan"].Text() != "retained" && (target["hits"]?.Number() ?? 0) == 0) reasons.Add("guardNeverHit");

        if (previous["tokens"] is not null && target["tokens"] is not null)
        {
            var tokens = target["tokens"].Number() - previous["tokens"].Number();

            var calls = target["calls"].Number() - previous["calls"].Number();

            if (tokens > 0 || calls > 0) reasons.Add("costRegression");
            else if (tokens == 0 && calls == 0 && target["verified"].Number() <= previous["verified"].Number()) reasons.Add("noBenefit");
        }

        if (spec["pilot"].Flag()) reasons.Add("pilotOnly");

        return Decision();
    }
}
