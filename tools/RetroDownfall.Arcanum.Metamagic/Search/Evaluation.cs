using System.Globalization;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Admission and accounting for the immutable six-arm experiment. No prompt, grader or tool enters this layer.</summary>
internal static partial class Evaluation
{
    internal static readonly string[] Bindings =
    [
        "model", "provider", "decoding", "runtime", "tools", "authority", "environment", "fixture", "acceptance", "grader", "cachePolicy"
    ];

    internal static readonly string[] Keys = ["repository", "family", "duplicates", "workspace", "id"];

    private static readonly JsonObject Rules = Contract("Metamagic.Evaluation.v1.json");

    private static readonly string[] Arms = Rules["arms"]!.AsArray().Select(Wire.Text).ToArray();

    internal static JsonObject Policy()
    {
        Require(Digest(Rules) == "e4c88e6d206835dbdd9fdc90cae12737808422d750b98ec130e4aa69a8fae86b", "policy");

        return Rules.Copy();
    }

    internal static string? Label(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;

    internal static bool Identity(JsonNode? node) => Label(node) is { Length: 64 } s && s.All(char.IsAsciiHexDigitLower);

    internal static bool Count(JsonNode? node) => node is JsonValue value &&
        ((value.TryGetValue<long>(out var n) && n >= 0) || (value.TryGetValue<int>(out var small) && small >= 0));

    internal static bool Boolean(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out _);

    internal static decimal? Money(JsonNode? node)
    {
        if (node is null) return null;

        var price = Label(node);

        Require(price is { Length: > 0 and <= 27 }, "price");

        var parts = price.Split('.');

        Require(parts.Length <= 2 && parts[0].Length is >= 1 and <= 14 &&
            (parts.Length == 1 || parts[1].Length is >= 1 and <= 12) && parts.All(p => p.All(char.IsAsciiDigit)), "price");

        return decimal.Parse(price, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
    }

    internal static string? Price(decimal? amount) => amount?.ToString(CultureInfo.InvariantCulture);

    internal static JsonObject Object(JsonNode? value) => value as JsonObject ?? throw new InvalidDataException("object");

    internal static JsonArray ArrayOf(JsonNode? value) => value as JsonArray ?? throw new InvalidDataException("array");

    internal static IEnumerable<JsonObject> Objects(JsonNode? value) => ArrayOf(value).Select(Object);

    internal static bool Exact(JsonObject value, params ReadOnlySpan<string> fields)
    {
        if (value.Count != fields.Length) return false;

        foreach (var field in fields)
        {
            if (!value.ContainsKey(field)) return false;
        }

        return true;
    }

    private static bool Phase(string phase) => phase is "main" or "authoring" or "selection" or "correction" or "retry"
        or "auxiliary" or "fallback" or "delegated" or "finalization" or "embedding" or "unknown";

    internal static JsonObject Freeze(JsonArray catalog, JsonObject environment, string split, string cache,
        JsonArray? sealedTasks = null, string candidate = "combined", string incumbent = "baseline")
    {
        Require(split is "pilot" or "search" or "validation" && cache is "cold" or "warm" or "unknown", "partition");

        Require(Exact(environment, Bindings) && environment.All(p => Identity(p.Value)), "bindings");

        Require(Arms.Skip(2).Contains(candidate) && Arms.Skip(1).Contains(incumbent) && candidate != incumbent, "comparison");

        HashSet<(string Key, string Digest)> reserved = [];

        foreach (var item in Objects(sealedTasks ?? []))
        {
            Require(Exact(item, Keys) && item.All(p => Identity(p.Value)), "finalCommitment");

            Require(!reserved.Contains(("id", item["id"].Text())), "duplicateFinal");

            foreach (var (key, field) in item) reserved.Add((key, field.Text()));
        }

        Dictionary<(string, string), (string Split, string Family)> owners = [];

        HashSet<string> ids = [], splits = [];

        JsonArray tasks = [];

        foreach (var task in Objects(catalog))
        {
            Require(Exact(task, "id", "family", "repository", "duplicates", "workspace", "stratum", "split", "weight"), "membership");

            Require(Label(task["split"]) is "pilot" or "search" or "validation" && Identity(task["workspace"]), "split");

            foreach (var key in new[] { "id", "family", "repository", "duplicates", "stratum" })
            {
                Require(Label(task[key]) is { Length: >= 1 and <= 80 } text &&
                    text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'), "label");
            }

            Require(ids.Add(task["id"].Text()) && Count(task["weight"]) && task["weight"].Number() is > 0 and <= 10000, "task");

            var partition = task["split"].Text();

            splits.Add(partition);

            foreach (var key in Keys)
            {
                var value = task[key].Text();

                Require(reserved.Count == 0 || !reserved.Contains((key, Digest(new JsonArray(key, value)))), "sealedOverlap");

                // Related tasks must already have been merged into one independent family.
                var owner = (partition, task["family"].Text());

                Require(owners.TryAdd((key, value), owner) || owners[(key, value)] == owner, "partitionLeak");
            }

            if (partition == split) tasks.Add(task.DeepClone());
        }

        Require(tasks.Count > 0, "empty");

        JsonArray commitments = new([.. reserved.OrderBy(p => p.Key, StringComparer.Ordinal).ThenBy(p => p.Digest, StringComparer.Ordinal)
            .Select(p => new JsonArray(p.Key, p.Digest))]);

        return new()
        {
            ["version"] = 1, ["policy"] = Digest(Policy()), ["environment"] = environment.Copy(), ["cache"] = cache,
            ["catalog"] = Digest(new JsonArray(catalog.DeepClone(), commitments)), ["partitioned"] = reserved.Count > 0 && splits.Count == 3,
            ["tasks"] = tasks, ["split"] = split, ["candidate"] = candidate, ["incumbent"] = incumbent
        };
    }

    internal static JsonArray Assignments(JsonObject plan)
    {
        var anchor = Digest(plan);

        var tasks = ArrayOf(plan["tasks"]);

        JsonArray assignments = [];

        for (int index = 0; index < tasks.Count; index++)
        {
            var task = Object(tasks[index]);

            var id = task["id"].Text();

            for (int repeat = 0; repeat < Rules["repeats"].Number(); repeat++)
            {
                for (int position = 0; position < Arms.Length; position++)
                {
                    var arm = Arms[(index + repeat) % 2 == 0 ? position : Arms.Length - 1 - position];

                    var graph = Rules["graphs"]![arm]?.Text() ?? "ordinary";

                    var key = Digest(new JsonArray(anchor, id, repeat, position, arm));

                    assignments.Add((JsonNode)new JsonObject
                    {
                        ["id"] = key, ["task"] = id, ["arm"] = arm, ["repeat"] = repeat, ["graph"] = graph,
                        ["binding"] = Digest(new JsonArray(key, graph, task["workspace"].Text())), ["cache"] = plan["cache"].Text()
                    });
                }
            }
        }

        return assignments;
    }

    internal static JsonObject Send(string run, int index, string phase, JsonObject? usage, string? usd = null,
        long? estimate = null, bool partial = false, string? account = null, long? accountingTokens = null)
    {
        Require(Identity(run) && index >= 0 && Phase(phase), "send");

        var physical = Digest(new JsonArray(run, index));

        var total = usage?["total_tokens"];

        var prompt = usage?["prompt_tokens"];

        var completion = usage?["completion_tokens"];

        if (total is null && Count(prompt) && Count(completion))
        {
            total = Math.Min(long.MaxValue - prompt.Number(), completion.Number()) + prompt.Number();
        }

        var kind = Count(total) ? "reported"
            : total is not null || (prompt is not null && !Count(prompt)) || (completion is not null && !Count(completion)) ? "invalid"
            : estimate is not null ? "estimated" : "missing";

        return new()
        {
            ["run"] = run, ["physical"] = physical, ["phase"] = phase, ["kind"] = kind,
            ["tokens"] = kind == "reported" ? total.Number() : null, ["estimate"] = estimate, ["partial"] = partial,
            ["account"] = account, ["usd"] = usd, ["ledger"] = account is null ? null : new JsonObject
            {
                ["ref"] = account, ["physical"] = physical, ["run"] = run, ["tokens"] = accountingTokens
            }
        };
    }

    internal static JsonObject Cell(JsonObject assignment, string run, string outcome, long elapsed, JsonArray sends,
        string guard = "none", bool breach = false, bool reconciled = true)
    {
        var row = assignment.Copy();

        row["run"] = run;

        row["outcome"] = outcome;

        row["elapsedMs"] = elapsed;

        row["sends"] = sends;

        row["guard"] = guard;

        row["breach"] = breach;

        row["reconciled"] = reconciled;

        return row;
    }

    internal static void ValidatePlan(JsonObject plan, string pin)
    {
        Require(Digest(plan) == pin && Label(plan["policy"]) == Digest(Policy()), "freeze");

        var rebuilt = Freeze(ArrayOf(plan["tasks"]), Object(plan["environment"]), plan["split"].Text(), plan["cache"].Text(),
            candidate: plan["candidate"].Text(), incumbent: plan["incumbent"].Text());

        // The other partitions are committed by the independent owner's pin.
        Require(Boolean(plan["partitioned"]) && Identity(plan["catalog"]), "manifest");

        rebuilt["partitioned"] = plan["partitioned"].Flag();

        rebuilt["catalog"] = plan["catalog"].Text();

        Require(Digest(rebuilt) == pin, "manifest");
    }

    internal static void ValidateRows(JsonObject plan, JsonArray rows)
    {
        var assignments = Assignments(plan);

        Require(assignments.Count == rows.Count, "cell");

        HashSet<string> runs = [], accounts = [];

        for (int i = 0; i < assignments.Count; i++)
        {
            var row = Object(rows[i]);

            Require(Count(row["repeat"]) && Object(assignments[i]).All(p => JsonNode.DeepEquals(row[p.Key], p.Value)), "cell");

            Require(Identity(row["run"]) && runs.Add(row["run"].Text()), "run");

            var sends = ArrayOf(row["sends"]);

            Require(Label(row["outcome"]) is "verified" or "failed" or "cancelled" or "timeout" or "inconclusive" or "unattempted" &&
                Count(row["elapsedMs"]) && Label(row["guard"]) is "hit" or "miss" or "none" &&
                Boolean(row["breach"]) && Boolean(row["reconciled"]), "result");

            Require(row["outcome"].Text() != "unattempted" || sends.Count == 0, "unattempted");

            Require(row["outcome"].Text() != "verified" || sends.Count > 0, "unobserved");

            for (int j = 0; j < sends.Count; j++) ValidateSend(Object(sends[j]), row["run"].Text(), j, accounts);
        }
    }

    private static void ValidateSend(JsonObject send, string run, int index, HashSet<string> accounts)
    {
        Require(Label(send["run"]) == run && Label(send["physical"]) == Digest(new JsonArray(run, index)), "physical");

        Require(Phase(send["phase"].Text()) && Boolean(send["partial"]), "phase");

        Require(send.ContainsKey("ledger") && send.ContainsKey("account") && send.ContainsKey("usd") &&
            send.ContainsKey("tokens") && send.ContainsKey("estimate"), "usage");

        if (send["account"] is { } account)
        {
            Require(Identity(account) && accounts.Add(account.Text()), "account");

            var ledger = Object(send["ledger"]);

            Require(Exact(ledger, "ref", "physical", "run", "tokens") && Label(ledger["ref"]) == account.Text() &&
                Label(ledger["physical"]) == send["physical"].Text() && Label(ledger["run"]) == run &&
                (ledger["tokens"] is null || Count(ledger["tokens"])) && JsonNode.DeepEquals(ledger["tokens"], send["tokens"]), "orphanedAccounting");
        }
        else Require(send["ledger"] is null, "orphanedAccounting");

        Require(Label(send["kind"]) is "reported" or "missing" or "estimated" or "invalid", "usage");

        Require(send["kind"].Text() == "reported" ? Count(send["tokens"]) : send["tokens"] is null, "tokens");

        Require(send["estimate"] is null || Count(send["estimate"]), "estimate");

        Money(send["usd"]);
    }
}
