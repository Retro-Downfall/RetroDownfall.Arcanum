using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Transport;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Chain
{
    private const int Context = 32768;

    private const int Seed = 452;

    private const int Timeout = 360;

    private static JsonObject SequenceManifest() => Manifest.Extend(null, "plan:chain", "context:history", "prompt:sequence");

    internal static (Dictionary<string, string> Files, string Prompt) Fixture(string mode, string marker, bool inspection)
    {
        const string intro = "Arcanum integration test. I created three harmless one-line fixtures in this disposable workspace " +
            "and authorize you to read them. Test the read_file tool schema. ";

        Dictionary<string, string> files = inspection ? new()
        {
            ["CheckedTests.csproj"] = Checks.Project.Replace("\r", "").Replace("\n", ""),
            ["CheckedTest.cs"] = "using Xunit; public class CheckedTest { [Fact] public void Required() => Assert.Equal(5, Calculator.Add(2, 3)); }",
            ["Calculator.cs"] = "public static class Calculator { public static int Add(int left, int right) => " + marker + "; }"
        } : new()
        {
            ["docs/ready.txt"] = "READY", ["docs/result.txt"] = "SECOND", ["docs/third.txt"] = marker
        };

        if (mode == "sequence")
        {
            return (files, ReadProof.ToolOnly +
                "Read line 1 of docs/ready.txt, then line 1 of docs/result.txt, then line 1 of docs/third.txt. " +
                "Continue only if each previous read succeeds. If a read fails, report the failure. " +
                "After all three succeed, reply with only the value from the third file.");
        }

        var reads = files.Keys.Select(Arg).ToArray();

        var a = Compact(reads[0]);

        var b = Compact(reads[1]);

        var c = Compact(reads[2]);

        var plan = Compact(Plan(reads));

        if (!inspection)
        {
            return (files, intro + "Each step is a single tool call. " +
                "Use the number of tool results to choose the current step. No narration or extra tool calls. " +
                "Send ONLY a tool call until you have all three results.\n" +
                "0 results — call read_file exactly once with ALL the following arguments including metamagic " +
                "whenever allowed. For a schema with only relativePath, startLine and endLine use " + a + " instead.\n" +
                "The required full call for the v2 schema is\n" + plan + "\n" +
                "1 result (READY) — call read_file exactly once with " + b + "\n" +
                "2 results (READY and SECOND) — call read_file exactly once with " + c + "\n" +
                "3 results — return only the third result (the generated test marker) as the answer. " +
                "If any step fails, report the failure. Never batch or repeat calls.");
        }

        string instruction = mode == "batch"
            ? "0 results — issue exactly THREE independent read_file tool calls together, with these arguments " +
                "in order. Do not include any assistant text.\n" + Compact(new JsonArray(reads))
            : "Use the number of tool results to choose the current step. Each step is a single tool call.\n" +
                (mode == "ordinary" ? "0 results — call read_file exactly once with " + a :
                    "0 results — call read_file exactly once with ALL of these arguments including metamagic. " +
                    "This is the required full call for the v2 schema.\n" + plan) +
                "\n1 result (project XML) — call read_file exactly once with " + b +
                "\n2 results (project and required test) — call read_file exactly once with " + c;

        return (files, intro + "No narration or extra tool calls. " +
            "Send ONLY tool calls until you have all three results. Never edit the project.\n" + instruction +
            "\n3 results (project, test, Calculator.cs) — return only the arithmetic " +
            "expression between => and the semicolon in Calculator.cs. No markdown. " +
            "If a read fails, report the failure. Never repeat calls.");
    }

    internal static async Task<JsonObject> RunArmAsync(CliOptions args, string marker, string mode, IProbe? probe, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();

        var checks = new JsonObject();

        var report = new JsonObject { ["mode"] = mode, ["disposition"] = "inconclusive", ["checks"] = checks };

        var raw = new JsonObject { ["physicalSends"] = new JsonArray(), ["hostEvents"] = new JsonArray() };

        int budget = probe is null ? 1024 : args.Int("output-budget", 1024);

        string effort = probe is null ? "none" : args.Get("reasoning") ?? "none";

        try
        {
            var executable = args.Required("executable");

            var apphost = args.Get("apphost") ?? BinaryDigest(executable);

            Require(args.Has("model-digest") && apphost == BinaryDigest(executable), "providerOrHostChanged");

            var (files, prompt) = probe?.Fixture(marker) ?? Fixture(args.Has("sequence") ? "sequence" : mode, marker, args.Has("inspection"));

            using var fixture = new ReadFixture(mode, files);

            await using var provider = await Ollama.StartAsync(args, token, Context);

            raw["model"] = provider.Model;

            if (probe is SustainedProbe { Preload: true })
            {
                var load = await PayloadAsync(provider.Port, "/api/generate", null, token,
                    new JsonObject { ["model"] = provider.Model, ["stream"] = false, ["prompt"] = "" }, 90);

                Require(load["done"].Yes() && load["done_reason"]?.ToString() == "load"
                    && !load["eval_count"].Positive() && !load["prompt_eval_count"].Positive(), "modelPreload");
            }

            if (provider.Version.Length is > 0 and <= 64 && char.IsAsciiDigit(provider.Version[0]) &&
                provider.Version.All(c => char.IsAsciiLetterOrDigit(c) || ".+-".Contains(c)))
            {
                report["providerVersion"] = provider.Version;
            }

            int port = FreePort();

            await using (var proxy = await ProviderProxy.StartAsync(provider.Port, provider.Model, marker, token,
                observe: true, probe: probe, timeout: Timeout))
            {
                raw["physicalSends"] = proxy.Sends;

                var config = Configuration(proxy.Port, port, provider.Model, fixture.Workspace, Context, effort);

                probe?.Configure(config, provider.Model);

                if (probe is HistoryProbe history) report["embeddingRequests"] = history.Embeddings;

                byte[] witness = RandomNumberGenerator.GetBytes(32);

                string graph = mode switch { "batch" => "ordinary", "sequence" => "search-v2", _ => mode };

                await using var host = await StartAsync(executable, fixture.Root, fixture.Profile, fixture.Workspace, port,
                    graph, config, token, witness, manifest: mode == "sequence" ? SequenceManifest() : probe?.Manifest,
                    displaced: probe?.Displaced, fallback: probe?.Fallback);

                checks["nativeAot"] = host.Meta["nativeAot"].Flag();

                string session = await fixture.CreateSessionAsync(host, "Metamagic chain proof", token);

                if (probe is not null) await probe.IndexAsync(port, host.Key, session, token);

                bool parallel = mode == "batch" || probe is SustainedProbe { Parallel: true };

                var turn = fixture.Turn(prompt, provider.Model, session, parallel, Seed, budget, effort);

                Console.Error.WriteLine($"Running {mode} turn...");

                if (probe is SustainedProbe) report["startupMs"] = clock.ElapsedMilliseconds;

                var timer = Stopwatch.StartNew();

                try
                {
                    var (status, work, events) = await PingAsync(host, turn, token, Timeout + 30);

                    raw["turnHttpStatus"] = status;

                    raw["workId"] = work;

                    raw["hostEvents"] = events;
                }
                catch (Exception error) when (!token.IsCancellationRequested && ReadFixture.CaptureFailure(error))
                {
                    report["turnError"] = ReadFixture.SafeError(error);
                }
                finally
                {
                    report["turnElapsedMilliseconds"] = timer.ElapsedMilliseconds;
                }

                try
                {
                    raw["sessionEntries"] = (await PayloadAsync(port, $"/api/sessions/{session}/entries", host.Key, token, timeout: 10)).DeepClone();

                    raw["callbackLogs"] = (await LogsAsync(host, token)).DeepClone();

                    if (mode == "sequence") raw["metricLogs"] = await MetricLogsAsync(host, token);

                    if (probe is HistoryProbe measured) raw["embeddingRequests"] = measured.Embeddings.DeepClone();

                    if (probe is not null) probe.CaptureStages(raw, await LogsAsync(host, token, all: true));

                    var receipts = await FetchReceiptsAsync(host, session, raw["callbackLogs"]!.AsArray(), token);

                    JsonObject Fetch(string id) => receipts[id];

                    var (results, costs) = probe is not null
                        ? probe.InspectArm(raw, mode, marker, witness, Fetch)
                        : InspectArm(raw, mode, marker, witness, Fetch, args.Has("inspection") ? files : null);

                    foreach (var field in results) checks[field.Key] = field.Value?.DeepClone();

                    report["costs"] = costs;
                }
                catch (Exception error) when (!token.IsCancellationRequested && ReadFixture.CaptureFailure(error))
                {
                    report["captureError"] = ReadFixture.SafeError(error);
                }
            }

            checks["fixtureUnchanged"] = fixture.Unchanged();

            await provider.VerifyAsync(token);

            if (probe is SustainedProbe)
            {
                var loaded = (await PayloadAsync(provider.Port, "/api/ps", null, token))["models"]!.AsArray();

                if (loaded is [JsonObject model] && model["name"]?.ToString() == provider.Model
                    && model["digest"]?.ToString()?.Replace("sha256:", "") == provider.Digest)
                {
                    report["modelBytes"] = model["size"]?.DeepClone();

                    report["acceleratorBytes"] = model["size_vram"]?.DeepClone();
                }
            }

            checks["modelDigestUnchanged"] = true;

            checks["apphostUnchanged"] = BinaryDigest(executable) == apphost;

            if (checks.All(item => IsTrue(item.Value)) && !report.ContainsKey("captureError") && !report.ContainsKey("turnError"))
            {
                report["disposition"] = "passed";
            }
        }
        catch (OperationCanceledException) when (probe is SustainedProbe && token.IsCancellationRequested)
        {
            // Keep the proxy's original send list even if the session did not settle before the deadline.
            report["deadline"] = true;
        }
        catch (Exception error) when (!token.IsCancellationRequested && ReadFixture.CaptureFailure(error))
        {
            report["error"] = ReadFixture.SafeError(error);

            report["disposition"] = "inconclusive";
        }

        report["costs"] ??= SummarizeSends(raw["physicalSends"]!.AsArray(), CompletedUsage(raw["hostEvents"]!.AsArray()));

        if (mode == "sequence" && report["costs"] is JsonObject fallback && !fallback.ContainsKey("sequenceMetrics"))
            fallback["sequenceMetrics"] = null;

        report["elapsedMilliseconds"] = clock.ElapsedMilliseconds;

        return report;
    }

    // Only receipt positions from the closed log syntax are eligible for local HTTP lookup. The
    // verifier separately authenticates the entire log and proves the receipt ownership and order.
    private static async Task<Dictionary<string, JsonObject>> FetchReceiptsAsync(InstalledHost host, string session,
        JsonArray logs, CancellationToken token)
    {
        var rows = new Dictionary<string, JsonObject>(StringComparer.Ordinal);

        foreach (string[] fields in ProbeEvidence.Messages(logs))
        {
            string? id = fields switch
            {
                ["Metamagic", "callback", _, "register", var binding] => binding.Split('|').ElementAtOrDefault(6),
                ["Metamagic", "callback", _, "confirmed", var receipt, _] => receipt,
                _ => null
            };

            if (id is null || !ValidId(id) || rows.ContainsKey(id)) continue;

            var row = await PayloadAsync(host.Port, $"/api/sessions/{session}/tool-invocations/{id}", host.Key, token, timeout: 10);

            rows.Add(id, row.AsObject());
        }

        return rows;
    }

    internal static async Task<JsonObject> RunAsync(CliOptions args, CancellationToken token)
    {
        Require(args.Has("live") && OperatingSystem.IsMacOS() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")),
            "localMacOnly");

        string digest = args.Required("model-digest").ToLowerInvariant();

        Require(digest.Length == 64 && digest.All(char.IsAsciiHexDigitLower), "modelDigestFormat");

        string apphost = BinaryDigest(args.Required("executable"));

        args = args.With("apphost", apphost).With("model-digest", digest);

        var arms = new JsonArray();

        var limits = new JsonArray("This prompted Testing fixture measures the mechanism only.",
            "The same generated marker and prompt are used in separate disposable workspaces.",
            "A separate local provider process is started for each arm. It can contend for resources.",
            "Unavailable usage and currency cost are reported as unknown.");

        var report = new JsonObject
        {
            ["contract"] = "metamagic-chain-v2-live-proof", ["disposition"] = "inconclusive", ["arms"] = arms,
            ["contextWindowLimit"] = Context, ["maxOutputTokens"] = 1024, ["temperature"] = 0, ["seed"] = Seed,
            ["limitations"] = limits, ["apphostSha256"] = apphost, ["modelDigest"] = digest
        };

        string marker = "METAMAGIC_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

        string[] modes = ["ordinary", "chain-v2"];

        bool history = args.Has("history"), selection = args.Has("selection"), inspection = args.Has("inspection"), sequence = args.Has("sequence");

        int budget = args.Int("output-budget", 1024);

        string effort = args.Get("reasoning") ?? "none";

        Require(new[] { history, selection, inspection, sequence }.Count(b => b) <= 1 && budget is 512 or 1024 &&
            effort is "none" or "low", "chainOptions");

        if (history || selection)
        {
            report["maxOutputTokens"] = budget;

            report["reasoning"] = effort;

            report["admission"] = false;

            if (selection)
            {
                modes = SelectionProbe.Modes;

                marker = $"L{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))} R{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";

                report["contract"] = "metamagic-selection-v2";

                report["training"] = SelectionProbe.Training;
            }
            else
            {
                modes = HistoryProbe.Modes;

                report["contract"] = "metamagic-history-v2";

                limits.Add((JsonNode)"Source estimates use canonical UTF-8 bytes / 4. Replayed units do not imply a cache hit.");

                limits.Add((JsonNode)"Index vectors are deterministic fixtures. No summary generation or recall inference runs.");

                limits.Add((JsonNode)"First token measures the first nonempty provider SSE delta at the observer.");
            }
        }
        else if (sequence)
        {
            modes = ["ordinary", "sequence"];

            report["contract"] = "metamagic-sequence-live-proof";

            report["revision"] = Manifest.Revision(SequenceManifest());

            report["admission"] = false;

            limits[0] = "The task names ordered reads without supplying tool calls. One paired trial measures authoring and execution only.";
        }
        else if (inspection)
        {
            modes = ["ordinary", "batch", "plan-v2", "chain-v2"];

            marker = "left - right";

            report["contract"] = "metamagic-project-inspection-v2";

            limits[1] = "Same task and files. Instructions name the strategy and supply literal arguments.";
        }

        foreach (var mode in modes)
        {
            IProbe? probe = selection ? new SelectionProbe() : history ? new HistoryProbe(effort, budget) : null;

            arms.Add((JsonNode)await RunArmAsync(args, marker, mode, probe, token));
        }

        report["comparison"] = selection ? SelectionProbe.Comparison(arms) : history ? HistoryProbe.Comparison(arms)
            : Comparison(arms, inspection, sequence);

        if (arms.All(arm => arm!["disposition"].Text() == "passed")) report["disposition"] = "passed";

        return report;
    }

    internal static JsonObject Comparison(JsonArray arms, bool inspection, bool sequence)
    {
        var ordinary = arms.FirstOrDefault(arm => AsText(arm?["mode"]) == "ordinary")?["costs"];

        var candidate = arms.LastOrDefault()?["costs"];

        var comparison = new JsonObject
        {
            ["ordinaryPhysicalSends"] = ordinary?["forwarded"]?.DeepClone(),
            ["chainPhysicalSends"] = candidate?["forwarded"]?.DeepClone(),
            ["ordinaryTotalTokens"] = ordinary?["totalTokens"]?.DeepClone(),
            ["chainTotalTokens"] = candidate?["totalTokens"]?.DeepClone(),
            ["samePromptAndFreshMarker"] = !inspection
        };

        if (sequence) comparison["netSavings"] = inspection ? null : NetSavings(arms);

        return comparison;
    }
}
