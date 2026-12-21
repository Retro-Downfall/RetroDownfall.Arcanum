using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Evaluation;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static class Program
{
    private const string Help = """
        Arcanum Metamagic qualification
        replay-receipt --state DIR --report-digest SHA256
        inspect --state DIR
        erase --state DIR
        replay --self-test | --executable PATH
        visual --self-test
        sustain --self-test | --live [--routed | --conditional] --state DIR --executable PATH --model TAG --model-digest SHA256
        sustain --inspect --state DIR --report-digest SHA256
        operator --executable PATH
        checks --executable PATH [--coding [--live --model TAG --model-digest SHA256]]
        read --live --executable PATH [--model TAG] [--endpoint URL]
        chain --live --executable PATH --model TAG --model-digest SHA256 [--history | --inspection | --sequence]
        selection --live --executable PATH --model TAG --model-digest SHA256
        evaluate --live --executable PATH --trx FILE --checks FILE [--model TAG]
        search --live --state DIR --executable PATH --proposer fixture|model --trx FILE --checks FILE [--model TAG]
        search --generations --live --state DIR --executable PATH --model TAG --model-digest SHA256
        """;

    internal static JsonObject Replay(JsonObject body, string pin)
    {
        var spec = Object(body["spec"]);

        Require(Identity(pin) && pin == body["reportDigest"].Text() && Digest(body["environment"]) == spec["environment"].Text(),
            "receiptBinding");

        var result = Generations.Replay(Object(body["report"]), pin, spec);

        Require(result["outcome"].Text() == body["outcome"].Text(), "receiptOutcome");

        var summary = Final.Pick(result, "outcome", "assigned", "attempted", "evaluationCalls", "evaluationTokens", "gradingCalls", "proposalCalls");

        summary["reportDigest"] = pin;

        summary["replayed"] = true;

        return summary;
    }

    internal static async Task<(JsonObject Report, bool Success)> RunAsync(string command, CliOptions options, CancellationToken token)
    {
        if (command == "erase")
        {
            options.Allow("state");

            Receipt.Erase(options.Required("state"));

            return (new() { ["outcome"] = "erased" }, true);
        }

        if (command is "inspect" or "replay-receipt" || command == "search" && options.Has("inspect"))
        {
            if (command == "replay-receipt") options.Allow("state", "report-digest");
            else options.Allow("state", "inspect");

            var saved = Receipt.Inspect(options.Required("state"));

            return (command == "replay-receipt" ? Replay(saved, options.Required("report-digest")) : saved,
                Label(saved["outcome"]) != "reconciliationRequired");
        }

        if (command == "sustain" && options.Has("inspect"))
        {
            options.Allow("inspect", "state", "report-digest");

            Require(options.Get("inspect") == "", "unexpectedFlagValue");

            return (SustainedCommand.Replay(Receipt.Inspect(options.Required("state")), options.Required("report-digest")), true);
        }

        if (command == "sustain" && options.Has("self-test"))
        {
            options.Allow("self-test");

            Require(options.Get("self-test") == "", "unexpectedFlagValue");

            return (SustainedCommand.SelfTest(token), true);
        }

        if (command is "sustain" or "read" or "chain" or "selection" or "search" or "evaluate")
            Require(options.Has("live") && options.Get("live") == "", "liveRequired");

        foreach (string flag in new[] { "inspect", "history", "inspection", "self-test", "coding", "live", "generations", "routed", "conditional" })
            Require(!options.Has(flag) || options.Get(flag) == "", "unexpectedFlagValue");

        if (command == "sustain") Require(!options.Has("routed") || !options.Has("conditional"), "exclusiveModes");

        if (command == "visual")
        {
            options.Allow("self-test");

            Require(options.Has("self-test"), "offlineReplayOnly");

            var replay = VisualReplay.Run(token);

            return (replay, Label(replay["disposition"]) == "passed");
        }

        if (command == "replay" && options.Has("self-test"))
        {
            options.Allow("self-test");

            return (await ReplayProbe.RunAsync(options, token), true);
        }

        if (command == "chain" && options.Has("sequence"))
            Require(!options.Has("reasoning") && !options.Has("output-budget"), "sequenceDecoding");

        Require(OperatingSystem.IsMacOS() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))
            && Environment.GetEnvironmentVariable("GITHUB_ACTIONS")?.ToLowerInvariant() is not ("true" or "1"), "localMacOnly");

        options = options.With("executable", Path.GetFullPath(options.Required("executable")));

        JsonObject result;

        switch (command)
        {
            case "replay":
                options.Allow("executable");

                result = await ReplayProbe.RunAsync(options, token);
                break;

            case "sustain":
                options.Allow("live", "routed", "conditional", "state", "executable", "model", "model-digest", "models");

                result = await SustainedCommand.RunAsync(options, token);

                return (result, Label(result["disposition"]) == "complete");

            case "operator":
                options.Allow("executable");

                result = await Operator.RunAsync(options, token);
                break;

            case "checks":
                options.Allow("executable", "coding", "live", "model", "models", "model-digest");

                result = await Checks.RunAsync(options, token);
                break;

            case "read":
                options.Allow("live", "executable", "endpoint", "model", "context", "timeout", "attempts", "max-tokens", "seed", "reasoning-effort");

                result = await ReadProof.RunAsync(options, token);
                break;

            case "selection":
            case "chain":
                options.Allow("live", "executable", "model", "models", "model-digest", "output-budget", "reasoning", "history", "inspection", "sequence");

                Require(new[] { command == "selection", options.Has("history"), options.Has("inspection"), options.Has("sequence") }.Count(b => b) <= 1, "exclusiveModes");

                result = await Chain.RunAsync(command == "selection" ? options.With("selection", "") : options, token);
                break;

            case "search" when options.Has("generations"):
                options.Allow("live", "generations", "state", "executable", "model", "models", "model-digest");

                result = await Live.GenerationsAsync(options, token);

                return (result, result["report"]?["blocks"] is JsonArray { Count: 3 });

            case "search":
                options.Allow("live", "state", "executable", "proposer", "model", "models", "model-digest", "trx", "checks");

                result = await Live.SearchAsync(options, token);

                return (result, Label(result["outcome"]) == "noSelection" && (result["attempted"]?.Number() > 0
                    || Objects(result["rejections"]).Any(r => Label(r["reason"]) == "abstained")));

            case "evaluate":
                options.Allow("live", "executable", "model", "models", "model-digest", "trx", "checks");

                result = await PilotAsync(options, token);

                return (result, result["decision"].Text() != "fail" && Objects(result["turns"]).All(t => t["calls"].Number() > 0));

            default:
                throw new InvalidDataException("unknownCommand");
        }

        return (result, Label(result["disposition"]) == "passed");
    }

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--help"] or ["help"])
        {
            Console.WriteLine(Help);

            return 0;
        }

        using var stop = new CancellationTokenSource();

        void Cancel(object? _, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;

            stop.Cancel();
        }

        Console.CancelKeyPress += Cancel;

        try
        {
            Require(args.Length > 0, "missingCommand");

            var (report, success) = await RunAsync(args[0], new CliOptions(args[1..]), stop.Token);

            Console.WriteLine(Compact(report));

            return success ? 0 : 1;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Provider output, workspace paths and keys never become diagnostics.
            string reason = error is InvalidDataException && error.Message.All(char.IsAsciiLetterOrDigit)
                && error.Message.Length <= 64 ? error.Message : error.GetType().Name;

            Console.WriteLine(Compact(new JsonObject { ["outcome"] = "inconclusive", ["reason"] = reason }));

            return 2;
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }
    }
}
