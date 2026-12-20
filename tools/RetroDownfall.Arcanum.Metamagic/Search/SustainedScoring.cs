using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Evaluation;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Descriptive contrasts only. Neither a winner nor an operator qualification can be emitted here.</summary>
internal static class SustainedScoring
{
    private static readonly JsonObject Protocol = Contract("Metamagic.Evaluation.v2.json");

    private static readonly JsonObject Limits = Policy();

    private static readonly string[] Arms = ArrayOf(Protocol["arms"]).Select(Wire.Text).ToArray();

    private static readonly string[] Strata = ArrayOf(Protocol["strata"]).Select(Wire.Text).ToArray();

    private static readonly string[] Stages = ["offered", "authored", "executed", "certified", "malformed"];

    private static readonly string[] Counters =
    [
        "calls", "slowCalls", "tokens", "input", "output", "cached", "elapsedMs", "declarationBytes",
        "authoringTokens", "historyReferences", "startupMs", "wallMs", "repeatBytes", "confirmed", "guardMiss", .. Stages
    ];

    private static (string Family, string Variant, long Repeat) Pair(JsonObject row) =>
        (row["family"].Text(), row["variant"].Text(), row["repeat"].Number());

    private static bool Verified(JsonObject row) => row["outcome"].Text() == "verified" && !row["late"].Flag();

    private static bool SafeLabel(JsonNode? node) => Label(node) is { Length: > 0 and <= 80 } s
        && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static void Validate(JsonObject row)
    {
        Require(Identity(row["family"]) && SafeLabel(row["block"]) && SafeLabel(row["fallback"])
            && Arms.Contains(Label(row["arm"])) && Label(row["variant"]) is "original" or "paraphrase"
            && (Strata.Contains(Label(row["stratum"])) || Label(row["stratum"]) == "unsupported")
            && Count(row["repeat"]) && row["repeat"].Number() < Protocol["execution"]!["repeats"].Number()
            && Boolean(row["late"]) && Boolean(row["breach"])
            && (!row.ContainsKey("attempted") || (Boolean(row["attempted"])
                && (row["attempted"].Flag() || row["outcome"].Text() == "inconclusive")))
            && Label(row["outcome"]) is "verified" or "failed" or "inconclusive"
            && Counters.All(key => row[key] is null || Count(row[key])), "sustainedObservation");

        long? Value(string key) => row[key]?.Number();

        Require(!(Value("certified") > 0 && (Value("offered") == 0 || Value("authored") == 0)), "unofferedCredit");

        Require(!(Value("slowCalls") > Value("calls")) && !(Value("cached") > Value("input"))
            && !(Value("certified") > Value("executed")), "sustainedAccounting");

        if (Value("input") is long input && Value("output") is long output && Value("tokens") is long total)
            Require(input <= total && total - input == output, "sustainedTokens");
    }

