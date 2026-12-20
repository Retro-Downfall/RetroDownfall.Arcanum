using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Prove byte-identical retries both in flight after a hard disconnect and after commit.</summary>
internal static class ReplayProbe
{
    private const string Model = "fixture:local";

    private const string StreamPath = "/api/intelligence/ping-stream";

    private const int TimeoutSeconds = 25;

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(TimeoutSeconds);

    internal static void Verify(int[] sends, byte[] prefix, byte[] body, byte[] replay, string[] before, string[] after)
    {
        Require(sends is [0, 2], "providerSends");

        Require(before.Length == 2 && before[0] != before[1] && after.SequenceEqual(before), "receiptIdentity");

        Require(prefix.Length > 0 && body.AsSpan().StartsWith(prefix), "prefix");

        Require(body.AsSpan().SequenceEqual(replay), "replayBytes");
    }

    internal static void SelfTest()
    {
        byte[] prefix = "prefix"u8.ToArray(), body = "prefix-answer"u8.ToArray();

        string[] ids = ["a", "b"];

        Verify([0, 2], prefix, body, body, ids, ids);

        Action[] invalid =
        [
            () => Verify([0, 2, 0, 2], prefix, body, body, ids, ids),
            () => Verify([0, 2], prefix, body, body, ["a"], ids),
            () => Verify([0, 2], prefix, body, body, ["a", "a"], ids),
            () => Verify([0, 2], prefix, body, body, ids, ["a", "b", "c"]),
            () => Verify([0, 2], [0], body, body, ids, ids),
            () => Verify([0, 2], prefix, body, [0], ids, ids),
        ];

        foreach (var mutation in invalid)
        {
            try { mutation(); }
            catch (InvalidDataException) { continue; }

            throw new InvalidDataException("acceptedInvalidReplay");
        }
    }

    internal static async Task<JsonObject> RunAsync(CliOptions args, CancellationToken token)
    {
        SelfTest();

        if (args.Has("self-test")) return new() { ["disposition"] = "passed", ["positive"] = 1, ["negative"] = 6 };

        var executable = Transport.CanonicalPath(args.Required("executable"));

        string original = Transport.BinaryDigest(executable);

        JsonArray arms = [];

        foreach (var arm in new[] { "lost-stream", "committed-stream" })
        {
            var temp = Directory.CreateTempSubdirectory("metamagic-keyed-");

            try
            {
                string root = Transport.CanonicalPath(temp.FullName);

                string workspace = Path.Combine(root, "arcanum-tests", arm, "workspace");

                string profile = Path.Combine(root, "arcanum-tests", arm, "profile", ".config", "arcanum");

                Directory.CreateDirectory(Path.Combine(workspace, "docs"));

                string marker = Guid.NewGuid().ToString("N");

                var files = new Dictionary<string, string> { ["docs/ready.txt"] = "READY", ["docs/result.txt"] = marker };

                foreach (var (name, value) in files)
                {
                    var path = Path.Combine(workspace, name);

                    await File.WriteAllTextAsync(path, value + "\n", token);

                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead);
                }

                var gate = new FinalGate(marker);

                await using var provider = await ScriptedProvider.StartAsync(Model, gate.RespondAsync, token);

                int port = Transport.FreePort();

                var config = Transport.Configuration(provider.Port, port, Model, workspace, 65536, null);

                byte[] witness = RandomNumberGenerator.GetBytes(32);

                await using var host = await Transport.StartAsync(executable, root, profile, workspace, port, "guarded", config, token, witness);

                try
                {
                    var created = await Transport.PayloadAsync(port, "/api/sessions", host.Key, token,
                        new JsonObject { ["title"] = "keyed replay" }, TimeoutSeconds);

                    var scenario = new Scenario(host, created["id"].Text(), workspace, provider, gate, marker, witness);

                    arms.Add((JsonNode)await scenario.ExerciseAsync(arm, token));

                    Require(provider.Error is null, "scriptedProvider");

                    Require(Transport.FixtureUnchanged(workspace, files), "fixtureChanged");
                }
                finally
                {
                    gate.Release.TrySetResult();
                }
            }
            finally
            {
                temp.Delete(recursive: true);
            }
        }

        Require(Transport.BinaryDigest(executable) == original, "apphostChanged");

