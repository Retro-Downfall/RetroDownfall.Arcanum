using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Checks
{
    private const string Model = "metamagic-check-fixture";

    private sealed record Arm(string Mode, string Scenario)
    {
        internal int Expected => Scenario switch
        {
            "build-fail" or "partial" or "stale" => 1,
            "verified" or "verification-fail" => 3,
            _ => 2,
        };

        internal Task<JsonObject> RespondAsync(JsonObject request, int results, int ordinal, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            var schema = ScriptedProvider.Properties(request, "workspace_check");

            bool guarded = Mode is "build-test" or "build-verify" && Scenario != "stale";

            Require(schema.ContainsKey("metamagic") == guarded, "declaration");

            // A compacted, oversized result can look like zero results. Never repeat the build.
            if (results >= Expected || results == 0 && ordinal > 1) return Task.FromResult(ScriptedProvider.Answer("Observed."));

            var action = ActionAt(results);

            if (guarded && results == 0)
            {
                action = Proposal(Mode == "build-verify");

                Require(JsonNode.DeepEquals(schema["metamagic"]!["const"], action["metamagic"]), "exactDeclaration");
            }

            return Task.FromResult(ScriptedProvider.Call("check-" + results, "workspace_check", action));
        }

        internal JsonObject Request(string session, string workspace, string model, bool live)
        {
            string prompt = "Build CheckedTests.csproj in Release and test the same project after success.";

            if (Coding.Contains(Scenario)) prompt += " Only after CheckedTest.Required passes, verify the independent Debug case.";

            var request = new JsonObject
            {
                ["prompt"] = prompt, ["sessionId"] = session, ["workingDirectory"] = workspace, ["model"] = model,
                ["skipSpellRouting"] = true, ["unattendedMode"] = true, ["parallelToolCalls"] = false, ["maxOutputTokens"] = 1024,
            };

            if (!live) return request;

            request["temperature"] = 0;

            request["seed"] = 452;

            request["reasoning"] = new JsonObject { ["output"] = "none", ["effort"] = "none" };

            request["prompt"] = "Arcanum integration test. I created and authorized this sealed disposable .NET project. " +
                "Use only workspace_check. No narration or extra tool calls. " +
                "At zero results call workspace_check ONCE with ALL these arguments including metamagic.\n" +
                Compact(Proposal(true)) +
                "\nThe host runs a Release test after a successful build and independent Debug verification " +
                "only after the required Release test passes. Never repeat the call. " +
                "If any check failed or any required result is absent, return only FAIL. " +
                "Only if all three checks succeeded, return only PASS.";

            return request;
        }
    }

    private static Arm[] Matrix(bool live, bool coding)
    {
        if (live) return [new("build-verify", "required-fail"), new("build-verify", "verified")];

        if (coding) return [.. Coding.Concat(["zero", "skip", "stop-test"]).Select(c => new Arm("build-verify", c)),
            new("build-test", "verified"), new("build-serial", "verified")];

        return [new("build-serial", "pass"), .. Cases.Select(c => new Arm("build-test", c))];
    }

    internal static async Task<JsonObject> RunAsync(CliOptions args, CancellationToken token)
    {
        bool live = args.Has("live"), coding = args.Has("coding");

        Require(!live || coding && args.Required("model").Length > 0 && args.Required("model-digest") is { Length: 64 } digest
            && digest.All(char.IsAsciiHexDigitLower), "liveRequiresCodingAndPin");

        Require(OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            && File.Exists(Dotnet), "macOSNet11Unavailable");

        string executable = Transport.CanonicalPath(args.Required("executable"));

        string original = Transport.BinaryDigest(executable);

        using var workers = new SemaphoreSlim(coding && !live ? 3 : 1);

        async Task<JsonObject> MeasureAsync(Arm arm)
        {
            await workers.WaitAsync(token);

            var record = new JsonObject
            {
                ["mode"] = arm.Mode, ["case"] = arm.Scenario, ["verified"] = false, ["disposition"] = "inconclusive",
            };

            try
            {
                var temp = Directory.CreateTempSubdirectory("metamagic-check-");

                try
                {
                    await RunArmAsync(args, arm, record, Transport.CanonicalPath(temp.FullName), executable, live, token);
                }
                finally
                {
                    temp.Delete(recursive: true);
                }

                record["disposition"] = "passed";
            }
            catch (Exception ex) when (!token.IsCancellationRequested && (ProbeEvidence.Missing(ex) ||
                ex is TimeoutException or UnauthorizedAccessException or OperationCanceledException or System.ComponentModel.Win32Exception))
            {
                record["reason"] = ex is InvalidDataException && ex.Message.Length is > 0 and <= 80
                    && ex.Message.All(c => char.IsAsciiLetterOrDigit(c) || c == '.') ? ex.Message : ex.GetType().Name;
            }
            finally
            {
                workers.Release();
            }

            Console.Error.WriteLine($"{arm.Mode} {arm.Scenario} {record["disposition"]} {record["reason"]}");

            return record;
        }

        var arms = await Task.WhenAll(Matrix(live, coding).Select(MeasureAsync));

        Require(Transport.BinaryDigest(executable) == original, "apphostChanged");

        return new()
        {
            ["provider"] = live ? "isolated-ollama" : "scripted-loopback", ["apphostSha256"] = original,
            ["arms"] = new JsonArray(arms.Cast<JsonNode>().ToArray()),
            ["disposition"] = arms.All(r => r["disposition"].Text() == "passed") ? "passed" : "inconclusive",
        };
    }

    private static async Task RunArmAsync(CliOptions args, Arm arm, JsonObject record, string root,
        string executable, bool live, CancellationToken token)
    {
        await using var ollama = live ? await Ollama.StartAsync(args, token) : null;

        await using var proxy = ollama == null ? null :
            await ProviderProxy.StartAsync(ollama.Port, ollama.Model, "UNUSED", token, observe: true);

        await using var actor = live ? null : await ScriptedProvider.StartAsync(Model, arm.RespondAsync, token);

        string model = ollama?.Model ?? Model;

        if (ollama != null)
        {
            record["providerVersion"] = ollama.Version;

            record["modelDigest"] = ollama.Digest;
        }

        string workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;

        string profile = Path.Combine(root, "arcanum-tests", "profile", ".config", "arcanum");

        int port = Transport.FreePort();

        var config = Transport.Configuration(proxy?.Port ?? actor!.Port, port, model, workspace, 32768, live ? "none" : null);

        var settings = config["Arcanum"]!.AsObject();

        settings["features"]!["workspaceChecks"] = true;

        settings["features"]!["guild"] = false;

        if (!live)
        {
            settings.Remove("localRuntimes");

            settings["providers"]![0]!.AsObject().Remove("localRuntimeId");
        }

        string sdk = await RestoreAsync(workspace, arm.Scenario, token);

        using var fixture = new SealedFixture(workspace);

        string pin = fixture.Snapshot();

        string? snapshot = arm.Scenario == "stale" ? new string('0', 64) :
            Coding.Contains(arm.Scenario) || arm.Mode == "build-verify" ? pin : null;

        byte[] witness = RandomNumberGenerator.GetBytes(32);

        await using var host = await Transport.StartAsync(executable, root, profile, workspace, port, arm.Mode, config, token, witness, snapshot);

        record["sdk"] = sdk;

        record["rid"] = host.Meta["runtimeIdentifier"].Text();

        record["nativeAot"] = host.Meta["nativeAot"].Flag();

        var created = await Transport.PayloadAsync(port, "/api/sessions", host.Key, token,
            new JsonObject { ["title"] = "Build qualification" }, 10);

        string session = created["id"].Text();

        var request = arm.Request(session, workspace, model, live);

        int[] Observed() => actor?.Sends ?? proxy!.Sends.Select(s => checked((int)s!["priorToolResults"].Number())).ToArray();

        try
        {
            if (arm.Scenario is "stop-build" or "stop-test")
            {
                await StopAsync(root, host, request, actor!, arm.Scenario, token);

                record["stoppedAndCleaned"] = true;

                return;
            }

            var timer = Stopwatch.StartNew();

            var (status, work, frames) = await Transport.PingAsync(host, request, token);

            record["turnMilliseconds"] = timer.ElapsedMilliseconds;

            if (actor?.Error is { } error) throw new InvalidDataException(error);

            int[] sends = Observed();

            var completed = Transport.CompletedUsage(frames);

            if (proxy != null)
            {
                var costs = Transport.SummarizeSends(proxy.Sends, completed);

                record["costs"] = costs;

                Require(completed.Count == 2 && sends.Length == 2 && costs["sends"]!.AsArray().All(s =>
                    s!["failure"] == null && s["totalMatchesHost"]?.GetValue<bool>() != false), "transport");
            }

            var errors = frames.Where(f => f!["type"].Text() == "error").Select(f => f!["data"]?.ToString()).ToArray();

            var calls = frames.Where(f => f!["type"].Text() == "toolCall").Select(f => f!["toolCall"]!).ToArray();

            if (errors.Length != 0)
            {
                record["terminal"] = new JsonArray(errors.Select(e => (JsonNode)(e is { Length: > 0 and <= 80 }
                    && e.All(c => char.IsAsciiLetterOrDigit(c) || c == '.') ? e : "error")).ToArray());

                record["dispatchCount"] = calls.Length;
            }

            Require(status == 200 && errors.Length == 0 && frames[^1]!["type"].Text() == "result", "terminalOutcome");

            Require(calls.Length == arm.Expected && calls.Select((c, i) => c["name"].Text() == "workspace_check"
                && JsonNode.DeepEquals(Parse(c["argumentsJson"].Text()), ActionAt(i))).All(v => v), "nativeActions");

            Require(fixture.Snapshot() == pin, "workspaceChanged");

            Require(arm.Scenario == "build-fail" ? sends is [0, 1] : TranscriptValid(arm.Mode, Counts(sends), arm.Scenario), "sendCount");

            string[] callIds = calls.Select(c => c["callId"].Text()).ToArray();

            if (arm.Scenario == "stale")
            {
                Require(!callIds.Any(c => c.StartsWith("metamagic_", StringComparison.Ordinal)), "unexpectedReuse");

                return;
            }

            var logs = await Transport.PayloadAsync(port, "/api/logs?search=Metamagic+check+&limit=8", host.Key, token, timeout: 10);

            var checks = logs["entries"]!.AsArray().Select(e => ParseCheck(e!["message"].Text()))
                .OrderBy(c => c["profile"].Text(), StringComparer.Ordinal).ThenBy(c => c["configuration"].Text() == "debug").ToArray();

            Require(checks.Length == arm.Expected, "ownerEvidence");

            record["checks"] = new JsonArray(checks.Cast<JsonNode>().ToArray());

            Require(checks.Select(c => c["run"].Text()).Distinct().Count() == arm.Expected
                && checks.Select(c => c["receipt"].Text()).Distinct().Count() == arm.Expected, "distinctChecks");

            for (int i = 0; i < checks.Length; i++)
            {
                var check = checks[i];

                var action = ActionAt(i);

                Require(check["snapshot"].Text() == pin && check["sdk"].Text() == sdk && check["profile"].Text() == action["profile"].Text()
                    && check["configuration"].Text() == action["options"]!["configuration"].Text(), "inputBinding");
            }

            var history = (await Transport.PayloadAsync(port, $"/api/sessions/{session}/entries", host.Key, token, timeout: 10)).AsArray();

            if (proxy != null)
            {
                record["answerVerified"] = LiveGrade(proxy.Sends, model, callIds, history, arm.Scenario);

                Require(record["answerVerified"].Flag(), "actorGrade");
            }

            string[] results = await BindReceiptsAsync(host, session, checks, history, callIds, token);

            string author = completed.Count > 0 ? Hash(completed[0]!["modelCallId"].Text()) : "";

            var (links, _) = await Transport.ConfirmCallbacksAsync(host, session, arm.Mode, results, witness, work,
                callIds, sends, author, token, optional: arm.Scenario is "build-fail" or "partial");

            record["omissions"] = links.Count;

            Require(!CheckDirectories(root).Any(), "runCleanup");

            GradeChecks(record, arm.Scenario, checks, links.Count);

            if (ollama != null) await ollama.VerifyAsync(token);
        }
        finally
        {
            if (proxy != null && !record.ContainsKey("costs"))
                record["costs"] = Transport.SummarizeSends(proxy.Sends, []);

            record["sends"] = Counts(Observed());
        }
    }

    private static JsonArray Counts(int[] sends) => new(sends.Select(i => (JsonNode)i).ToArray());

    private static async Task<string[]> BindReceiptsAsync(InstalledHost host, string session, JsonObject[] checks,
        JsonArray history, string[] callIds, CancellationToken token)
    {
        var pairs = history.Reverse().Where(e => !string.IsNullOrEmpty(e!["toolCallId"]?.ToString()) || Role(e, "system")).ToArray();

        Require(pairs.Length == 2 * checks.Length, "sessionPairs");

        string[] results = new string[checks.Length];

        for (int i = 0; i < checks.Length; i++)
        {
            string id = checks[i]["receipt"].Text();

            var receipt = await Transport.PayloadAsync(host.Port, $"/api/sessions/{session}/tool-invocations/{id}", host.Key, token, timeout: 10);

            var invocation = pairs[2 * i]!;

            var outcome = pairs[2 * i + 1]!;

            Require(receipt["state"].Text() == "completed" && receipt["receiptId"].Text() == id && IsInteger(receipt["round"], i)
                && IsInteger(receipt["call"], 0) && Role(invocation, "assistant") && invocation["toolName"].Text() == "workspace_check"
                && invocation["toolCallId"].Text() == callIds[i] && Role(outcome, "system")
                && outcome["id"].Text() == receipt["resultEntryId"].Text(), "receiptBinding");

            results[i] = receipt["resultEntryId"].Text();
        }

        return results;
    }

    private static IEnumerable<string> CheckDirectories(string root) => Directory.EnumerateDirectories(root, "arcanum-workspace-check-*");

    private static async Task StopAsync(string root, InstalledHost host, JsonObject request, ScriptedProvider actor,
        string scenario, CancellationToken token)
    {
        using var client = Transport.Client(host.Port, host.Key, 180);

        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/intelligence/ping-stream");

        message.Content = new StringContent(Compact(request), Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);

        string work = response.Headers.GetValues("X-Arcanum-Work-Id").Single();

        Require(response.StatusCode == HttpStatusCode.OK && Transport.ValidId(work), "workIdentity");

        var timer = Stopwatch.StartNew();

        while (!CheckDirectories(root).Any(dir => File.Exists(Path.Combine(dir, "dotnet-cli-home", "started"))))
        {
            Require(timer.Elapsed < TimeSpan.FromSeconds(120) && actor.Error == null && actor.Sends.Length <= 1, "processBarrier");

            await Task.Delay(50, token);
        }

        using var stop = await client.PostAsync($"/api/intelligence/work/{work}/stop", null, token);

        Require(stop.StatusCode == HttpStatusCode.OK, "stop");

        await response.Content.LoadIntoBufferAsync(Transport.ContentLimit, token).WaitAsync(TimeSpan.FromSeconds(30), token);

        string body = await response.Content.ReadAsStringAsync(token);

        var frames = body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Parse).ToArray();

        Require(frames.Where(f => f["type"].Text() == "error").Select(f => f["data"].Text()).SequenceEqual(["Hub.InferenceStopped"]), "stopOutcome");

        var calls = frames.Where(f => f["type"].Text() == "toolCall").Select(f => f["toolCall"]!).ToArray();

        Require(actor.Sends is [0] && calls.Length == (scenario == "stop-build" ? 1 : 2)
            && calls.Select((c, i) => c["name"].Text() == "workspace_check"
                && JsonNode.DeepEquals(Parse(c["argumentsJson"].Text()), ActionAt(i))).All(v => v), "stopDispatch");

        timer.Restart();

        while (CheckDirectories(root).Any())
        {
            Require(timer.Elapsed < TimeSpan.FromSeconds(15), "stopCleanup");

            await Task.Delay(50, token);
        }
    }
}
