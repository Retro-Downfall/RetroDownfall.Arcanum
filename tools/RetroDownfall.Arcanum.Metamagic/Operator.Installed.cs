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

        using var scope = new ReadFixture("operator", []);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        string publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

        var verifier = new Verifier(publicKey);

        int port = Transport.FreePort();

        var configuration = Transport.Configuration(Transport.FreePort(), port, "fixture:local", scope.Workspace, 65536, null);

        await using var host = await Transport.StartAsync(executable, scope.Root, scope.Profile, scope.Workspace, port,
            "ordinary", configuration, token, publicKey: publicKey);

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

        Require((await Cli("status"))["generation"].Number() == 0, "cliStatus");

        string V1(string choice) => Synthetic(Path.Join(scope.Root, choice), contract, Sign, Publish, choice)["qualification"].Text();

        string guarded = V1("guarded"), combined = V1("combined");

        var manifest = SyntheticV2(Path.Join(scope.Root, "manifest"), contract, Sign, Publish);

        string id = manifest["qualification"].Text();

        Require((await Cli("status"))["effectiveRevision"].Text() == "ordinary", "automaticActivation");

        (string Action, string? Target, string Expected)[] changes =
        [
            ("activate", guarded, "guarded"), ("activate", combined, "combined"), ("rollback", null, "guarded"),
            ("activate", id, manifest["revision"].Text()), ("rollback", null, "guarded"), ("revoke", id, "guarded"),
            ("revoke", guarded, "ordinary"), ("ordinary", null, "ordinary"),
        ];

        var graphs = Object(Policy()["graphs"]);

        for (int i = 0; i < changes.Length; i++)
        {
            var (action, target, expected) = changes[i];

            string[] command = [action, "--expected-generation", i.ToString(), "--command-id", Guid.NewGuid().ToString()];

            if (target is not null) command = [.. command, "--qualification", target];

            var status = await Cli(command);

            Require(JsonNode.DeepEquals(status, await Cli(command)) && status["generation"].Number() == i + 1, "replay");

            Require(status["effectiveRevision"].Text() == (Label(graphs[expected]) ?? expected), action);
        }

        Require(Transport.BinaryDigest(executable) == digest, "apphostChanged");

        return new()
        {
            ["rid"] = host.Meta["runtimeIdentifier"].Text(), ["nativeAot"] = true, ["generations"] = changes.Length,
            ["manifestVersion"] = 2, ["fixture"] = "synthetic", ["modelCalls"] = 0, ["active"] = "ordinary", ["disposition"] = "passed",
        };
    }
}