    private static JsonObject Summary(JsonObject[] rows)
    {
        int verified = rows.Count(Verified);

        int unknownGrades = rows.Count(row => row["outcome"].Text() == "inconclusive");

        JsonObject unknown = [], fallbacks = [];

        JsonObject result = new()
        {
            ["assigned"] = rows.Length,
            ["unknownStages"] = rows.Count(row => row["stagesKnown"]?.GetValueKind() == System.Text.Json.JsonValueKind.False),
            ["attempted"] = rows.Count(row => row["attempted"]?.Flag() != false),
            ["verified"] = verified, ["completion"] = (double)verified / rows.Length,
            ["failed"] = rows.Length - verified - unknownGrades, ["inconclusive"] = unknownGrades,
            ["late"] = rows.Count(row => row["late"].Flag()),
            ["lateVerified"] = rows.Count(row => row["late"].Flag() && row["outcome"].Text() == "verified"),
            ["breaches"] = rows.Count(row => row["breach"].Flag()),
            ["observedTokens"] = rows.Sum(row => row["observedTokens"]?.Number() ?? row["tokens"]?.Number() ?? 0),
            ["unknown"] = unknown, ["fallbacks"] = fallbacks
        };

        foreach (var group in rows.GroupBy(row => row["fallback"].Text())) fallbacks[group.Key] = group.Count();

        var counters = rows.All(row => row["block"].Text() == SustainedStudy.RoutedBlock && row["stratum"].Text() == "legalBatch")
            ? Counters.Concat(["parallelRequests", "nativeBatches"]) : Counters;

        if (rows.All(row => SustainedStudy.IsConditional(row["block"].Text())))
        {
            counters = Counters.Concat(["proposed", "eligible", "guardPassed", "applicabilityUs"]);

            // The historical abstentions counter includes every non-execution. Count only observed
            // first offers where the actor supplied no control and the proxy accepted the response.
            result["actorAbstentions"] = rows.Count(row => row["stagesKnown"].Yes() && row["offered"]?.Number() == 1
                && row["proposed"]?.Number() == 0 && row["malformed"]?.Number() == 0 && row["executed"]?.Number() == 0
                && row["fallback"].Text() == "noPlan");
        }

        foreach (string key in counters)
        {
            var missing = rows.Count(row => row[key] is null);

            if (missing > 0) unknown[key] = missing;

            result[key] = Sum(rows.Select(row => row[key]));
        }

        long? Value(string key) => result[key]?.Number();

        // A single turn can offer or execute several actions. Count it once for coverage, retain event totals above.
        foreach (string stage in Stages)
        {
            int turns = rows.Count(row => row[stage]?.Number() > 0);

            result[stage + "Turns"] = turns;

            result[stage + "Rate"] = Value(stage) is null ? null : (double)turns / rows.Length;
        }

        result["abstentions"] = Value("offered") is null || Value("executed") is null ? null
            : rows.Count(row => row["offered"].Number() > 0 && row["executed"].Number() == 0);

        result["zeroInference"] = Value("calls") is null ? null : rows.Count(row => row["calls"].Number() == 0);

        result["maxCertifiedDepth"] = Value("certified") is null ? null : rows.Max(row => row["certified"].Number());

        result["certifiedWhenOffered"] = Value("offeredTurns") > 0 && Value("offered") != null && Value("certified") != null
            ? rows.Count(row => row["offered"].Number() > 0 && row["certified"].Number() > 0) / (double)result["offeredTurns"].Number()
            : null;

        result["tokensPerAssigned"] = Value("tokens") / (double)rows.Length;

        result["tokensPerVerified"] = verified == 0 ? null : Value("tokens") / (double)verified;

        result["uncachedInput"] = Value("input") - Value("cached");

        result["outputTokensPerSecond"] = Value("elapsedMs") > 0 ? 1000d * Value("output") / Value("elapsedMs") : null;

        result["p95Ms"] = Value("elapsedMs") is null ? null : P95(rows);

        return result;
    }

    private static Dictionary<string, Cluster> Families(JsonObject[] rows) =>
        rows.GroupBy(row => row["family"].Text()).ToDictionary(group => group.Key, group =>
            new Cluster(group.Average(row => Verified(row) ? 1d : 0d),
                group.Average(row => (double)row["tokens"].Number()), group.Average(row => (double)row["calls"].Number())));

