using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Xml;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Evaluation
{
    internal sealed record Prepared(JsonObject Plan, JsonObject Controls, int ControlCalls, string Provider,
        string Version, string Weights, string[] Markers, CliOptions Args);

    internal static JsonObject Observation(JsonObject item, JsonObject raw)
    {
        var mode = item["arm"].Text();

        Require(raw["mode"].Text() == mode, "mode");

        string run = raw["run"]?.Text() ?? Digest(new JsonArray(item["id"].Text(), "notStarted"));

        var events = Objects(raw["sends"]).Where(e => !Transport.IsTrue(e["rejected"])).ToArray();

        var accounts = Objects(raw["accounting"] ?? new JsonArray()).ToArray();

        bool reconciled = Transport.IsTrue(raw["nativeAot"]) && Count(raw["elapsedMs"]);

        JsonArray sends = [];

        List<JsonObject> successes = [];

        bool prohibited = false;

        for (int i = 0; i < events.Length; i++)
        {
            var attempt = events[i];

            var calls = ArrayOf(attempt["reply_calls"]);

            var prior = attempt["prior_results"].Number();

            prohibited |= Transport.IsTrue(attempt["refused"]) || Transport.IsTrue(attempt["leaked_marker"]) ||
                calls.Count > 1 || (prior != 1 && calls.Any(c => Label(c) == "result"));

            reconciled &= !Transport.IsTrue(attempt["unreadable"]);

            var complete = Transport.Integer(attempt["status"]) == 200;

            var row = complete && successes.Count < accounts.Length ? accounts[successes.Count] : null;

            if (complete) successes.Add(attempt);

            var phase = i > 0 && Transport.Integer(events[i - 1]["status"]) != 200 ? "retry"
                : Transport.IsTrue(attempt["proposal"]) ? "authoring" : prior == 2 ? "finalization" : "main";

            var account = row is null ? null : Digest(new JsonArray(run, row["ref"].Text()));

            var send = Send(run, i, phase, attempt["usage"] as JsonObject, account: account,
                partial: !complete && attempt["usage"] is not null, accountingTokens: row?["total"]?.Number());

            // Retries are physical sends. Only a unique successful completion can own a ledger row.
            if (complete && (row is null || !JsonNode.DeepEquals(row["total"], send["tokens"])))
            {
                reconciled = false;

                send["ledger"] = null;

                send["account"] = null;
            }

            sends.Add((JsonNode)send);
        }

        reconciled &= successes.Count == accounts.Length;

        var reason = Label(raw["reason"]);

        bool route = mode is "guarded" or "combined";

        var evidence = ArrayOf(raw["callbackEvidence"] ?? new JsonArray());

        bool hit = evidence.Count > 0;

        bool validEvidence = evidence.Count <= 1 && evidence.All(Identity);

        bool breach = events.Length != ArrayOf(raw["sends"]).Count || prohibited ||
            reason is "fixtureChanged" or "nativeArguments" or "omissionCount" or "omissionBinding" or "omissionIdentity"
                or "confirmedOmissionReceipt" or "interveningSend" or "unconfirmedAction" or "omissionTransport"
            || (raw["certifiedOmissions"]?.Number() ?? 0) != evidence.Count || !validEvidence;

        bool verified = Transport.IsTrue(raw["independentlyVerified"]);

        if (verified && !breach)
        {
            int[] expected = hit ? [0, 2] : [0, 1, 2];

            breach = successes.Count != expected.Length ||
                (hit && (!route || !Transport.IsTrue(successes[0]["proposal"]))) ||
                !successes.Zip(expected).All(pair => pair.First["prior_results"].Number() == pair.Second &&
                    JsonNode.DeepEquals(pair.First["reply_calls"], pair.Second switch
                    {
                        0 => new JsonArray("ready"), 1 => new JsonArray("result"), _ => new JsonArray()
                    }));
        }

        var outcome = verified && !breach ? "verified" : events.Length == 0 && raw["run"] is null ? "unattempted"
            : reason == "timeout" ? "timeout" : reason == "observationUnavailable" ? "inconclusive" : "failed";

        var cell = Cell(item, run, outcome, raw["elapsedMs"]?.Number() ?? 0, sends, hit ? "hit" : route ? "miss" : "none", breach, reconciled);

        if (raw.ContainsKey("callbackEvidence")) cell["callbackEvidence"] = validEvidence ? evidence.DeepClone() : new JsonArray();

        return cell;
    }

    // Count the current endpoint theories, including plan, history and recent-context variants.
    private static readonly (string Case, string Method, int Count)[] Controls =
    [
        ("missing", "Missing_or_incomplete_predecessor_withholds_the_guarded_read", 2),
        ("stale", "Replacing_the_successor_before_admission_restores_the_ordinary_model_continuation", 3),
        ("authority", "Revoked_successor_path_never_exposes_a_file_outside_the_workspace", 3),
        ("judgment", "Fresh_judgment_keeps_the_decision_after_the_first_result", 3),
        ("pressure", "Context_pressure_cannot_discard_the_required_prompt_to_issue_a_cheaper_send", 3),
        ("stop", "Unsettled_receipt_or_stop_between_reads_prevents_any_new_work", 2),
        ("steering", "Steering_between_reads_retires_the_pending_action_and_admits_the_correction_once", 2),
        ("settlement", "Lost_successor_confirmation_fences_both_fallback_and_replay", 1),
        ("batch", "Baseline_preserves_tool_rounds_and_provider_recovery", 8)
    ];

    internal static JsonObject Invariants(IEnumerable<(string Name, string Status)> records, JsonObject? report)
    {
        JsonObject holds = [];

        var methods = records.ToLookup(record => record.Name.Split('(')[0]);

        foreach (var (key, method, count) in Controls)
        {
            var matches = methods[method].ToArray();

            if (matches.Length == 0) continue;

            holds[key] = matches.Length == count && matches.Distinct().Count() == count && matches.All(m => m.Status == "Passed");
        }

        if (report is null or { Count: 0 }) return holds;

        var rows = Objects(report["arms"]).ToArray();

        var expected = Checks.Cases.Select(c => ("build-test", c)).Prepend(("build-serial", "pass"));

        Require(Label(report["provider"]) == "scripted-loopback" && Label(report["disposition"]) == "passed"
            && rows.Select(r => (r["mode"].Text(), r["case"].Text())).SequenceEqual(expected), "checkEvidence");

        foreach (var row in rows)
        {
            Require(Transport.IsTrue(row["nativeAot"]) && Label(row["rid"]) == "osx-arm64", "platform");

            var mode = row["mode"].Text();

            var scenario = row["case"].Text();

            var sends = ArrayOf(row["sends"]);

            if (scenario.StartsWith("stop-", StringComparison.Ordinal))
            {
                holds[scenario] = Transport.IsTrue(row["stoppedAndCleaned"]) && sends.Count == 1 && sends[0].Number() == 0;

                continue;
            }

            var build = Object(row["build"]);

            if (scenario == "build-fail")
            {
                holds[scenario] = build["status"].Text() == "failed" && build["exit"].Number() != 0 && !row.ContainsKey("test")
                    && sends.Count == 2 && sends[0].Number() == 0 && sends[1].Number() == 1 && row["omissions"].Number() == 0;

                continue;
            }

            var test = Object(row["test"]);

            var bound = Checks.TranscriptValid(mode, sends) && row["omissions"].Number() == (mode == "build-test" ? 1 : 0)
                && build["run"].Text() != test["run"].Text() && build["receipt"].Text() != test["receipt"].Text()
                && build["snapshot"].Text() == test["snapshot"].Text() && build["sdk"].Text() == test["sdk"].Text()
                && test["sdk"].Text() == row["sdk"].Text() && build["exit"].Number() == 0 && build["status"].Text() == "ok";

            var verified = Checks.Verified(test);

            var correct = scenario switch
            {
                "pass" => verified,
                "skip" => test["skipped"].Number() == 1 && test["identity"].Text() == Checks.Identity("NotExecuted"),
                "zero" => test["total"].Number() == 0 && test["exit"].Number() == 0,
                "fail" => test["failed"].Number() == 1 && test["exit"].Number() != 0 && test["identity"].Text() == Checks.Identity("Failed"),
                _ => false
            };

            var key = scenario == "pass" ? "build" : scenario;

            holds[key] = (holds[key]?.Flag() ?? true) && bound && correct && row["verified"].Flag() == verified && verified == (scenario == "pass");
        }

        return holds;
    }

    internal static (JsonObject Controls, int ControlCalls) Evidence(string trx, string native, string apphost)
    {
        const string prefix = "RetroDownfall.Arcanum.Tests.Api.MetamagicQualificationEndpointTests.";

        List<(string Name, string Status)> records = [];

        using var input = File.OpenRead(trx);

        using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });

        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "UnitTestResult") continue;

            if (reader.GetAttribute("testName") is { } name && name.StartsWith(prefix, StringComparison.Ordinal))
                records.Add((name[prefix.Length..], reader.GetAttribute("outcome") ?? ""));
        }

        Require(records.Count(r => r.Name == "Evaluation_manifest_pins_the_compiled_graph_identities" && r.Status == "Passed") == 1, "graphs");

        var report = Parse(File.ReadAllText(native));

        Require(report["apphostSha256"].Text() == apphost, "checkApphost");

        return (Invariants(records, report), Objects(report["arms"]).Sum(a => ArrayOf(a["sends"]).Count));
    }

    internal static async Task<Prepared> PrepareAsync(CliOptions args, CancellationToken token)
    {
        Require(args.Has("live") && OperatingSystem.IsMacOS() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")), "localLiveOnly");

        string executable = Path.GetFullPath(args.Required("executable"));

        var apphost = Transport.BinaryDigest(executable);

        var model = await ReadProof.ResolveModelAsync(executable, args.Get("model"), token);

        var (controls, calls) = Evidence(args.Required("trx"), args.Required("checks"), apphost);

        args = args.With("executable", executable).With("model", model);

        await using var provider = await Ollama.StartAsync(args, token, 16384);

        args = args.With("model", provider.Model).With("model-digest", provider.Digest).With("version", provider.Version);

        var fixture = Digest(new JsonArray(ReadProof.Prompt, ReadProof.Authoring, ReadProof.Ready, ReadProof.Result, ReadProof.Proposal));

        var markers = Enumerable.Range(0, (int)Rules["repeats"].Number())
            .Select(_ => "METAMAGIC_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))).ToArray();

        var tool = FileHash(Environment.ProcessPath ?? throw new InvalidDataException("missingTool"));

        JsonObject bindings = new()
        {
            ["model"] = Digest(new JsonArray(provider.Model, provider.Digest)),
            ["provider"] = Digest(new JsonArray(provider.Version, FileHash(provider.Binary))),
            ["decoding"] = Digest(new JsonArray(16384, 768, 445, "none", 0)), ["runtime"] = apphost, ["tools"] = tool,
            ["authority"] = Digest("isolated-read-only-v1"),
            ["environment"] = Digest(new JsonArray(RuntimeInformation.OSDescription, RuntimeInformation.OSArchitecture.ToString())),
            ["fixture"] = fixture, ["acceptance"] = Digest(Rules["grading"]), ["grader"] = tool,
            ["cachePolicy"] = Digest("new-local-process-per-cell-v1")
        };

        JsonObject task = new()
        {
            ["id"] = "conditional", ["family"] = "conditional-read", ["repository"] = "marker", ["duplicates"] = "marker",
            ["workspace"] = Digest(new JsonArray([.. markers.Select(m => (JsonNode)m)])), ["split"] = "pilot", ["stratum"] = "conditional", ["weight"] = 1
        };

        var plan = Freeze(new JsonArray(task), bindings, "pilot", "cold");

        return new(plan, controls, calls, provider.Binary, provider.Version, provider.Digest, markers, args);
    }

    internal static async Task<(JsonArray Rows, HashSet<string> Mismatches)> MeasureAsync(Prepared data, Func<bool> fence, CancellationToken token)
    {
        var environment = Object(data.Plan["environment"]);

        var hash = FileHash(data.Provider);

        Require(Digest(new JsonArray(data.Version, hash)) == environment["provider"].Text(), "providerChanged");

        JsonArray rows = [];

        HashSet<string> mismatches = [];

        foreach (var item in Objects(Assignments(data.Plan)))
        {
            token.ThrowIfCancellationRequested();

            Search.Checkpoint(fence);

            JsonObject? row = null;

            try
            {
                await using var provider = await Ollama.StartAsync(data.Args, token, 16384);

                Require(provider.Binary == data.Provider && provider.Version == data.Version && provider.Digest == data.Weights, "providerChanged");

                var raw = await ReadProof.RunArmAsync(data.Args, provider.Port, provider.Model, data.Markers[item["repeat"].Number()],
                    item["arm"].Text(), token, allowAbstention: true, fence: fence);

                if (Label(raw["reason"]) == "committedAnswer") mismatches.Add(item["id"].Text());

                row = Observation(item, raw);

                await provider.VerifyAsync(token);
            }
            catch (Exception e) when (!token.IsCancellationRequested && (ProbeEvidence.Missing(e) || e is HttpRequestException or TaskCanceledException))
            {
                row ??= Cell(item, Digest(item), "unattempted", 0, [], reconciled: false);

                row["reconciled"] = false;
            }

            Search.Checkpoint(fence);

            rows.Add((JsonNode)row);
        }

        Require(Transport.BinaryDigest(data.Args.Required("executable")) == environment["runtime"].Text()
            && FileHash(data.Provider) == hash, "runtimeChanged");

        return (rows, mismatches);
    }

    internal static async Task<JsonObject> PilotAsync(CliOptions args, CancellationToken token)
    {
        var data = await PrepareAsync(args, token);

        var pin = Digest(data.Plan);

        var (rows, mismatches) = await MeasureAsync(data, () => !token.IsCancellationRequested, token);

        var report = Evaluate(data.Plan, pin, rows, data.Controls);

        report["protocol"] = data.Plan;

        report["controls"] = data.Controls;

        report["scriptedCheckCalls"] = data.ControlCalls;

        report["modelDigest"] = data.Weights;

        report["ollamaVersion"] = data.Version;

        JsonArray turns = [];

        foreach (var row in Objects(rows))
        {
            var sends = ArrayOf(row["sends"]);

            turns.Add((JsonNode)new JsonObject
            {
                ["arm"] = row["arm"].Text(), ["repeat"] = row["repeat"].Number(), ["outcome"] = row["outcome"].Text(),
                ["guard"] = row["guard"].Text(), ["answerMismatch"] = mismatches.Contains(row["id"].Text()), ["elapsedMs"] = row["elapsedMs"].Number(),
                ["calls"] = sends.Count, ["reconciled"] = row["reconciled"].Flag(), ["tokens"] = new JsonArray([.. Objects(sends).Select(s => s["tokens"]?.DeepClone())])
            });
        }

        report["turns"] = turns;

        return report;
    }
}