        return new() { ["disposition"] = "passed", ["apphostSha256"] = original, ["arms"] = arms };
    }

    private sealed class FinalGate(string marker)
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async Task<JsonObject> RespondAsync(JsonObject request, int results, int ordinal, CancellationToken token)
        {
            bool present = Compact(request["messages"]).Contains(marker, StringComparison.Ordinal);

            if (ordinal == 1)
            {
                Require(results == 0 && !present && ScriptedProvider.Properties(request, "read_file").ContainsKey("metamagic"), "guardedSchema");

                var args = ReadProof.Ready.Copy();

                args["metamagic"] = ReadProof.Proposal.Copy();

                return ScriptedProvider.Call("fixture_read_ready", "read_file", args);
            }

            Require(ordinal == 2 && results == 2 && present, "nativeResults");

            Entered.TrySetResult();

            await Release.Task.WaitAsync(Deadline, token);

            return ScriptedProvider.Answer(marker);
        }
    }

    private sealed class SubmittedBody(byte[] bytes, TaskCompletionSource? submitted) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;

            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            await stream.WriteAsync(bytes, token);

            await stream.FlushAsync(token);

            submitted?.TrySetResult();
        }
    }

    private sealed class Scenario(InstalledHost host, string session, string workspace, ScriptedProvider provider,
        FinalGate gate, string marker, byte[] witness)
    {
        private readonly string key = Guid.NewGuid().ToString();

        private readonly byte[] request = Encoding.UTF8.GetBytes(Compact(new JsonObject
        {
            ["prompt"] = ReadProof.Prompt + "\n\n" + ReadProof.Authoring, ["model"] = Model,
            ["sessionId"] = session, ["workingDirectory"] = workspace, ["skipSpellRouting"] = true,
            ["unattendedMode"] = true, ["parallelToolCalls"] = false, ["temperature"] = 0, ["seed"] = 3,
            ["maxOutputTokens"] = 128, ["reasoning"] = new JsonObject { ["output"] = "none" },
        }));

        private string? work;

        private async Task<HttpResponseMessage> StartAsync(HttpClient client, TaskCompletionSource? submitted, CancellationToken token)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{host.Port}{StreamPath}");

            message.Headers.Add("X-Arcanum-Key", host.Key);

            message.Headers.Add("Idempotency-Key", key);

            message.Content = new SubmittedBody(request, submitted);

            message.Content.Headers.ContentType = new("application/json");

            var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);

            try
            {
                Require(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == "application/x-ndjson", "stream");

                work ??= response.Headers.GetValues("X-Arcanum-Work-Id").Single();

                Require(Transport.ValidId(work), "work");

                return response;
            }
            catch
            {
                response.Dispose();

                throw;
            }
        }

        private async Task<byte[]> ReadAsync(CancellationToken token, TaskCompletionSource? submitted = null)
        {
            using var client = Transport.Client(host.Port, timeout: TimeoutSeconds);

            using var response = await StartAsync(client, submitted, token);

            await response.Content.LoadIntoBufferAsync(Transport.ContentLimit, token);

            return await response.Content.ReadAsByteArrayAsync(token);
        }

        private async Task<JsonArray> EntriesAsync(CancellationToken token) =>
            (await Transport.PayloadAsync(host.Port, $"/api/sessions/{session}/entries", host.Key, token, timeout: TimeoutSeconds)).AsArray();

        private static JsonArray Frames(byte[] bytes) => new(new UTF8Encoding(false, true).GetString(bytes)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Transport.UniqueJson).ToArray());

        private static string[] Calls(JsonArray frames) => frames.Where(f => f!["type"].Text() == "toolCall")
            .Select(f => f!["toolCall"]!["callId"].Text()).ToArray();

        private async Task<JsonArray> ReceiptsAsync(JsonArray frames, JsonArray entries, CancellationToken token)
        {
            string author = Transport.CompletedUsage(frames)[0]!["modelCallId"].Text();

            string[] calls = Calls(frames);

            Require(calls.Length == 2, "toolCalls");

            string[] results = new[] { "READY", marker }.Select(value => entries.Single(e =>
                e!["role"].Text().Equals("system", StringComparison.OrdinalIgnoreCase)
                && e["content"].Text() == $"[ToolResult: {value}]")!["id"].Text()).ToArray();

            var (links, _) = await Transport.ConfirmCallbacksAsync(host, session, "guarded", results, witness, work!,
                calls, provider.Sends, Hash(author), token);

            Require(links.Count == 1, "nativeLink");

            JsonArray rows = [];

            foreach (var name in new[] { "predecessor", "successor" })
            {
                var id = links[0]![name].Text();

                var row = await Transport.PayloadAsync(host.Port, $"/api/sessions/{session}/tool-invocations/{id}", host.Key,
                    token, timeout: TimeoutSeconds);

                Require(row["state"].Text() == "completed" && row["receiptId"].Text() == id
                    && row["resultEntryId"].Text() == results[rows.Count], "receiptState");

                rows.Add(row.DeepClone());
            }

            return rows;
        }

        private async Task<(byte[] Prefix, JsonArray Receipts)> DisconnectAsync(CancellationToken token)
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

            using var client = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                ConnectCallback = async (_, ct) =>
                {
                    await socket.ConnectAsync(IPAddress.Loopback, host.Port, ct);

                    return new NetworkStream(socket, ownsSocket: false);
                },
            });

            using var response = await StartAsync(client, null, token);

            await using var stream = await response.Content.ReadAsStreamAsync(token);

            using var prefix = new MemoryStream();

            List<string> results = [];

            int offset = 0;

            byte[] buffer = new byte[4096];

            while (results.Count < 2)
            {
                int count = await stream.ReadAsync(buffer, token);

                Require(count > 0 && prefix.Length + count <= Transport.ContentLimit, "prefixIncomplete");

                for (int i = 0; i < count && results.Count < 2; i++)
                {
                    prefix.WriteByte(buffer[i]);

                    if (buffer[i] != '\n') continue;

                    string text = Encoding.UTF8.GetString(prefix.GetBuffer(), offset, (int)prefix.Length - offset);

                    offset = (int)prefix.Length;

                    if (string.IsNullOrWhiteSpace(text)) continue;

                    var frame = Parse(text);

                    Require(frame["type"].Text() is not ("result" or "error"), "prematureTerminal");

                    if (frame["type"].Text() == "toolResult") results.Add(frame["data"].Text().Trim());
                }
            }

            Require(results.SequenceEqual(["READY", marker]), "resultMismatch");

            await gate.Entered.Task.WaitAsync(Deadline, token);

            var entries = await EntriesAsync(token);

            var bytes = prefix.ToArray();

            var receipts = await ReceiptsAsync(Frames(bytes), entries, token);

            Require(!entries.Any(e => e!["role"].Text().Equals("assistant", StringComparison.OrdinalIgnoreCase)
                && e["toolCallId"] == null && e["content"]?.ToString().Trim() == marker), "prematureAnswer");

            socket.LingerState = new LingerOption(true, 0);

            socket.Close(0);

            return (bytes, receipts);
        }

        private async Task<byte[]> RetryPendingAsync(byte[] prefix, JsonArray receipts, CancellationToken token)
        {
            var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var pending = ReadAsync(token, submitted);

            try
            {
                await submitted.Task.WaitAsync(Deadline, token);

                var observed = await ReceiptsAsync(Frames(prefix), await EntriesAsync(token), token);

                Require(JsonNode.DeepEquals(observed, receipts) && provider.Sends is [0, 2] && !pending.IsCompleted, "pendingRetry");
            }
            finally
            {
                gate.Release.TrySetResult();
            }

            return await pending.WaitAsync(Deadline, token);
        }

        internal async Task<JsonObject> ExerciseAsync(string arm, CancellationToken cancellation)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);

            deadline.CancelAfter(Deadline);

            var token = deadline.Token;

            byte[] first, body;

            JsonArray before;

            JsonArray? committed = null;

            if (arm == "lost-stream")
            {
                (first, before) = await DisconnectAsync(token);

                body = await RetryPendingAsync(first, before, token);
            }
            else
            {
                gate.Release.TrySetResult();

                body = first = await ReadAsync(token);

                committed = await EntriesAsync(token);

                before = await ReceiptsAsync(Frames(body), committed, token);
            }

            var frames = Frames(body);

            string[] types = frames.Select(f => f!["type"].Text()).ToArray();

            Require(types[^1] == "result" && types.Count(t => t == "result") == 1 && !types.Any(t => t is "error" or "toolError"), "terminal");

            Require(types.Where(t => t is "warded" or "wardResolved").SequenceEqual(["warded", "wardResolved", "warded", "wardResolved"]), "ward");

            Require(types.Where(t => t is "toolCall" or "toolResult").SequenceEqual(["toolCall", "toolResult", "toolCall", "toolResult"]), "nativePairs");

            var entries = await EntriesAsync(token);

            Require(committed == null || JsonNode.DeepEquals(entries, committed), "durableTranscript");

            var (ids, exact) = Transport.Session(entries, Calls(frames), ["READY", marker], marker);

            Require(exact && ids.SequenceEqual(before.Select(r => r!["resultEntryId"].Text())), "durableAnswer");

            Require(JsonNode.DeepEquals(before, await ReceiptsAsync(frames, entries, token)), "durableReceipts");

            byte[] replay = await ReadAsync(token);

            var after = await EntriesAsync(token);

            Require(JsonNode.DeepEquals(entries, after), "retryAppendedEntries");

            var current = await ReceiptsAsync(frames, after, token);

            static string[] Ids(JsonArray receipts) => receipts.Select(r => r!["receiptId"].Text()).ToArray();

            Verify(provider.Sends, first, body, replay, Ids(before), Ids(current));

            return new()
            {
                ["mode"] = arm, ["disposition"] = "passed", ["sends"] = new JsonArray(0, 2), ["nativeReceipts"] = before.Count,
                ["wardEvents"] = 4, ["entries"] = entries.Count, ["frames"] = frames.Count, ["nativeAot"] = host.Meta["nativeAot"].Flag(),
            };
        }
    }
}
