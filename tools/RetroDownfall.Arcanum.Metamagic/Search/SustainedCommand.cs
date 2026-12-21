using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>A pilot can reject an apparent win. Only the independent final owner can qualify a revision.</summary>
internal static class SustainedCommand
{
    internal static JsonObject SelfTest(CancellationToken token)
    {
        var study = SustainedStudy.Create(Hash("self-test"), Hash("scripted"));

        study.Verify(MeasurementProtocol.Digest(study.Plan));

        var rows = study.Observe(cell =>
        {
            token.ThrowIfCancellationRequested();

            bool candidate = cell.Arm == "combined";

            bool failed = candidate && cell.Stratum == "recovery";

            int tokens = failed ? 100 : candidate ? 600 : 1000;

            return new()
            {
                ["outcome"] = failed ? "failed" : "verified",
                ["calls"] = candidate ? 2 : 3, ["slowCalls"] = candidate ? 2 : 3,
                ["tokens"] = tokens, ["input"] = tokens - 10, ["output"] = 10, ["cached"] = 0,
                ["elapsedMs"] = 10, ["declarationBytes"] = 20, ["authoringTokens"] = 0,
                ["offered"] = 0, ["authored"] = 0, ["executed"] = 0, ["certified"] = 0, ["malformed"] = 0,
                ["historyReferences"] = 0, ["late"] = false, ["breach"] = false, ["fallback"] = "disabled",
            };
        }, long.MaxValue);

        var report = SustainedScoring.Report(rows, 0);

        Require(report["decision"].Text() == "fail" && report["descriptiveOnly"].Flag()
            && report["blocks"]!["coldFresh"]!["critical"]!["recovery"]!["arms"]!["combined"]!["failed"].Number() == 4,
            "maskedLoss");

        return new()
        {
            ["mode"] = "synthetic", ["disposition"] = "passed", ["outcome"] = "noSelection",
            ["eligible"] = false, ["assigned"] = rows.Count, ["maskedLossRejected"] = true, ["policy"] = study.Plan["policy"]!.DeepClone(),
        };
    }

    internal static JsonObject Replay(JsonObject saved, string pin)
    {
        Require(Evaluation.Identity(pin) && saved["reportDigest"].Text() == pin && Digest(saved["report"]) == pin, "reportDigest");

        var report = saved["report"]!.AsObject();

        MeasurementProtocol.Verify(report["plan"]!.AsObject(), report["planDigest"].Text());

        var rows = report["rows"]!.AsArray();

        bool routed = report["environment"]?["study"]?.ToString() == SustainedStudy.RoutedBlock;

        Require(rows.All(row => (row!["block"].Text() == SustainedStudy.RoutedBlock) == routed)
            && (!routed || Evaluation.Identity(report["environment"]!["revision"])), "pilotScope");

        bool conditional = SustainedStudy.VerifyConditional(report["environment"]?.AsObject() ?? [], rows);

        var score = SustainedScoring.Report(rows, 0);

        Require(Digest(score) == report["scoreDigest"].Text() && !report["plan"]!["meetsFamilyFloor"].Flag(), "pilotReplay");

        var done = rows.Count(row => row!["attempted"].Yes());

        return new()
        {
            ["mode"] = routed ? "routedPilot" : conditional ? "conditionalPilot" : "livePilot",
            ["outcome"] = "noSelection", ["eligible"] = false,
            ["disposition"] = done == rows.Count && rows.All(row => row!["calls"].Positive() && row["tokens"] != null
                && !row["breach"].Yes() && !row["late"].Yes() && row["outcome"].Text() != "inconclusive"
                && row["calls"].Number() <= SustainedStudy.CallLimit && row["tokens"].Number() <= SustainedStudy.TokenLimit) ? "complete" : "incomplete",
            ["assigned"] = rows.Count, ["attempted"] = done,
            ["planDigest"] = report["planDigest"]!.DeepClone(), ["reportDigest"] = pin, ["score"] = score,
        };
    }

