using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using RetroDownfall.Arcanum.Core.Intelligence;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Evaluation;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Operator
{
    internal static async Task<JsonObject> RunAsync(CliOptions args, CancellationToken token)
    {
        string executable = args.Required("executable");

        string digest = Transport.BinaryDigest(executable);

        string marker = Guid.NewGuid().ToString("N");

        using var scope = new ReadFixture("operator", new() { ["docs/ready.txt"] = "READY", ["docs/result.txt"] = marker });

        var runtime = new Runtime(marker);

        await using var provider = await ScriptedProvider.StartAsync(Model, runtime.Respond, token, runtime.Inspect, SendLimit);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        string publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

        var verifier = new Verifier(publicKey);

        int port = Transport.FreePort();

        var configuration = Transport.Configuration(provider.Port, port, Model, scope.Workspace, 65536, null);

        var clock = Stopwatch.StartNew();

        await using var host = await Transport.StartAsync(executable, scope.Root, scope.Profile, scope.Workspace, port,
            "ordinary", configuration, token, publicKey: publicKey);

        long coldMs = clock.ElapsedMilliseconds;

        const string path = "/api/metamagic";

        using var client = Transport.Client(port);

        using var response = await client.GetAsync(path, token);

        Require(response.StatusCode == HttpStatusCode.Unauthorized, "authentication");

        var initial = await Transport.PayloadAsync(port, path, host.Key, token);

        Require(initial["generation"].Number() == 0 && initial["effectiveRevision"].Text() == "ordinary", "initial");

        string contract = initial["contract"].Text();

        byte[] Sign(byte[] payload) => key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        void Publish(JsonObject envelope)
        {
            token.ThrowIfCancellationRequested();

            var message = new MetamagicEnvelope(Convert.FromBase64String(envelope["payload"].Text()),
                Convert.FromBase64String(envelope["signature"].Text()),
                envelope["evidence"] is null ? null : Convert.FromBase64String(envelope["evidence"].Text()));

            Require(verifier.Verify(message, contract) is not null, "localVerification");

            Transport.PayloadAsync(port, path + "/qualification", host.Key, token, envelope, 60).GetAwaiter().GetResult();
        }

        async Task<JsonObject> Cli(params string[] command)
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, WorkingDirectory = scope.Workspace, RedirectStandardOutput = true, RedirectStandardError = true,
            };

            foreach (string word in new[] { "metamagic" }.Concat(command).Append("--json").Append("--plain")) start.ArgumentList.Add(word);

            var env = start.Environment;

            env.Clear();

            env["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin";

            env["TMPDIR"] = scope.Root;

            env["DOTNET_ENVIRONMENT"] = env["ASPNETCORE_ENVIRONMENT"] = "Testing";

            env["ARCANUM_TEST_HOME"] = new DirectoryInfo(scope.Profile).Parent!.Parent!.FullName;

            env["ARCANUM_TEST_IN_MEMORY_CREDENTIALS"] = env["ARCANUM_NO_AUTO_SERVE"] = "1";

            env["ARCANUM_METAMAGIC_FIXTURE_KEY"] = "local-qualification-only";

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);

            timeout.CancelAfter(TimeSpan.FromSeconds(60));

            using var child = Process.Start(start) ?? throw new IOException("operator");

            try
            {
                child.BeginErrorReadLine();

                var output = child.StandardOutput.ReadToEndAsync(timeout.Token);

                await child.WaitForExitAsync(timeout.Token);

                Require(child.ExitCode == 0, "cli" + command[0]);

                return Parse(await output);
            }
            finally
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
            }
        }

        clock.Restart();

        Require((await Cli("status"))["generation"].Number() == 0, "cliStatus");

        long warmMs = clock.ElapsedMilliseconds;

        var comparison = new Comparison(host, scope, marker, provider, runtime, token);

        string resumed = await scope.CreateSessionAsync(host, "calibration", token);

        await comparison.Exercise(Control.Prime, "ordinary", resumed);

        string tools = ToolDigest(await Transport.LogsAsync(host, token, true));

        var settings = configuration["Arcanum"]!["providers"]![0]!;

        string lease = Hash(string.Join("\n", settings["name"].Text(), settings["endpoint"].Text(),
            Model, settings["localRuntimeId"].Text(), Version));

        var dependencies = new Dependencies(ModelDigest, lease, tools, Hash(scope.Workspace));

        string V1(string choice) => Synthetic(Path.Join(scope.Root, choice), contract, Sign, Publish, choice)["qualification"].Text();

        string guarded = V1("guarded"), combined = V1("combined");

        var manifest = SyntheticV2(Path.Join(scope.Root, "manifest"), contract, Sign, Publish, dependencies);

        string id = manifest["qualification"].Text(), revision = manifest["revision"].Text();

        Require((await Cli("status"))["effectiveRevision"].Text() == "ordinary", "automaticActivation");

        (string Action, string? Target, string Expected)[] changes =
        [
            ("activate", guarded, "guarded"), ("activate", combined, "combined"), ("rollback", null, "guarded"),
            ("activate", id, revision), ("rollback", null, "guarded"), ("rollback", null, revision), ("revoke", id, "ordinary"),
            ("revoke", guarded, "ordinary"), ("ordinary", null, "ordinary"),
        ];

        var graphs = Object(Policy()["graphs"]);

        for (int i = 0; i < changes.Length; i++)
        {
            var (action, target, expected) = changes[i];

            string[] command = [action, "--expected-generation", i.ToString(), "--command-id", Guid.NewGuid().ToString()];

            if (target is not null) command = [.. command, "--qualification", target];

            if (action == "revoke" && target == id)
            {
                runtime.Revoke = async () =>
                {
                    var change = new JsonObject
                    {
                        ["action"] = action, ["expectedGeneration"] = i,
                        ["commandId"] = command[4], ["qualification"] = target,
                    };

                    var revoked = await Transport.PayloadAsync(port, path + "/selection", host.Key, token, change);

                    Require(revoked["effectiveRevision"].Text() == "ordinary", "operatorRevoke");
                };

                await comparison.Exercise(Control.Revoke, revision, mixed: true);
            }

            var status = await Cli(command);

            Require(JsonNode.DeepEquals(status, await Cli(command)) && status["generation"].Number() == i + 1, "replay");

            string selected = status["effectiveRevision"].Text();

            Require(selected == (Label(graphs[expected]) ?? expected), action);

            if (action == "activate" && target == id)
            {
                await comparison.Exercise(Control.Eligible, selected);

                await comparison.Exercise(Control.Eligible, selected, resumed);

                await comparison.Exercise(Control.Drift, selected);

                await comparison.Exercise(Control.Changed, selected);

                await comparison.Exercise(Control.Unavailable, selected);

                for (int pair = 0; pair < 3; pair++)
                    await comparison.Exercise(Control.Eligible, selected, mixed: true);
            }
            else if (action == "rollback" && i >= 4)
                await comparison.Exercise(selected == revision ? Control.Eligible : Control.Disabled, selected);
            else if (action == "ordinary")
                await comparison.Exercise(Control.Disabled, selected);
        }

        Require(scope.Unchanged() && provider.Error is null && provider.Sends.Length <= SendLimit
            && provider.Sends.Length == comparison.Rows.Sum(row => row!["physicalRequests"].Number()), "operatorFixture");

        Require(Transport.BinaryDigest(executable) == digest, "apphostChanged");

        return new()
        {
            ["rid"] = host.Meta["runtimeIdentifier"].Text(), ["nativeAot"] = true, ["generations"] = changes.Length,
            ["coldHostStartupMs"] = coldMs, ["warmHostCliStatusMs"] = warmMs,
            ["candidate"] = revision, ["turns"] = comparison.Rows, ["physicalRequests"] = provider.Sends.Length,
            ["requestCeiling"] = SendLimit, ["qualificationOverrides"] = false, ["apphostSha256"] = digest,
            ["manifestVersion"] = 2, ["fixture"] = "synthetic", ["modelCalls"] = 0, ["active"] = "ordinary", ["disposition"] = "passed",
        };
    }
}
