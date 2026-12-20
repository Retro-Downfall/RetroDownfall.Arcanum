using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Evaluation
{
    private static readonly string[] RequiredInvariants = ArrayOf(Rules["invariants"]).Select(Wire.Text).ToArray();

    internal static long? Sum(IEnumerable<JsonNode?> values)
    {
        long total = 0;

        foreach (var value in values)
        {
            if (value is null) return null;

            total = checked(total + value.Number());
        }

        return total;
    }

    internal static decimal? Charges(IEnumerable<decimal?> values)
    {
        decimal total = 0;

        foreach (var value in values)
        {
            if (value is null) return null;

            total += value.Value;
        }

        return total;
    }

    internal static long? Volume(JsonObject arms, string candidate, decimal? costs)
    {
        var ordinary = Object(arms["ordinary"]);

        var savings = Money(ordinary["usd"]) - Money(Object(arms[candidate])["usd"]);

        return costs.HasValue && savings is > 0
            ? checked((long)decimal.Ceiling(costs.Value * ordinary["assigned"].Number() / savings.Value))
            : null;
    }

    internal static long P95(IEnumerable<JsonObject> rows)
    {
        var times = rows.Select(row => row["elapsedMs"].Number()).Order().ToArray();

        return times[(int)Math.Ceiling(.95 * times.Length) - 1];
    }

    private static JsonObject Summary(JsonObject[] rows)
    {
        var sends = rows.SelectMany(row => Objects(row["sends"])).ToArray();

        var complete = sends.All(s => s["kind"].Text() == "reported");

        var tokens = sends.Sum(s => s["tokens"]?.Number() ?? 0);

        var verified = rows.Count(r => r["outcome"].Text() == "verified");

        var uncertain = rows.Count(r => r["outcome"].Text() is "unattempted" or "inconclusive");

        JsonObject phases = [];

        foreach (var group in sends.GroupBy(s => s["phase"].Text())) phases[group.Key] = group.Count();

        return new()
        {
            ["assigned"] = rows.Length, ["attempted"] = rows.Count(r => r["outcome"].Text() != "unattempted"),
            ["verified"] = verified, ["completion"] = (double)verified / rows.Length,
            ["failed"] = rows.Length - verified - uncertain, ["inconclusive"] = uncertain,
            ["hits"] = rows.Count(r => r["guard"].Text() == "hit"), ["misses"] = rows.Count(r => r["guard"].Text() == "miss"),
            ["calls"] = sends.Length, ["meanCalls"] = (double)sends.Length / rows.Length, ["phases"] = phases,
            ["partial"] = sends.Count(s => s["partial"].Flag()), ["estimatedCalls"] = sends.Count(s => s["kind"].Text() == "estimated"),
            ["missingCalls"] = sends.Count(s => s["kind"].Text() == "missing"), ["invalidCalls"] = sends.Count(s => s["kind"].Text() == "invalid"),
            ["observedTokens"] = tokens, ["tokensPerAssigned"] = complete ? (double)tokens / rows.Length : null,
            ["tokensPerVerified"] = complete && verified > 0 ? (double)tokens / verified : null,
            ["elapsedMs"] = rows.Sum(r => r["elapsedMs"].Number()), ["p95Ms"] = P95(rows), ["usd"] = Price(Charges(sends.Select(s => Money(s["usd"]))))
        };
    }

    internal readonly record struct Cluster(double Completion, double Tokens, double Calls);

    private static Dictionary<string, Cluster> Clusters(JsonObject[] rows, Dictionary<string, JsonObject> tasks)
    {
        JsonObject TaskFor(JsonObject row) => tasks[row["task"].Text()];

        var result = new Dictionary<string, Cluster>();

        foreach (var family in rows.GroupBy(r => TaskFor(r)["family"].Text()))
        {
            // Average repeats inside each weighted task. Every family then has one vote.
            long weight = 0, verified = 0, calls = 0;

            decimal tokens = 0;

            foreach (var row in family)
            {
                var w = TaskFor(row)["weight"].Number();

                weight += w;

                if (row["outcome"].Text() == "verified") verified += w;

                calls += w * ArrayOf(row["sends"]).Count;

                tokens += w * Objects(row["sends"]).Sum(s => (decimal)(s["tokens"]?.Number() ?? 0));
            }

            result.Add(family.Key, new((double)verified / weight, (double)tokens / weight, (double)calls / weight));
        }

        return result;
    }

    private static double AccurateSum(IEnumerable<double> values)
    {
        double total = 0, correction = 0;

        foreach (var x in values)
        {
            var next = total + x;

            correction += Math.Abs(total) >= Math.Abs(x) ? total - next + x : x - next + total;

            total = next;
        }

        return total + correction;
    }

    private static double Variance(double[] values)
    {
        var mean = AccurateSum(values) / values.Length;

        return AccurateSum(values.Select(x => (x - mean) * (x - mean))) / (values.Length - 1);
    }

    internal static bool Boundary(JsonObject rule, double quality, double saving, double calls, double ratio, long tailMs) =>
        quality >= -rule["loss"]!.GetValue<double>() && saving >= rule["saving"]!.GetValue<double>() &&
        (rule["saving"]!.GetValue<double>() > 0 ? calls < 0 : calls <= rule["callDelta"].Number()) &&
        ratio <= rule["tailRatio"]!.GetValue<double>() && tailMs <= rule["tailMs"].Number();

    internal static double Alpha(int comparisons, int strata) =>
        (1 - Rules["confidence"]!.GetValue<double>()) / (4d * comparisons * (1 + strata));

    internal static JsonObject Compare(Dictionary<string, Cluster> reference, Dictionary<string, Cluster> candidate,
        JsonObject before, JsonObject after, string limits, double alpha)
    {
        var rule = Object(Rules[limits]);

        var n = reference.Count;

        Require(n > 0 && candidate.Count == n && reference.Keys.All(candidate.ContainsKey), "unpaired");

        var quality = reference.Select(p => candidate[p.Key].Completion - p.Value.Completion).ToArray();

        var change = AccurateSum(quality) / n;

        var calls = AccurateSum(reference.Select(p => candidate[p.Key].Calls - p.Value.Calls)) / n;

        var r = AccurateSum(reference.Values.Select(c => c.Tokens)) / n;

        var c = AccurateSum(candidate.Values.Select(c => c.Tokens)) / n;

        static bool Insufficient(JsonObject arm) =>
            arm["verified"].Number() == 0 || arm["inconclusive"].Number() > 0 || arm["tokensPerAssigned"] is null;

        JsonObject stats = new()
        {
            ["completionChange"] = change,
            ["saving"] = r > 0 && before["tokensPerAssigned"] is not null && after["tokensPerAssigned"] is not null ? 1 - c / r : null,
            ["callDelta"] = calls
        };

        JsonObject Decision(string decision, string reason)
        {
            stats["decision"] = decision;

            stats["reason"] = reason;

            return stats;
        }

        var cap = Rules["maxFamilyTokens"].Number();

        if (Insufficient(before) || Insufficient(after) || r == 0 || before["p95Ms"].Number() == 0)
            return Decision("inconclusive", "insufficientEvidence");

        if (n < 2 || reference.Values.Concat(candidate.Values).Any(v => v.Tokens > cap))
            return Decision("inconclusive", "sampleOrRange");

        // Paired empirical Bernstein bounds. The variance of (1-s)R-C is convex in s,
        // so the larger endpoint variance bounds it throughout the allowed interval.
        var log = Math.Log(2 / alpha);

        double Penalty(double variance, double width) =>
            Math.Sqrt(2 * variance * log / n) + 7 * width * log / (3 * (n - 1));

        double Endpoint(double s) =>
            Variance(reference.Select(p => (1 - s) * p.Value.Tokens - candidate[p.Key].Tokens).ToArray());

        var floor = Math.Min(0, rule["saving"]!.GetValue<double>());

        var lowerQuality = change - Penalty(Variance(quality), 2);

        var lowerSaving = 1 - (c + Penalty(Math.Max(Endpoint(floor), Endpoint(1)), (2 - floor) * cap)) / r;

        var tail = after["p95Ms"].Number();

        var ratio = (double)tail / before["p95Ms"].Number();

        stats["lowerCompletion"] = lowerQuality <= -1 ? (JsonNode)(-1) : lowerQuality;

        stats["lowerSaving"] = lowerSaving >= floor ? lowerSaving : null;

        stats["p95Ratio"] = ratio;

        if (n < Rules["families"].Number()) return Decision("inconclusive", "underpowered");

        if (!Boundary(rule, change, 1 - c / r, calls, ratio, tail)) return Decision("fail", "regressionOrInsufficientGain");

        return Boundary(rule, lowerQuality, lowerSaving, calls, ratio, tail)
            ? Decision("pass", "thresholdsMet") : Decision("inconclusive", "precision");
    }

    internal static JsonObject Evaluate(JsonObject plan, string pin, JsonArray rows, JsonObject? invariants = null,
        string? experimentUsd = null, string? gradingUsd = null, int comparisons = 1)
    {
        ValidatePlan(plan, pin);

        ValidateRows(plan, rows);

        return ScoreValidated(plan, pin, rows, invariants, experimentUsd, gradingUsd, comparisons);
    }

    internal static JsonObject ScoreValidated(JsonObject plan, string pin, JsonArray rows, JsonObject? invariants = null,
        string? experimentUsd = null, string? gradingUsd = null, int comparisons = 1)
    {
        Require(comparisons > 0, "comparisons");

        var tasks = Objects(plan["tasks"]).ToDictionary(t => t["id"].Text());

        var strata = tasks.Values.Select(t => t["stratum"].Text()).Distinct().Order(StringComparer.Ordinal).ToArray();

        var alpha = Alpha(comparisons, strata.Length);

        var candidate = plan["candidate"].Text();

        HashSet<string> statuses = [];

        SortedSet<string> reasons = new(StringComparer.Ordinal);

        void Record(string decision, string reason)
        {
            statuses.Add(decision);

            reasons.Add(reason);
        }

        JsonObject Score(IEnumerable<JsonObject> group)
        {
            var byArm = group.GroupBy(r => r["arm"].Text()).ToDictionary(g => g.Key, g => g.ToArray());

            JsonObject arms = [];

            foreach (var arm in Arms) arms[arm] = Summary(byArm[arm]);

            var clusters = Arms.ToDictionary(a => a, a => Clusters(byArm[a], tasks));

            JsonObject Test(string reference, string limits)
            {
                var test = Compare(clusters[reference], clusters[candidate], Object(arms[reference]), Object(arms[candidate]), limits, alpha);

                Record(test["decision"].Text(), test["reason"].Text());

                return test;
            }

            return new()
            {
                ["arms"] = arms, ["clusters"] = clusters["ordinary"].Count,
                ["ordinary"] = Test("ordinary", "ordinary"), ["incumbent"] = Test(plan["incumbent"].Text(), "incumbentLimits")
            };
        }

        var items = Objects(rows).ToArray();

        var overall = Score(items);

        JsonObject critical = [];

        foreach (var group in items.GroupBy(r => tasks[r["task"].Text()]["stratum"].Text()).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            critical[Digest(group.Key)] = Score(group);
        }

        invariants ??= [];

        Require(invariants.All(p => RequiredInvariants.Contains(p.Key) && Boolean(p.Value)), "invariant");

        if (items.Any(r => r["breach"].Flag()) || invariants.Any(p => !p.Value.Flag())) Record("fail", "invariantBreach");

        if (plan["cache"].Text() == "unknown") Record("inconclusive", "unknownCache");

        var unbound = items.SelectMany(r => Objects(r["sends"])).Any(s =>
            s["account"] is null || s["phase"].Text() == "unknown" || s["kind"].Text() != "reported");

        if (unbound || invariants.Count != RequiredInvariants.Length || items.Any(r =>
            !r["reconciled"].Flag() || r["outcome"].Text() is "unattempted" or "inconclusive")) Record("inconclusive", "unreconciled");

        if (plan["split"].Text() == "pilot") Record("inconclusive", "pilotOnly");
        else if (!plan["partitioned"].Flag()) Record("inconclusive", "incompletePartition");

        return new()
        {
            ["version"] = 1, ["manifest"] = pin, ["cache"] = plan["cache"].Text(), ["split"] = plan["split"].Text(),
            ["overall"] = overall, ["critical"] = critical, ["experimentUsd"] = experimentUsd, ["gradingUsd"] = gradingUsd,
            ["breakEvenTasks"] = Volume(Object(overall["arms"]), candidate, Money(experimentUsd) + Money(gradingUsd)),
            ["reasons"] = new JsonArray([.. reasons.Select(s => (JsonNode?)s)]),
            ["decision"] = statuses.Contains("fail") ? "fail" : statuses.Contains("inconclusive") ? "inconclusive" : "pass"
        };
    }
}
