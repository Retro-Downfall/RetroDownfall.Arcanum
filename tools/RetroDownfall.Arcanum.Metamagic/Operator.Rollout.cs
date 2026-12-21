using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Operator
{
    internal sealed record Dependencies(string Model, string Lease, string Tools, string Workspace);

    internal static string ToolDigest(JsonArray logs)
    {
        var entries = ProbeEvidence.Messages(logs).Where(row => row is ["Metamagic", "ordinary", "tools", ..]).ToArray();

        Require(entries is [[_, _, _, _]] && Evaluation.Identity(entries[0][3]), "ordinaryToolDigest");

        return entries[0][3];
    }

    // A selected Work keeps its witness key private. Correlate the observed registration with
    // transport, host call IDs and the two native receipts. This does not issue an omission certificate.
    internal static JsonArray Pair(JsonArray callbacks, string work, string revision, string author, bool revoked)
    {
        var trace = ProbeEvidence.Messages(callbacks)
            .Where(row => row is not ["Metamagic", "callback", _, "fallback", ..]).ToArray();

        Require(trace is [["Metamagic", "callback", _, "register", _], ["Metamagic", "callback", _, ..]]
            && Transport.ValidId(trace[0][2]) && trace[0][2] == trace[1][2], "operatorCallback");

        string[] fields = trace[0][4].Split('|');

        Require(fields.Length == 10 && fields[0] == work && Transport.ValidId(work)
            && Transport.ValidId(fields[1]) && fields[2] == revision && Evaluation.Identity(revision)
            && fields[3] == author && fields[4] == "1" && Transport.ValidId(fields[5])
            && Transport.ValidId(fields[6]) && fields.Skip(7).All(v => Evaluation.Identity(v)), "operatorBinding");

        if (revoked)
        {
            Require(trace[1] is [_, _, _, "retired", "authorityChanged"], "operatorRevocation");

            return [];
        }

        Require(trace[1] is [_, _, _, "confirmed", _, _] && Transport.ValidId(trace[1][4])
            && trace[1][4] != fields[6] && Evaluation.Identity(trace[1][5]), "operatorConfirmation");

        var before = new JsonObject
        {
            ["work"] = work, ["attempt"] = fields[1], ["revision"] = revision, ["decision"] = fields[5],
            ["predecessor"] = fields[6], ["callback"] = trace[0][2],
        };

        var after = before.Copy();

        after["successor"] = trace[1][4];

        return new JsonArray(before, after);
    }

    private sealed class Comparison(InstalledHost host, ReadFixture scope, string marker, ScriptedProvider provider,
        Runtime runtime, CancellationToken token)
    {
        internal JsonArray Rows { get; } = [];

        // A bound session first ran on ordinary Wizard. Replay the committed selected turn under
        // its original key and require byte-identical frames, unchanged entries and no new dispatch.
        private async Task<(int Status, string Work, JsonArray Frames)> Replay(Trial item, JsonObject turn)
        {
            using var client = Transport.Client(host.Port, host.Key, 45);

            string key = Guid.NewGuid().ToString();

            async Task<(string Work, string Body)> Read()
            {
                using var message = new HttpRequestMessage(HttpMethod.Post, "/api/intelligence/ping-stream");

                message.Headers.Add("Idempotency-Key", key);

                message.Content = new StringContent(Compact(turn), System.Text.Encoding.UTF8, "application/json");

                using var response = await client.SendAsync(message, token);

                Require(response.IsSuccessStatusCode, "operatorReplayStatus");

                return (response.Headers.TryGetValues("X-Arcanum-Work-Id", out var ids) ? ids.Single() : "",
                    await response.Content.ReadAsStringAsync(token));
            }

            var first = await Read();

            string path = $"/api/sessions/{item.Session}/entries";

            var before = await Transport.PayloadAsync(host.Port, path, host.Key, token);

            int attempts = provider.Sends.Length;

            var replay = await Read();

            var after = await Transport.PayloadAsync(host.Port, path, host.Key, token);

            Require(first.Body == replay.Body && JsonNode.DeepEquals(before, after) && attempts == provider.Sends.Length, "operatorReplay");

            return (200, first.Work, new JsonArray(first.Body.Split('\n',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Transport.UniqueJson).ToArray()));
        }

        internal async Task Exercise(Control control, string selected, string? session = null, bool mixed = false)
        {
            var trial = new Trial(control, session ?? await scope.CreateSessionAsync(host, "operator", token));

            runtime.Add(trial);

            runtime.Mode = control;

            runtime.Inspections = 0;

            int start = provider.Sends.Length;

            int logCount = (await Transport.LogsAsync(host, token, true)).Count;

            var clock = Stopwatch.StartNew();

            async Task<(string Work, JsonArray Frames)> Submit(Trial item)
            {
                var turn = scope.Turn(item.Prompt, Model, item.Session, false, 459, 128, null);

                var (status, work, frames) = session is not null && control == Control.Eligible
                    ? await Replay(item, turn) : await Transport.PingAsync(host, turn, token, 45);

                Require(provider.Error is null, provider.Error ?? "operatorProvider");

                Require(status == 200 && Transport.ValidId(work) && Transport.Terminal(frames)
                    && Transport.CompletedUsage(frames).Count == item.Calls.Count, "operatorTurn");

                return (work, frames);
            }

            if (mixed)
            {
                var peer = new Trial(Control.ScopeMiss, await scope.CreateSessionAsync(host, "mixed", token));

                runtime.Add(peer);

                // Keep a simultaneous out-of-scope turn in its provider call until the selected
                // Work settles. At the revocation boundary this also proves withdrawal under load.
                peer.Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                peer.Hold = release.Task;

                var other = Submit(peer);

                (string Work, JsonArray Frames) result;

                try
                {
                    await Task.WhenAny(peer.Started.Task, other).WaitAsync(TimeSpan.FromSeconds(20), token);

                    Require(peer.Started.Task.IsCompletedSuccessfully, "mixedAdmission");

                    result = await Submit(trial);

                    Require(!other.IsCompleted, "mixedOverlap");
                }
                finally
                {
                    release.TrySetResult();
                }

                var concurrent = await other;

                Require(result.Work != concurrent.Work && peer.Calls is [0]
                    && !concurrent.Frames.Any(e => e!["type"].Text() == "toolCall"), "mixedIsolation");

                await Verify(trial, result.Work, result.Frames);

                Rows.Add((JsonNode)new JsonObject
                {
                    ["selected"] = selected, ["actual"] = "ordinary", ["control"] = "scopeMiss", ["mixed"] = true,
                    ["session"] = "fresh", ["physicalRequests"] = 1, ["offered"] = false, ["confirmedGuardedReads"] = 0,
                });
            }
            else
            {
                var result = await Submit(trial);

                await Verify(trial, result.Work, result.Frames);
            }

            async Task Verify(Trial run, string work, JsonArray frames)
            {
                long elapsed = clock.ElapsedMilliseconds;

                bool checksLease = control is Control.Drift or Control.Changed or Control.Unavailable or Control.Eligible or Control.Revoke;

                Require(!checksLease || runtime.Inspections > 0, "operatorLease");

                if (control == Control.Changed) Require(runtime.Inspections == 2, "operatorPendingDrift");

                if (control == Control.Revoke) await runtime.Revoked.Task.WaitAsync(TimeSpan.FromSeconds(10), token);

                var logs = await Transport.LogsAsync(host, token, true);

                var added = new JsonArray([.. logs.Take(logs.Count - logCount).Select(r => r!.DeepClone())]);

                var messages = ProbeEvidence.Messages(added);

                if (checksLease || control == Control.ScopeMiss)
                    Require(messages.Count(row => row is ["Metamagic", "applicability", _, _, _] && row[2] == selected
                        && row[3] == (control == Control.ScopeMiss ? "ordinary" : "applied")) == 1, "operatorAdmission");

                if (mixed)
                    Require(messages.Count(row => row is ["Metamagic", "applicability", _, "ordinary", _]
                        && row[2] == selected) == 1, "operatorScopeMiss");

                Require(provider.Sends.Length - start == run.Calls.Count + (mixed ? 1 : 0), "operatorRequests");

                if (control is Control.Prime or Control.ScopeMiss)
                    Require(run.Calls is [0] && !frames.Any(e => e!["type"].Text() == "toolCall"), "ordinaryInteraction");
                else
                    await VerifyRead(run, work, frames, added, selected);

                Rows.Add((JsonNode)new JsonObject
                {
                    ["selected"] = selected, ["actual"] = run.Complete ? selected : "ordinary",
                    ["control"] = JsonNamingPolicy.CamelCase.ConvertName(control.ToString()),
                    ["session"] = session is not null && control == Control.Eligible ? "bound" : "fresh",
                    ["resumedWithoutExtraEffect"] = session is not null && control == Control.Eligible,
                    ["mixed"] = mixed, ["physicalRequests"] = run.Calls.Count, ["offered"] = run.Prepared,
                    ["leaseChecks"] = runtime.Inspections, ["elapsedMs"] = elapsed,
                    ["confirmedGuardedReads"] = run.Complete ? 1 : 0,
                });
            }
        }

        private async Task VerifyRead(Trial trial, string work, JsonArray frames, JsonArray logs, string revision)
        {
            Require(trial.Complete ? trial.Calls is [0, 2] : trial.Calls is [0, 1, 2], "operatorSequence");

            string[] values = ["READY", marker];

            var calls = Transport.NativeReads(frames, [], [ReadProof.Ready, ReadProof.Result], values, false, true);

            Require(calls[0] == "first_" + trial.Id && (trial.Complete ? calls[1].StartsWith("metamagic_", StringComparison.Ordinal)
                : calls[1] == "second_" + trial.Id), "operatorProvenance");

            var entries = (await Transport.PayloadAsync(host.Port, $"/api/sessions/{trial.Session}/entries", host.Key, token)).AsArray();

            var turn = new JsonArray([.. entries.Take(6).Select(entry => entry!.DeepClone())]);

            var (results, exact) = Transport.Session(turn, calls, values, marker);

            Require(exact && turn[^1]!["content"].Text().Contains(trial.Id, StringComparison.Ordinal), "operatorEntries");

            string[] wards = frames.Select(frame => frame!["type"].Text()).Where(kind => kind is "warded" or "wardResolved").ToArray();

            Require(wards is ["warded", "wardResolved", "warded", "wardResolved"], "operatorWard");

            var callbacks = new JsonArray([.. logs.Where(e => e!["message"].Text().StartsWith("Metamagic callback ",
                StringComparison.Ordinal)).Select(e => e!.DeepClone())]);

            if (!trial.Prepared)
            {
                Require(callbacks.Count == 0, "unexpectedCallback");

                return;
            }

            string author = Transport.CompletedUsage(frames)[0]!["modelCallId"].Text();

            var pair = Pair(callbacks, work, revision, author, !trial.Complete);

            if (!trial.Complete) return;

            // Remove only the independent scope miss when exercising mixed admission.
            var trace = new JsonArray([.. logs.Where(entry => !entry!["message"].Text().Replace("\"", "")
                .StartsWith($"Metamagic applicability {revision} ordinary ", StringComparison.Ordinal)).Select(entry => entry!.DeepClone())]);

            var raw = new JsonObject
            {
                ["workId"] = work, ["hostEvents"] = frames.DeepClone(), ["logs"] = trace, ["callbackLogs"] = callbacks,
            };

            Require(ReadStages.Validate(raw, revision, true, true, []) == pair[0]!["attempt"].Text(), "operatorStages");

            var path = $"/api/sessions/{trial.Session}/tool-invocations/";

            var receipts = new Dictionary<string, JsonObject>();

            foreach (string id in new[] { pair[0]!["predecessor"].Text(), pair[1]!["successor"].Text() })
                receipts.Add(id, (await Transport.PayloadAsync(host.Port, path + id, host.Key, token)).AsObject());

            Require(ProbeEvidence.CertifiedPair(pair, calls, results, [.. trial.Calls], revision, work, id => receipts[id]),
                "operatorReceipts");
        }
    }
}
