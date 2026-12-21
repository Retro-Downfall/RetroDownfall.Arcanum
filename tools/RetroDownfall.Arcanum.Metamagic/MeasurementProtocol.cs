using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Evaluation;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Precommit opaque membership before search. The independent owner retains the grouping key and pin.</summary>
internal static class MeasurementProtocol
{
    private const string Pin = "e4bebe1334b503dcca101a02e070f315f110f0ce4d16dd2ed11b867cd5c3ef73";

    internal static readonly string[] Bindings = [.. Evaluation.Bindings, "hardware", "ordinaryBuild", "incumbent",
        "eligibility", "assignmentSchedule", "pilotPrecision", "runCeilings"];

    internal static readonly string[] Fields = [.. Keys, "promptGroup", "taskAndGrade"];

    internal static string Digest(JsonNode node) => Hash("arcanum.metamagic.evaluation.v2\0" + Canonical(node));

    private static JsonObject Rules()
    {
        var rules = Contract("Metamagic.Evaluation.v2.json");

        Require(Digest(rules) == Pin && rules["releaseGateV1"].Text() == Wire.Digest(Policy()), "protocolDrift");

        return rules;
    }

    internal static JsonObject Freeze(JsonArray members, JsonObject environment)
    {
        var rules = Rules();

        Require(Exact(environment, Bindings) && environment.All(pair => Identity(pair.Value)), "environment");

        var splits = ArrayOf(rules["splits"]).Select(Wire.Text).ToArray();

        var strata = ArrayOf(rules["strata"]).Select(Wire.Text).ToHashSet();

        var owners = new Dictionary<(string, string), (string, string, string)>();

        var partitions = splits.ToDictionary(split => split, _ => new JsonObject());

        var families = splits.ToDictionary(split => split, _ => new Dictionary<string, string>());

        foreach (var row in Objects(members))
        {
            Require(Exact(row, [.. Fields, "split", "stratum"]) && Fields.All(key => Identity(row[key])), "commitments");

            string split = row["split"].Text(), stratum = row["stratum"].Text(), family = row["family"].Text();

            Require(partitions.ContainsKey(split) && strata.Contains(stratum), "partition");

            foreach (string key in Fields)
            {
                var group = (key, row[key].Text());

                var owner = (split, family, stratum);

                Require(owners.TryAdd(group, owner) || (key != "id" && owners[group] == owner), "partitionLeak");
            }

            partitions[split][row["id"].Text()] = Digest(row);

            families[split][family] = stratum;
        }

        var counts = new JsonObject();

        var commitments = new JsonObject();

        foreach (string split in splits)
        {
            var totals = new JsonObject();

            foreach (var group in families[split].Values.GroupBy(v => v)) totals[group.Key] = group.Count();

            counts[split] = new JsonObject
            {
                ["families"] = families[split].Count, ["tasks"] = partitions[split].Count, ["strata"] = totals,
            };

            commitments[split] = Digest(partitions[split]);
        }

        return Lock(rules, Digest(environment), counts, commitments);
    }

    private static JsonObject Lock(JsonObject rules, string environment, JsonObject counts, JsonObject partitions)
    {
        var splits = ArrayOf(rules["splits"]).Select(Wire.Text).ToArray();

        var strata = ArrayOf(rules["strata"]).Select(Wire.Text).ToArray();

        Require(Identity(environment) && Exact(counts, splits) && Exact(partitions, splits)
            && partitions.All(pair => Identity(pair.Value)), "measurementLock");

        foreach (string split in splits)
        {
            var row = Object(counts[split]);

            var totals = Object(row["strata"]);

            Require(Exact(row, "tasks", "families", "strata") && Exact(totals, strata)
                && totals.All(pair => Count(pair.Value) && pair.Value.Number() > 0)
                && Count(row["families"]) && Count(row["tasks"]) && row["tasks"].Number() >= row["families"].Number()
                && row["families"].Number() == totals.Sum(pair => pair.Value.Number()), "sampleCounts");
        }

        long floor = rules["sampling"]!["minimumFamiliesPerCriticalStratum"].Number();

        return new()
        {
            ["version"] = 2, ["policy"] = Pin, ["ordinaryCommit"] = rules["ordinaryCommit"].Text(),
            ["environment"] = environment, ["counts"] = counts.Copy(), ["partitions"] = partitions.Copy(),
            ["meetsFamilyFloor"] = Object(counts["final"]!["strata"]).All(pair => pair.Value.Number() >= floor),
        };
    }

    internal static JsonObject Verify(JsonObject value, string pin)
    {
        Require(Digest(value) == pin, "measurementLock");

        var expected = Lock(Rules(), value["environment"].Text(), Object(value["counts"]), Object(value["partitions"]));

        Require(Digest(expected) == pin, "measurementLock");

        return expected;
    }

    internal static JsonArray ReadV1(JsonObject report)
    {
        Require(report["contract"].Text() == "metamagic-guarded-read-v1", "legacyReport");

        var rows = new JsonArray();

        foreach (var arm in ArrayOf(report["pairs"]).SelectMany(Objects))
        {
            var count = arm["certifiedOmissions"];

            Require(arm["mode"].Text() is "ordinary" or "retained" or "guarded"
                && (count is null || count.Number() is 0 or 1), "legacyArm");

            rows.Add((JsonNode)new JsonObject
            {
                ["mode"] = arm["mode"].Text(), ["reportedOmissions"] = count?.DeepClone(),
                ["physicalAttempts"] = Objects(arm["sends"]).Count(s => s["rejected"]?.Flag() != true),
            });
        }

        return rows;
    }
}
