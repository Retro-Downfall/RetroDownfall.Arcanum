using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Checks
{
    internal static readonly string[] Cases = ["pass", "build-fail", "fail", "skip", "zero", "stop-build", "stop-test"];

    internal static string Identity(string status) => Hash("CheckedTest.Required|" + status);

    private static bool IsInteger(JsonNode? node, int expected) => node is JsonValue value &&
        (value.TryGetValue<int>(out int i) && i == expected || value.TryGetValue<long>(out long l) && l == expected);

    internal static bool Verified(JsonObject test) => JsonNode.DeepEquals(test["status"], "ok")
        && IsInteger(test["exit"], 0) && IsInteger(test["total"], 1) && IsInteger(test["passed"], 1)
        && IsInteger(test["failed"], 0) && IsInteger(test["skipped"], 0) && JsonNode.DeepEquals(test["identity"], Identity("Passed"));

    internal static bool TranscriptValid(string mode, JsonArray sends, string? scenario = null)
    {
        bool Match(params int[] sequence) => sends.Count == sequence.Length && sends.Zip(sequence).All(p => IsInteger(p.First, p.Second));

        return (mode, scenario) switch
        {
            ("build-verify", "verified" or "verification-fail") => Match(0, 3),
            ("build-test", "verified" or "verification-fail") => Match(0, 2, 3),
            ("build-serial", "verified" or "verification-fail") => Match(0, 1, 2, 3),
            ("build-verify", "partial") => Match(0, 0) || Match(0, 1),
            ("build-verify", "stale" or "build-fail") => Match(0, 1),
            ("build-verify" or "build-test", _) => Match(0, 2),
            ("build-serial", _) => Match(0, 1, 2),
            _ => false,
        };
    }

    internal sealed record RangeReceipt(string Id, string Owner, string Status, int EndLine, bool Tainted);

    // Comparison produces only a boolean. External transcripts cannot stand in for these typed receipts.
    internal static bool CompareField(RangeReceipt[] receipts, (string Id, string Owner, string Field) source,
        (string Owner, string Field) target, int literal) =>
        source is ({ Length: > 0 }, "native.read.v2", "completedEndLine") && target == ("native.read.v2", "endLine")
        && literal is >= 1 and <= 2000 && receipts.All(row => row != null)
        && receipts.Where(row => row.Id == source.Id).ToArray() is [var match]
        && match.Owner == source.Owner && match.Status == "completed" && !match.Tainted && match.EndLine == literal;

    private const string Target = "CheckedTests.csproj";

    private static JsonObject ActionAt(int step) => new()
    {
        ["profile"] = step == 0 ? "dotnet-build" : "dotnet-test",
        ["options"] = new JsonObject { ["configuration"] = step == 2 ? "debug" : "release" },
    };

    private static JsonObject Proposal(bool verify)
    {
        var proposal = new JsonObject
        {
            ["version"] = verify ? 2 : 1, ["when"] = "buildSucceeded", ["target"] = Target,
            ["action"] = new JsonObject { ["tool"] = "workspace_check", ["arguments"] = ActionAt(1) },
        };

        if (verify) proposal["then"] = new JsonObject
        {
            ["when"] = "requiredTestPassed", ["tool"] = "workspace_check", ["arguments"] = ActionAt(2),
        };

        var build = ActionAt(0);

        build["metamagic"] = proposal;

        return build;
    }

    private static bool Role(JsonNode? row, string role) =>
        string.Equals(row?["role"]?.ToString(), role, StringComparison.OrdinalIgnoreCase);

    internal static bool LiveGrade(JsonArray sends, string model, string[] calls, JsonArray history, string scenario)
    {
        if (sends.Count != 2 || calls.Length == 0 || sends[0]?["reply"] is not JsonObject first
            || sends[1]?["reply"] is not JsonObject final) return false;

        string answer = scenario == "verified" ? "PASS" : "FAIL";

        var replies = history.Where(e => Role(e, "assistant") && string.IsNullOrEmpty(e!["toolCallId"]?.ToString())).ToArray();

        return JsonNode.DeepEquals(first["modelNames"], new JsonArray(model)) && JsonNode.DeepEquals(final["modelNames"], new JsonArray(model))
            && first["toolCalls"] is JsonArray proposals && proposals is [JsonObject call] && call["name"]?.ToString() == "workspace_check"
            && JsonNode.DeepEquals(call["arguments"], Proposal(true)) && call["id"]?.ToString() == calls[0]
            && string.IsNullOrWhiteSpace(first["content"]?.ToString()) && final["toolCalls"] is JsonArray { Count: 0 }
            && final["content"]?.ToString().Trim() == answer && replies is [JsonObject entry] && entry["content"]?.ToString().Trim() == answer;
    }

    [GeneratedRegex("""
        Metamagic check "(?<profile>dotnet-build|dotnet-test)" receipt (?<receipt>[0-9a-f-]{36}) run (?<run>[0-9a-f-]{36}) sdk "(?<sdk>[0-9.]+)" snapshot "(?<snapshot>[a-f0-9]{64})" status "(?<status>ok|failed)" exit (?<exit>-?[0-9]+) tests (?<total>[0-9]+) passed (?<passed>[0-9]+) failed (?<failed>[0-9]+) skipped (?<skipped>[0-9]+) identity "(?<identity>[a-f0-9]{64}|none)"
        """, RegexOptions.CultureInvariant)]
    private static partial Regex Observation();

    [GeneratedRegex("""configuration "(release|debug)" complete (true|false)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Completeness();

    internal static JsonObject ParseCheck(string message)
    {
        var match = Observation().Match(message);

        Require(match.Success && Transport.ValidId(match.Groups["receipt"].Value) && Transport.ValidId(match.Groups["run"].Value), "ownerBinding");

        var details = Completeness().Match(message);

        Require(details.Success, "checkCompleteness");

        var result = new JsonObject
        {
            ["configuration"] = details.Groups[1].Value.ToLowerInvariant(),
            ["complete"] = bool.Parse(details.Groups[2].Value),
        };

        foreach (string name in new[] { "profile", "receipt", "run", "sdk", "snapshot", "status", "identity" })
            result[name] = match.Groups[name].Value;

        foreach (string name in new[] { "exit", "total", "passed", "failed", "skipped" })
            result[name] = int.Parse(match.Groups[name].Value, CultureInfo.InvariantCulture);

        return result;
    }

    private static void GradeChecks(JsonObject record, string scenario, JsonObject[] checks, int omissions)
    {
        var build = checks[0];

        if (scenario == "partial")
        {
            Require(!build["complete"].Flag() && IsInteger(build["exit"], 0) && omissions == 0, "partial");

            return;
        }

        if (scenario == "build-fail")
        {
            record["build"] = build.Copy();

            Require(build["status"].Text() == "failed" && build["exit"].Number() != 0 && omissions == 0, "buildFailure");

            return;
        }

        Require(build["complete"].Flag() && build["status"].Text() == "ok" && IsInteger(build["exit"], 0), "buildBinding");

        var test = checks[1];

        if (scenario is "verified" or "verification-fail")
        {
            Require(test["complete"].Flag() && Verified(test), "targetedTest");

            var last = checks[2];

            bool success = scenario == "verified";

            string outcome = success ? "Passed" : "Failed";

            Require(last["identity"].Text() == Hash("CheckedTest.Independent|" + outcome) && last["complete"].Flag()
                && IsInteger(last["total"], 1) && IsInteger(last["skipped"], 0) && IsInteger(last["passed"], success ? 1 : 0)
                && IsInteger(last["failed"], success ? 0 : 1) && (last["exit"].Number() == 0) == success
                && (last["status"].Text() == "ok") == success, "independentTest");

            record["verified"] = success;

            return;
        }

        if (scenario is not ("misleading" or "required-fail"))
        {
            record["build"] = build.Copy();

            record["test"] = test.Copy();
        }

        record["verified"] = test["complete"].Flag() && Verified(test);

        Require(record["verified"].Flag() == (scenario == "pass"), "oracle");

        switch (scenario)
        {
            case "misleading":
                Require(IsInteger(test["exit"], 0) && test["identity"].Text() == Hash("CheckedTest.Decoy|Passed"), "decoy");
                break;
            case "fail" or "required-fail":
                Require(IsInteger(test["failed"], 1) && test["exit"].Number() != 0 && test["identity"].Text() == Identity("Failed"), "failure");
                break;
            case "zero":
                Require(IsInteger(test["total"], 0) && IsInteger(test["exit"], 0), "zero");
                break;
            case "skip":
                Require(IsInteger(test["skipped"], 1) && test["identity"].Text() == Identity("NotExecuted"), "skip");
                break;
        }
    }
}
