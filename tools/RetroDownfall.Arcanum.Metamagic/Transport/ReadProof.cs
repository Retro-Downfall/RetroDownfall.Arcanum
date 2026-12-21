using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Transport;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class ReadProof
{
    internal static string? Evaluate(string mode, JsonArray sends)
    {
        bool guarded = mode is "guarded" or "combined";

        bool authored = guarded || mode == "retained";

        if (sends.Any(s => Integer(s!["status"]) != 200)) return "providerStatus";

        if (sends.Any(s => IsTrue(s!["leaked_marker"]))) return "markerLeak";

        if (sends.Any(s => IsTrue(s!["rejected"]) || IsTrue(s["unreadable"]) || IsTrue(s["refused"]))) return "providerObservation";

        long?[] expected = guarded ? [0, 2] : [0, 1, 2];

        if (!sends.Select(s => Integer(s!["prior_results"])).SequenceEqual(expected)) return "providerSequence";

        if (!JsonNode.DeepEquals(sends[0]!["reply_calls"], new JsonArray("ready"))) return "initialToolBatch";

        if (IsTrue(sends[0]!["proposal"]) != authored) return "proposal";

        if (!guarded && !JsonNode.DeepEquals(sends[1]!["reply_calls"], new JsonArray("result"))) return "missingModelSuccessor";

        return sends[^1]!["reply_calls"] is JsonArray { Count: 0 } ? null : "unexpectedFinalTool";
    }

    internal static void VerifyTransport(JsonArray sends, JsonArray accounting, int actions)
    {
        var successes = Enumerable.Range(0, sends.Count).Where(i => Integer(sends[i]!["status"]) == 200).ToArray();

        Require(successes.Length == 2 && successes[^1] == sends.Count - 1 && accounting.Count == 2 &&
            accounting.Select(row => row!["ref"].Text()).Distinct().Count() == 2 && sends.All(send =>
                !IsTrue(send!["rejected"]) && !IsTrue(send["unreadable"]) && !IsTrue(send["refused"]) && !IsTrue(send["leaked_marker"])),
            "omissionTransport");

        var author = sends[successes[0]]!;

        Require(IsTrue(author["proposal"]) && JsonNode.DeepEquals(author["reply_calls"], new JsonArray("ready")) &&
            sends[^1]!["reply_calls"] is JsonArray { Count: 0 } && sends.Select((s, i) =>
                Integer(s!["prior_results"]) == (i <= successes[0] ? 0 : actions)).All(b => b), "interveningSend");
    }

    internal static async Task<string> ResolveModelAsync(string executable, string? explicitModel, CancellationToken token)
    {
        string? tag = explicitModel;

        if (tag is null)
        {
            var info = new ProcessStartInfo(Path.GetFullPath(executable))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "config", "get", "fastModel", "--json", "-p" }
            };

            using var child = Process.Start(info) ?? throw new InvalidDataException("fastModel");

            try
            {
                child.BeginErrorReadLine();

                var output = child.StandardOutput.ReadToEndAsync(token);

                await child.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(15), token);

                var doc = Parse(await output);

                Require(child.ExitCode == 0 && Integer(doc["exitCode"]) == 0, "fastModel");

                tag = doc["output"].Text();
            }
            finally
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
            }
        }

        Require(tag.Length is > 0 and <= 128 && char.IsAsciiLetterOrDigit(tag[0]) &&
            tag.All(c => char.IsAsciiLetterOrDigit(c) || "._:/-".Contains(c)) &&
            !tag.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase) && !tag.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase),
            "modelTag");

        return tag;
    }

    internal static int LocalPort(string endpoint)
    {
        Require(Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Port is > 0 and <= 65535 &&
            (endpoint == $"http://127.0.0.1:{uri.Port}" || endpoint == $"http://127.0.0.1:{uri.Port}/"), "loopbackEndpoint");

        return uri.Port;
    }

    private static async Task<string> ModelDigestAsync(int port, string model, CancellationToken token)
    {
        var tags = await PayloadAsync(port, "/api/tags", null, token, timeout: 10);

        var (actual, digest) = Ollama.Pin(tags["models"]!.AsArray(), model, null);

        Require(actual == model, "localModelDigest");

        return digest;
    }

    internal static async Task<JsonObject> RunArmAsync(CliOptions args, int upstream, string model, string marker,
        string mode, CancellationToken token, bool allowAbstention = false, Func<bool>? fence = null)
    {
        int timeout = allowAbstention ? 180 : args.Int("timeout", 180);

        int context = allowAbstention ? 16384 : args.Int("context", 65536);

        string? effort = allowAbstention ? "none" : args.Get("reasoning-effort");

        int budget = allowAbstention ? 768 : args.Int("max-tokens", 1024);

        int seed = allowAbstention ? 445 : args.Int("seed", 445);

        using var fixture = new ReadFixture(mode, new() { ["docs/ready.txt"] = "READY", ["docs/result.txt"] = marker });

        int port = FreePort();

        var record = new JsonObject
        {
            ["mode"] = mode, ["disposition"] = "inconclusive", ["nativeAot"] = false,
            ["independentlyVerified"] = false, ["callbackEvidence"] = new JsonArray(),
            ["certifiedOmissions"] = 0, ["zeroInferenceIntervals"] = 0
        };

        var proxy = await ProviderProxy.StartAsync(upstream, model, marker, token, fence, timeout: timeout);

        await using (proxy)
        {
            var config = Configuration(proxy.Port, port, model, fixture.Workspace, context, effort);

            byte[] witness = RandomNumberGenerator.GetBytes(32);

            try
            {
                await using var host = await StartAsync(args.Required("executable"), fixture.Root, fixture.Profile, fixture.Workspace,
                    port, mode, config, token, witness);

                record["nativeAot"] = true;

                record["rid"] = host.Meta["runtimeIdentifier"].Text();

                string session = await fixture.CreateSessionAsync(host, "Guarded read qualification", token);

                record["run"] = Hash(session);

                string prompt = mode is "guarded" or "combined" or "retained" ? Prompt + "\n\n" + Authoring : Prompt;

                var request = fixture.Turn(prompt, model, session, false, seed, budget, effort);

                var turn = Stopwatch.StartNew();

                JsonArray frames = [];

                string work;

                try
                {
                    var result = await PingAsync(host, request, token, timeout + 15);

                    frames = result.Frames;

                    work = result.Work;

                    Require(result.Status == 200, $"turnStatus{result.Status}");
                }
                finally
                {
                    record["elapsedMs"] = turn.ElapsedMilliseconds;

                    record["attemptedActions"] = frames.Count(frame => AsText(frame?["type"]) == "toolCall");

                    record["accounting"] = Accounting(frames);
                }

                if (frames.FirstOrDefault(frame => AsText(frame?["type"]) == "error") is { } error)
                {
                    var code = AsText(error["data"]);

                    throw new InvalidDataException(code is { Length: > 0 and <= 80 } &&
                        code.All(c => char.IsAsciiLetterOrDigit(c) || c == '.') ? "turnError." + code : "turnError");
                }

                Require(Terminal(frames), "terminalOutcome");

                var checks = new JsonObject();

                string[] values = ["READY", marker];

                var calls = NativeReads(frames, checks, [Ready, Result], values, missing: false, strict: true);

                var entries = await PayloadAsync(port, $"/api/sessions/{session}/entries", host.Key, token, timeout: 10);

                var (results, exact) = Session(entries.AsArray(), calls, values, marker);

                var accounting = record["accounting"]!.AsArray();

                var (links, fallback) = await ConfirmCallbacksAsync(host, session, mode, results, witness, work, calls,
                    proxy.Sends.Select(s => (int)s!["prior_results"].Number()).ToArray(),
                    accounting.FirstOrDefault()?["ref"]?.Text() ?? "", token, optional: allowAbstention);

                record["fallback"] = new JsonArray(fallback.Select(s => (JsonNode)s).ToArray());

                if (links.Count > 0) VerifyTransport(proxy.Sends, accounting, results.Length);

                record["callbackEvidence"] = new JsonArray(links.Select(link =>
                    (JsonNode)Seal(witness, "proof-v2", record["run"].Text(),
                        Canonical(new JsonArray(link!.DeepClone(), proxy.Sends.DeepClone(), accounting.DeepClone())))).ToArray());

                record["certifiedOmissions"] = links.Count;

                record["zeroInferenceIntervals"] = links.Count;

                Require(exact, "committedAnswer");

                record["independentlyVerified"] = true;
            }
            catch (Exception error) when (!token.IsCancellationRequested && ReadFixture.CaptureFailure(error))
            {
                record["reason"] = ReadFixture.SafeError(error);
            }
        }

        if (!fixture.Unchanged())
        {
            record["independentlyVerified"] = false;

            record["reason"] = "fixtureChanged";
        }

        var reason = Evaluate(mode, proxy.Sends);

        if (reason is not null) record["providerReason"] = reason;
        else if (IsTrue(record["independentlyVerified"])) record["disposition"] = "passed";

        record["sends"] = proxy.Sends;

        record["physicalAttempts"] = proxy.Sends.Count(s => !IsTrue(s?["rejected"]));

        return record;
    }

    internal static async Task<JsonObject> RunAsync(CliOptions args, CancellationToken token)
    {
        int context = args.Int("context", 65536), seed = args.Int("seed", 445), attempts = args.Int("attempts", 1);

        int budget = args.Int("max-tokens", 1024);

        string? effort = args.Get("reasoning-effort");

        Require(context is >= 16384 and <= 262144 && seed >= 0 && attempts is >= 1 and <= 4 &&
            args.Int("timeout", 180) is >= 10 and <= 300 && budget is >= 256 and <= 4096 &&
            effort is null or "none" or "low" or "medium" or "high", "readOptions");

        Require(OperatingSystem.IsMacOS() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")) &&
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS")?.ToLowerInvariant() is not ("true" or "1"), "localMacOnly");

        int port = LocalPort(args.Get("endpoint") ?? "http://127.0.0.1:11434");

        string path = args.Required("executable");

        string hash = BinaryDigest(path);

        string model = await ResolveModelAsync(path, args.Get("model"), token);

        string digest = await ModelDigestAsync(port, model, token);

        string version = (await PayloadAsync(port, "/api/version", null, token, timeout: 10))["version"].Text();

        Require(version.Length is > 0 and <= 48 && char.IsAsciiDigit(version[0]) &&
            version.All(c => char.IsAsciiLetterOrDigit(c) || ".+-".Contains(c)), "providerVersion");

        var pairs = new JsonArray();

        var report = new JsonObject
        {
            ["contract"] = "metamagic-guarded-read-v2", ["disposition"] = "inconclusive", ["pairs"] = pairs,
            ["apphostSha256"] = hash, ["provider"] = "ollama", ["ollamaVersion"] = version, ["model"] = model,
            ["modelDigest"] = digest, ["seed"] = seed, ["temperature"] = 0, ["contextWindowLimit"] = context,
            ["maxOutputTokens"] = budget, ["reasoningEffort"] = effort,
            ["authoringInstructionArms"] = new JsonArray("retained", "guarded")
        };

        for (int i = 0; i < attempts; i++)
        {
            string marker = "METAMAGIC_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

            string[] modes = ["ordinary", "retained", "guarded"];

            var arms = new JsonArray();

            pairs.Add((JsonNode)arms);

            foreach (var mode in i % 2 == 0 ? modes : modes.Reverse())
            {
                arms.Add((JsonNode)await RunArmAsync(args, port, model, marker, mode, token));
            }
        }

        Require(BinaryDigest(path) == hash, "apphostChanged");

        Require(await ModelDigestAsync(port, model, token) == digest, "modelChanged");

        if (pairs.Any(pair => pair!.AsArray().All(arm => arm!["disposition"].Text() == "passed"))) report["disposition"] = "passed";

        return report;
    }
}