    internal static async Task<JsonObject> RunAsync(CliOptions options, CancellationToken token)
    {
        string state = options.Required("state");

        string executable = options.Required("executable");

        string model = options.Required("model");

        string digest = options.Required("model-digest");

        Require(Evaluation.Identity(digest), "modelDigest");

        string version, binary;

        await using (var provider = await Ollama.StartAsync(options, token))
        {
            Require(provider.Model == model && provider.Digest == digest, "modelIdentity");

            version = provider.Version;

            binary = provider.Binary;
        }

        string apphost = Transport.BinaryDigest(executable);

        var args = options.With("version", version).With("apphost", apphost).With("reasoning", "low").With("output-budget", "1024");

        using var hardware = Process.Start(new ProcessStartInfo("/usr/sbin/sysctl")
        {
            UseShellExecute = false, RedirectStandardOutput = true,
            ArgumentList = { "-n", "hw.model", "hw.memsize", "hw.ncpu", "machdep.cpu.brand_string" },
        }) ?? throw new InvalidDataException("hardware");

        string machine = await hardware.StandardOutput.ReadToEndAsync(token);

        await hardware.WaitForExitAsync(token);

        Require(hardware.ExitCode == 0 && machine.Length > 0, "hardware");

        bool routed = options.Has("routed");

        bool conditional = options.Has("conditional");

        JsonObject EnvironmentIdentity() => new()
        {
            ["apphost"] = Transport.BinaryDigest(executable), ["model"] = digest, ["modelTag"] = Hash(model),
            ["ollama"] = version, ["provider"] = FileHash(binary), ["hardware"] = Hash(machine),
            ["os"] = RuntimeInformation.OSDescription, ["rid"] = RuntimeInformation.RuntimeIdentifier,
            ["verifier"] = FileHash(Environment.ProcessPath ?? throw new InvalidDataException("missingTool")),
            ["context"] = 32768, ["outputBudget"] = 1024, ["reasoning"] = "low", ["temperature"] = 0, ["seed"] = 452,
        };

        var identity = EnvironmentIdentity();

        string dependencies = Digest(identity);

        var frozen = identity.Copy();

        if (routed)
        {
            frozen["study"] = SustainedStudy.RoutedBlock;

            frozen["revision"] = Manifest.Revision(SustainedStudy.RoutedManifest());
        }

        if (conditional) SustainedStudy.BindConditional(frozen);

        string invocation = Digest(frozen);

        var saved = Receipt.Execute(state, invocation, fence =>
        {
            var study = SustainedStudy.Create(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), invocation, routed, conditional);

            string pin = MeasurementProtocol.Digest(study.Plan);

            study.Verify(pin);

            Console.Error.WriteLine($"Frozen pilot {pin} assignments {study.Cells.Length}");

            int count = 0;

            JsonObject Observe(SustainedStudy.Cell cell)
            {
                token.ThrowIfCancellationRequested();

                Require(fence() && Digest(EnvironmentIdentity()) == dependencies, "dependencyChanged");

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);

                deadline.CancelAfter(TimeSpan.FromSeconds(SustainedStudy.Seconds));

                var probe = new SustainedProbe(cell, fence);

                JsonObject row;

                try
                {
                    var arm = Chain.RunArmAsync(args, cell.Fixture.Answer, probe.Mode, probe, deadline.Token).GetAwaiter().GetResult();

                    token.ThrowIfCancellationRequested();

                    row = probe.Measure(arm);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    row = new()
                    {
                        ["late"] = true, ["outcome"] = "inconclusive", ["breach"] = false, ["fallback"] = "deadline"
                    };
                }

                Console.Error.WriteLine($"Observed {++count} {cell.Block} {cell.Stratum} {cell.Variant} {cell.Arm} " +
                    $"{row["outcome"]} {row["calls"]} {row["tokens"]} {row["certified"]} {row["fallback"]}");

                return row;
            }

            var rows = study.Observe(Observe, checked((long)study.Cells.Length * SustainedStudy.TokenLimit));

            Require(fence() && Digest(EnvironmentIdentity()) == dependencies, "dependencyChanged");

            study.Verify(pin);

            var report = new JsonObject
            {
                ["environment"] = frozen, ["plan"] = study.Plan, ["planDigest"] = pin,
                ["rows"] = rows, ["scoreDigest"] = Digest(SustainedScoring.Report(rows, 0)),
            };

            return new() { ["outcome"] = "noSelection", ["report"] = report, ["reportDigest"] = Digest(report) };
        });

        if (saved["outcome"]?.ToString() == "reconciliationRequired") return saved;

        return Replay(saved, saved["reportDigest"].Text());
    }
}