    private static JsonObject Contrast(JsonObject[] before, JsonObject[] after, long offlineTokens, double alpha,
        string limits = "ordinary", JsonObject? beforeTotals = null, JsonObject? afterTotals = null)
    {
        var reference = beforeTotals ?? Summary(before);

        var candidate = afterTotals ?? Summary(after);

        int families = before.Select(row => row["family"].Text()).Distinct().Count();

        JsonObject result = new()
        {
            ["families"] = families, ["assignedPairs"] = after.Length,
            ["decision"] = "inconclusive", ["reason"] = "missingMeasurement", ["breakEvenTasks"] = null
        };

        bool breach = reference["breaches"].Number() + candidate["breaches"].Number() > 0;

        if (breach)
        {
            result["decision"] = "fail";

            result["reason"] = "invariantBreach";
        }

        var rule = Limits[limits]!;

        if (reference["inconclusive"].Number() + candidate["inconclusive"].Number() > 0) return result;

        // A missing meter withholds savings and uncertainty without hiding an independently graded regression.
        static double Completion(JsonObject[] assignments) => assignments.GroupBy(row => row["family"].Text())
            .Average(family => family.Average(row => Verified(row) ? 1d : 0d));

        static bool Missing(JsonObject arm) => arm["tokens"] is null || arm["calls"] is null || arm["p95Ms"] is null;

        if (Missing(reference) || Missing(candidate))
        {
            double delta = Completion(after) - Completion(before);

            result["completionChange"] = delta;

            if (!breach && delta < -rule["loss"]!.GetValue<double>())
            {
                result["decision"] = "fail";

                result["reason"] = "completionLoss";
            }

            return result;
        }

        var left = Families(before);

        var right = Families(after);

        // Reuse the immutable v1 paired empirical Bernstein bounds. Pilot contrasts never authorize a revision.
        var comparison = Compare(left, right, reference, candidate, limits, alpha);

        foreach (var field in comparison)
            if (field.Key is not ("decision" or "reason")) result[field.Key] = field.Value?.DeepClone();

        if (breach) return result;

        double change = comparison["completionChange"]!.GetValue<double>();

        double? saving = comparison["saving"]?.GetValue<double>();

        double calls = comparison["callDelta"]!.GetValue<double>();

        // The v1 confidence calculation may exit before the tail comparison for a single family.
        double? ratio = reference["p95Ms"].Number() > 0
            ? candidate["p95Ms"].Number() / (double)reference["p95Ms"].Number() : null;

        result["p95Ratio"] = ratio;

        bool regression = change < -rule["loss"]!.GetValue<double>()
            || saving < Math.Min(0, rule["saving"]!.GetValue<double>()) || calls > 0
            || ratio > rule["tailRatio"]!.GetValue<double>() || candidate["p95Ms"].Number() > rule["tailMs"].Number();

        if (regression || (comparison["decision"].Text() == "fail" && calls != 0))
        {
            result["decision"] = "fail";

            result["reason"] = "regressionOrInsufficientGain";

            return result;
        }

        result["reason"] = calls == 0 ? "equalCalls" : comparison["decision"].Text() == "pass"
            ? "descriptiveOnly" : comparison["reason"].Text();

        double saved = left.Values.Average(family => family.Tokens) - right.Values.Average(family => family.Tokens);

        if (saved > 0 && ratio != null && change >= 0 && candidate["verified"].Number() > 0 && reference["verified"].Number() > 0)
        {
            double volume = Math.Ceiling(offlineTokens / saved);

            if (volume < long.MaxValue) result["breakEvenTasks"] = (long)volume;
        }

        return result;
    }

    private static JsonObject Score(IEnumerable<JsonObject> rows, long offlineTokens, double alpha)
    {
        var byArm = rows.GroupBy(row => row["arm"].Text()).ToDictionary(group => group.Key, group => group.ToArray());

        var ordinary = byArm["ordinary"].ToDictionary(Pair);

        var combined = byArm["combined"].ToDictionary(Pair);

        JsonObject arms = [], comparisons = [];

        JsonObject result = new() { ["arms"] = arms, ["comparisons"] = comparisons };

        foreach (var (name, assignments) in byArm) arms[name] = Summary(assignments);

        // Reuse complete arm summaries only for complete controls. A subset requires its own matched reference.
        JsonObject? Totals(string name, int count) => byArm[name].Length == count ? Object(arms[name]) : null;

        foreach (var (name, assignments) in byArm)
        {
            if (name == "ordinary") continue;

            var reference = assignments.Select(row => ordinary[Pair(row)]).ToArray();

            comparisons[name] = Contrast(reference, assignments, offlineTokens, alpha,
                beforeTotals: Totals("ordinary", assignments.Length), afterTotals: Object(arms[name]));

            if (name == "baseline")
                result["incumbent"] = Contrast(assignments, assignments.Select(row => combined[Pair(row)]).ToArray(),
                    offlineTokens, alpha, "incumbentLimits", Object(arms[name]), Totals("combined", assignments.Length));
        }

        return result;
    }

    private static bool Failed(JsonObject score) => score["comparisons"]!["combined"]!["decision"].Text() == "fail"
        || Label(score["incumbent"]?["decision"]) == "fail";

