using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Operator
{
    private const string Model = "fixture:local";

    private const string Version = "0.1.0";

    private const int SendLimit = 48;

    private static readonly string ModelDigest = Hash("operator-script");

    private enum Control { Prime, ScopeMiss, Eligible, Drift, Changed, Unavailable, Revoke, Disabled }

    private sealed class Trial(Control kind, string session)
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");

        internal readonly Control Kind = kind;

        internal readonly string Session = session;

        internal readonly List<int> Calls = [];

        internal bool Prepared => Kind is Control.Eligible or Control.Changed or Control.Revoke;

        internal bool Complete => Kind == Control.Eligible;

        internal string Prompt => Id + (Kind switch
        {
            Control.Prime => " Return READY.",
            Control.ScopeMiss => " Return READY without reading any files.",
            _ => " Read line 1 of `docs/ready.txt`. Only if successful read line 1 of `docs/result.txt` and return that value.",
        });

        internal TaskCompletionSource? Started;

        internal Task? Hold;
    }

    // One private loopback runtime and the same model contract for all ordinary and selected turns.
    private sealed class Runtime(string marker)
    {
        private readonly ConcurrentDictionary<string, Trial> _trials = new();

        internal volatile Control Mode;

        internal int Inspections;

        internal Func<Task>? Revoke;

        internal readonly TaskCompletionSource Revoked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Add(Trial trial) => Require(_trials.TryAdd(trial.Id, trial), "operatorDuplicate");

        internal async Task<JsonObject?> Inspect(string path)
        {
            if (path == "/api/version") return new() { ["version"] = Version };

            int inspected = Interlocked.Increment(ref Inspections);

            if (Mode == Control.Unavailable) return null;

            // The second lease inspection follows callback registration and precedes consumption.
            if (Mode == Control.Revoke && inspected == 2)
            {
                try
                {
                    await Revoke!();

                    Revoked.TrySetResult();
                }
                catch (Exception error)
                {
                    Revoked.TrySetException(error);

                    return null;
                }
            }

            return new()
            {
                ["models"] = new JsonArray(new JsonObject
                {
                    ["name"] = Model, ["digest"] = Mode == Control.Drift || (Mode == Control.Changed && inspected > 1)
                        ? Hash("drift") : ModelDigest
                }),
            };
        }

        internal async Task<JsonObject> Respond(JsonObject request, int results, int ordinal, CancellationToken token)
        {
            var messages = request["messages"]!.AsArray();

            string prompt = Compact(messages.Last(m => m!["role"].Text() == "user"));

            var trial = _trials.Values.Single(item => prompt.Contains(item.Id, StringComparison.Ordinal));

            bool offered = ScriptedProvider.Properties(request, "read_file").ContainsKey("metamagic");

            bool first = trial.Calls.Count == 0;

            Require(offered == (trial.Prepared && (trial.Complete || first)), "operatorNegotiation");

            trial.Calls.Add(results);

            if (first)
            {
                Require(results == 0 && !Compact(messages).Contains(marker, StringComparison.Ordinal), "operatorLeak");

                trial.Started?.TrySetResult();

                if (trial.Hold is not null) await trial.Hold.WaitAsync(TimeSpan.FromSeconds(20), token);

                if (trial.Kind is Control.Prime or Control.ScopeMiss) return ScriptedProvider.Answer("READY");

                var read = ReadProof.Ready;

                if (offered) read["metamagic"] = ReadProof.Proposal;

                return ScriptedProvider.Call("first_" + trial.Id, "read_file", read);
            }

            if (!trial.Complete && results == 1 && trial.Calls.Count == 2)
                return ScriptedProvider.Call("second_" + trial.Id, "read_file", ReadProof.Result);

            Require(results == 2 && Compact(messages).Contains(marker, StringComparison.Ordinal), "operatorMarker");

            return ScriptedProvider.Answer(marker);
        }
    }
}