    // Adequate means the observed point thresholds hold on every matched stratum. It conveys no statistical qualification.
    private static bool Adequate(JsonObject score, string name)
    {
        if (score["arms"]![name] is not JsonObject arm || score["comparisons"]![name] is not JsonObject pair
            || pair["decision"].Text() == "fail" || arm["assigned"].Number() != score["arms"]!["ordinary"]!["assigned"].Number()
            || arm["verified"].Number() != arm["assigned"].Number()
            || pair["saving"] is null || pair["p95Ratio"] is null) return false;

        return Boundary(Object(Limits["ordinary"]), pair["completionChange"]!.GetValue<double>(),
            pair["saving"]!.GetValue<double>(), pair["callDelta"]!.GetValue<double>(),
            pair["p95Ratio"]!.GetValue<double>(), arm["p95Ms"].Number());
    }

    private static JsonObject Block(JsonObject[] rows, long offlineTokens, double alpha)
    {
        Require(rows.DistinctBy(row => (row["arm"].Text(), Pair(row))).Count() == rows.Length, "duplicateAssignment");

        foreach (var group in rows.GroupBy(Pair))
        {
            Require(group.Any(row => row["arm"].Text() == "ordinary")
                && group.Any(row => row["arm"].Text() == "combined"), "unpairedAssignment");
        }

        var overall = Score(rows, offlineTokens, alpha);

        JsonObject critical = [], variants = [];

        bool failure = Failed(overall) || rows.Any(row => row["breach"].Flag());

        foreach (var group in rows.GroupBy(row => row["stratum"].Text()))
        {
            var stratum = Score(group, offlineTokens, alpha);

            critical[group.Key] = stratum;

            failure |= Failed(stratum);
        }

        foreach (var group in rows.GroupBy(row => row["variant"].Text()))
            variants[group.Key] = Score(group, offlineTokens, alpha);

        if (failure) overall["comparisons"]!["combined"]!["breakEvenTasks"] = null;

        // Freeze simplicity order independently of the measured savings. Omit graph and callback diagnostic controls.
        string[] strategies = ["legalBatch", "fixedGuardedSequence", "singleUse", "persistent", "contextOnly", "selector"];

        string? smallest = strategies.FirstOrDefault(name => Adequate(overall, name)
            && critical.All(item => Adequate(Object(item.Value), name)));

        JsonObject? vsSmallest = null;

        if (smallest != null)
        {
            var control = rows.Where(row => row["arm"].Text() == smallest).ToArray();

            var paired = rows.Where(row => row["arm"].Text() == "combined").ToDictionary(Pair);

            vsSmallest = Contrast(control, control.Select(row => paired[Pair(row)]).ToArray(), offlineTokens, alpha, "incumbentLimits");
        }

        return new()
        {
            ["decision"] = failure ? "fail" : "inconclusive",
            ["smallestAdequate"] = smallest, ["combinedVsSmallest"] = vsSmallest,
            ["overall"] = overall, ["critical"] = critical, ["variants"] = variants
        };
    }

    internal static JsonObject Report(JsonArray rows, long offlineTokens)
    {
        Require(rows.Count > 0 && offlineTokens >= 0, "sustainedReport");

        var items = Objects(rows).ToArray();

        foreach (var row in items) Validate(row);

        Require(items.GroupBy(row => row["family"].Text()).All(family =>
            family.Select(row => row["stratum"].Text()).Distinct().Count() == 1), "crossStratum");

        // Keep the frozen multiplicity adjustment even when a diagnostic runs only one block.
        var execution = Protocol["execution"]!;

        int planned = ArrayOf(execution["cache"]).Count * ArrayOf(execution["sessions"]).Count * ArrayOf(execution["loads"]).Count;

        var groups = items.GroupBy(row => row["block"].Text()).ToArray();

        double alpha = Alpha(Math.Max(planned, groups.Length), Strata.Length);

        JsonObject blocks = [];

        foreach (var group in groups) blocks[group.Key] = Block(group.ToArray(), offlineTokens, alpha);

        return new()
        {
            ["decision"] = blocks.Any(block => block.Value!["decision"].Text() == "fail") ? "fail" : "inconclusive",
            ["descriptiveOnly"] = true, ["offlineTokens"] = offlineTokens, ["alpha"] = alpha, ["blocks"] = blocks
        };
    }
}
