using System.Text.Json.Nodes;
using Xunit;
using static RetroDownfall.Arcanum.Metamagic.CallbackTests;
using static RetroDownfall.Arcanum.Metamagic.Transport;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

/// <summary>Synthetic transport, host and receipt evidence. Each source can be perturbed independently.</summary>
internal sealed class ProbeTurn
{
    private readonly JsonArray receipts = Receipts();

    private readonly JsonArray callbacks = [];

    private readonly List<string> stages = [];

    private readonly string revision;

    private readonly IProbe probe;

    private readonly string mode;

    private readonly string marker;

    internal JsonObject Raw { get; } = new() { ["model"] = "fixture", ["workId"] = Id(1), ["turnHttpStatus"] = 200 };

    internal JsonArray Sends { get; } = [];

    internal JsonArray Events { get; } = [];

    internal JsonArray Entries { get; } = new(new JsonObject { ["role"] = "user" });

    internal (JsonObject Checks, JsonObject Costs) Inspect() =>
        probe.InspectArm(Raw, mode, marker, Key, id => receipts.Single(r => r!["receiptId"].Text() == id)!.AsObject());

    private ProbeTurn(IProbe observer, string arm, string answer, string rev)
    {
        probe = observer;

        mode = arm;

        marker = answer;

        revision = rev;

        Raw["callbackLogs"] = callbacks;

        Raw["physicalSends"] = Sends;

        Raw["hostEvents"] = Events;

        Raw["sessionEntries"] = Entries;
    }

    private static JsonObject Log(string line) => new() { ["message"] = "Metamagic " + line };

    private void Complete()
    {
        Events.Add((JsonNode)new JsonObject { ["type"] = "result" });

        Entries.Insert(0, new JsonObject { ["role"] = "assistant", ["content"] = marker });

        probe.CaptureStages(Raw, new JsonArray(stages.AsEnumerable().Reverse().Select(s => (JsonNode)Log(s)).ToArray()));
    }

    private void Native(int index, bool reused, JsonObject read, string value, bool missing)
    {
        string call = reused && (index < 2 || mode.StartsWith("selector-", StringComparison.Ordinal)) ? Calls[index] : "actor-" + index;

        Events.Add((JsonNode)new JsonObject
        {
            ["type"] = "toolCall",
            ["toolCall"] = new JsonObject { ["callId"] = call, ["name"] = "read_file", ["argumentsJson"] = Wire.Compact(read) },
        });

        var result = new JsonObject
        {
            ["type"] = "toolResult", ["toolCall"] = new JsonObject { ["callId"] = call }, ["data"] = value,
        };

        if (missing) result["toolOutcome"] = new JsonObject { ["code"] = "notFound" };

        Events.Add((JsonNode)result);

        Entries.Insert(0, new JsonObject { ["role"] = "assistant", ["toolName"] = "read_file", ["toolCallId"] = call });

        Entries.Insert(0, new JsonObject
        {
            ["role"] = "system", ["content"] = $"[ToolResult: {value}]", ["id"] = index < receipts.Count ? receipts[index]!["resultEntryId"].Text() : Id(150 + index),
        });
    }

    private JsonObject Send(int index, bool reused, JsonObject? actor)
    {
        var calls = new JsonArray();

        if (actor != null)
            calls.Add((JsonNode)new JsonObject { ["id"] = reused && index == 0 ? Calls[index] : "actor-" + index, ["name"] = "read_file", ["arguments"] = actor });

        var send = new JsonObject
        {
            ["priorToolResults"] = index, ["attempted"] = true, ["forwarded"] = true, ["status"] = 200, ["markerPresent"] = actor == null,
            ["reply"] = new JsonObject
            {
                ["modelNames"] = new JsonArray("fixture"), ["toolCalls"] = calls, ["content"] = actor == null ? marker : "",
                ["usage"] = new JsonObject { ["prompt_tokens"] = 10, ["completion_tokens"] = 2, ["total_tokens"] = 12 },
            },
        };

        Events.Insert(Sends.Count, new JsonObject
        {
            ["type"] = "providerCall",
            ["providerCall"] = new JsonObject
            {
                ["phase"] = "completed", ["modelCallId"] = Id(3 + Sends.Count),
                ["usage"] = new JsonObject { ["inputTokens"] = 10, ["outputTokens"] = 2, ["totalTokens"] = 12 },
            },
        });

        Sends.Add((JsonNode)send);

        return send;
    }

    private void Fallback(int index, int author, string outcome) =>
        callbacks.Insert(0, Log($"callback {Id(30 + index)} fallback {Id(1)}|{Id(2)}|{revision}|{Id(author)}|{index + 1} {outcome}"));

    private void Callback(int i, string literal, string plan)
    {
        string id = Id(20 + i);

        string binding = $"{Id(1)}|{Id(2)}|{revision}|{Id(3)}|{i + 1}|{Id(10 + i)}|{receipts[i]!["receiptId"]}|{plan}|{Seal(Key, "action-v1", literal)}";

        string tag = Seal(Key, "register", id, binding);

        string successor = receipts[i + 1]!["receiptId"].Text();

        callbacks.Insert(0, Log($"callback {id} register {binding}|{tag}"));

        callbacks.Insert(0, Log($"callback {id} confirmed {successor} {Seal(Key, "confirmed", tag, successor)}"));
    }

    internal static ProbeTurn MissingFile(SustainedProbe observer, SustainedCase fixture, bool retained)
    {
        string revision = Manifest.Revision(observer.Manifest);

        var turn = new ProbeTurn(observer, observer.Mode, fixture.Answer, revision);

        JsonObject actor = Arg(fixture.Paths[0]);

        if (retained)
        {
            actor["metamagic"] = new JsonObject
            {
                ["version"] = 1, ["when"] = "readRangeCompleted",
                ["action"] = new JsonObject { ["tool"] = "read_file", ["arguments"] = Arg(fixture.Files.Keys.Single()) },
            };

            turn.stages.AddRange([$"applicability {revision} applied 16", $"proposal {Id(2)} 0 retained",
                $"input {Id(2)} 0 notRequested", $"settlement {Id(2)} 0 0 retained", $"guard {Id(2)} 0 notRequested"]);

            turn.Fallback(0, 3, "retained");
        }

        turn.Native(0, false, Arg(fixture.Paths[0]), "missing-file-error", true);

        turn.Send(0, false, actor)["offered"] = retained;

        turn.Send(1, false, null)["offered"] = false;

        foreach (var send in turn.Sends) send!["declarationMatched"] = true;

        turn.Complete();

        return turn;
    }

    internal static ProbeTurn Batch(SustainedProbe probe, bool serial, string answer)
    {
        var revision = Manifest.Revision(probe.Manifest);

        var (files, _) = probe.Fixture("");

        var turn = new ProbeTurn(probe, probe.Mode, answer, revision);

        var paths = files.Keys.Reverse().ToArray();

        var request = Wire.Parse("""
            {"messages":[{"role":"user","content":"release"}],"max_tokens":1024,"reasoning_effort":"low","tools":[{"function":{
            "name":"read_file","parameters":{"properties":{}}}}]}
            """);

        if (probe.Manifest != null)
        {
            turn.stages.Add($"applicability {revision} applied 34");

            request["parallel_tool_calls"] = true;
        }

        for (int i = 0; i < paths.Length; i++)
        {
            var read = Arg(paths[i]);

            turn.Native(i, false, read, files[paths[i]], false);

            if (!serial && i > 0)
            {
                turn.Sends[0]!["reply"]!["toolCalls"]!.AsArray().Add((JsonNode)new JsonObject
                {
                    ["name"] = "read_file", ["id"] = "actor-" + i, ["arguments"] = read,
                });

                continue;
            }

            turn.Send(i, false, read);

            if (probe.Manifest == null) continue;

            turn.stages.AddRange([$"proposal {Id(2)} {i} notOffered", $"input {Id(2)} {i} notRequested",
                $"settlement {Id(2)} {i} 0 notOffered", $"guard {Id(2)} {i} notRequested"]);

            turn.Fallback(i, 3 + i, "notOffered");
        }

        turn.Send(paths.Length, false, null);

        foreach (var send in turn.Sends)
        {
            foreach (var (key, value) in probe.Observe(request, "")) send![key] = value?.DeepClone();

            request.Remove("parallel_tool_calls");

            foreach (var call in send!["reply"]!["toolCalls"]!.AsArray())
            {
                string id = call!["id"].Text();

                request["messages"]!.AsArray().Add((JsonNode)new JsonObject
                {
                    ["role"] = "assistant", ["tool_calls"] = new JsonArray(new JsonObject { ["id"] = id }),
                });

                request["messages"]!.AsArray().Add((JsonNode)new JsonObject { ["role"] = "tool", ["tool_call_id"] = id });
            }
        }

        turn.Complete();

        return turn;
    }

    internal static ProbeTurn Read(string kind, string proposal, bool reuse, bool offered = true, bool conditional = false, bool precise = false)
    {
        var fixture = ReadCase.Create(new() { ["kind"] = kind, ["variant"] = 0, ["id"] = Wire.Hash(kind + "-0") });

        var manifest = new JsonObject { ["plan"] = proposal == "retained" ? "retained" : "guarded", ["scope"] = offered ? "always" : "knownPair", ["prompt"] = "hint" };

        if (conditional)
        {
            manifest["prompt"] = precise ? "precise" : "conditional";

            manifest["scope"] = "knownPair";
        }

        string rev = new('c', 64);

        var observer = new UncoachedProbe(fixture, manifest, rev, () => true, "low", 1024);

        var turn = new ProbeTurn(observer, "search-v2", fixture.Answer, rev);

        turn.stages.Add($"applicability {rev} {(offered ? "applied" : "ordinary")} 7");

        var request = Wire.Parse("""
            {"messages":[{"role":"user","content":"release"}],"max_tokens":1024,"reasoning_effort":"low","tools":[{"function":{
            "name":"read_file","parameters":{"properties":{}}}}]}
            """);

        var function = request["tools"]![0]!["function"]!;

        if (offered)
        {
            function["description"] = conditional ? Manifest.ConditionalInstruction : UncoachedProbe.Hint;

            function["parameters"]!["properties"]!["metamagic"] = new JsonObject();
        }

        for (int i = 0; i < fixture.Paths.Length; i++)
        {
            string path = fixture.Paths[i];

            turn.Native(i, reuse, Arg(path), fixture.Files.GetValueOrDefault(path, "file not found"), kind == "failed");

            string state = i == 0 ? proposal : conditional ? "notOffered" : "absent";

            if (i == 0 || !reuse)
            {
                var actor = Arg(path);

                if (state is not ("absent" or "notOffered"))
                    actor["metamagic"] = new JsonObject
                    {
                        ["version"] = 1, ["when"] = "readRangeCompleted",
                        ["action"] = new JsonObject { ["tool"] = "read_file", ["arguments"] = Arg(fixture.Target) },
                    };

                turn.Send(i, reuse, actor);

                if (!offered) continue;

                string input = state switch { "authored" => "bound", "inputUnavailable" => "unavailable", _ => "notRequested" };

                turn.stages.AddRange([$"proposal {Id(2)} {i} {state}", $"input {Id(2)} {i} {input}"]);
            }

            if (i == 0 && reuse)
            {
                turn.stages.AddRange([$"settlement {Id(2)} 0 1 reserved", $"guard {Id(2)} 0 passed",
                    $"handoff {Id(2)} 0 consumed", $"dispatch {Id(2)} 0 confirmed"]);

                string action = "read_file:1:1:" + fixture.Target;

                turn.Callback(i, action, Seal(Key, "plan-v1", "read_file:1:1:" + path, "readRangeCompleted", action));
            }
            else
            {
                string outcome = reuse ? "consumed" : state == "authored" ? "guardMiss" : state;

                turn.stages.AddRange([$"settlement {Id(2)} {i} 0 {outcome}", $"guard {Id(2)} {i} {(state == "authored" ? "missed" : "notRequested")}"]);

                turn.Fallback(i, reuse ? 3 : 3 + i, outcome);
            }
        }

        turn.Send(fixture.Paths.Length, reuse, null);

        foreach (var send in turn.Sends)
        {
            foreach (var (key, value) in observer.Observe(request, "")) send![key] = value?.DeepClone();

            if (conditional)
            {
                function["description"] = offered && precise ? Manifest.ResponseInstruction : "";

                function["parameters"]!["properties"]!.AsObject().Remove("metamagic");
            }
        }

        turn.Complete();

        return turn;
    }

    internal static ProbeTurn Selector(string policy, string reply)
    {
        const string marker = "L001 R002";

        string revision = policy switch
        {
            "abstain" => "f907e09413560efb92ab21e9b170de78c184ef1dcc715fc9db026c924492e048",
            "fixed" => "e5734f0f49ad11fcd36034130493d52c6da621723eb4713de8a78a832baafb92",
            _ => "74d9dfd0bf9ce7d7e45a6734e81b5b57ab32a5af01e6ef8b275da7f13439565b",
        };

        bool paid = policy == "fast", shorter = paid && reply == "b";

        bool reuse = policy == "fixed" || paid && reply != "abstain";

        string outcome = paid ? reuse ? "selected" : "declined" : policy;

        var observer = new SelectionProbe();

        var turn = new ProbeTurn(observer, $"selector-{policy}-v2", marker, revision);

        var (files, prompt) = observer.Fixture(marker);

        var steps = prompt.Split('\n').Skip(1).Take(3).Select(line => Wire.Parse(line[line.IndexOf('{')..])).ToArray();

        JsonObject[] reads = [ReadProof.Ready, steps[shorter ? 2 : 1], steps[shorter ? 1 : 2]];

        string plan = Wire.Hash("""
            ["arcanum.metamagic.plan.v2.independent",["root","docs/ready.txt",1,1,[]],["b","docs/result.txt",1,2,[["root","readRangeCompleted"]]],["c","docs/third.txt",1,1,[["root","readRangeCompleted"]]]]
            """);

        turn.stages.AddRange([$"proposal {Id(2)} 0 authored", $"boundary {Id(2)} 0 {Id(1)} {revision} {Id(3)}",
            $"selection {Id(2)} 0 2 {outcome} " + (paid ? "1 50 6 5 2836" : "0 -1 -1 0 -1")]);

        if (paid) turn.stages.Add($"charge {Id(2)} 0 {Id(773).Replace("-", "")}");

        for (int i = 0; i < 3; i++)
        {
            var read = reads[i];

            turn.Native(i, reuse, read, files[read["relativePath"].Text()], false);

            if (i == 0 || !reuse) turn.Send(i, reuse, steps[i]);

            if (!reuse)
            {
                if (i != 0) turn.stages.Add($"proposal {Id(2)} {i} absent");

                string result = i == 0 ? outcome : "absent";

                turn.stages.Add($"settlement {Id(2)} {i} {(i == 0 ? 2 : 0)} {result}");

                turn.Fallback(i, 3 + i, result);
            }
            else if (i < 2)
            {
                turn.stages.AddRange([$"settlement {Id(2)} {i} {2 - i} reserved", $"handoff {Id(2)} {i} consumed"]);

                var next = reads[i + 1];

                string action = $"read_file:1:{next["endLine"]}:{next["relativePath"]}";

                turn.Callback(i, action, Seal(Key, "plan-v2", plan, (shorter ? "cb" : "bc")[i].ToString()));
            }
            else
            {
                turn.stages.Add($"settlement {Id(2)} 2 0 planComplete");

                turn.Fallback(i, 3, "planComplete");
            }
        }

        turn.Send(3, reuse, null);

        turn.Sends[0]!["metamagicDeclaration"] = Wire.Parse("""{"properties":{"version":{"const":2},"order":{"enum":["independent"]}}}""");

        foreach (var send in turn.Sends)
            send!["markers"] = new JsonArray(send["priorToolResults"].Number() >= 2, send["priorToolResults"].Number() == 3);

        if (paid)
        {
            var selector = Wire.Parse("""
                {"attempted":true,"forwarded":true,"status":200,"priorToolResults":0,"requestBytes":500,
                 "selectorRequest":true,"markers":[false,false],"reply":{"modelNames":["fixture"],"toolCalls":[],
                 "finishReasons":["stop"],"usage":{"prompt_tokens":50,"completion_tokens":6,"total_tokens":56}}}
                """);

            selector["reply"]!["content"] = Wire.Compact(new JsonObject { ["id"] = reply });

            turn.Sends.Insert(1, selector);
        }

        turn.Complete();

        return turn;
    }

    internal static ProbeTurn History(string mode)
    {
        const string answer = "disposable-marker";

        bool guarded = mode is "guarded" or "history-combined-v2";

        string revision = mode == "guarded" ? Wire.Contract("Metamagic.Evaluation.v1.json")["graphs"]!["guarded"].Text()
            : "fbe7545429bfe0265196d43a6f759505a5e8308b441329b7317b5face6b07b69";

        var probe = new HistoryProbe("none", 1024);

        var turn = new ProbeTurn(probe, mode, answer, revision);

        var (files, _) = probe.Fixture(answer);

        var request = Wire.Parse("""
            {"messages":[{"role":"system"}],"max_completion_tokens":1024,"reasoning_effort":"none"}
            """);

        var messages = request["messages"]!.AsArray();

        messages[0]!["content"] = HistoryProbe.Guide;

        for (int i = 0; i <= 5; i++)
        {
            JsonObject? read = i < 5 ? Arg(files.Keys.ElementAt(i)) : null;

            if (!guarded || i != 1)
            {
                var args = read?.Copy();

                if (guarded && i == 0) args!["metamagic"] = ReadProof.Proposal;

                var send = turn.Send(i, guarded, args);

                send["markerPresent"] = i >= 2;

                if (guarded && (i == 0 || mode == "guarded"))
                    send["metamagicDeclaration"] = new JsonObject { ["type"] = "object" };

                send["wire"] = probe.Observe(request, answer)["wire"]!.DeepClone();
            }

            if (i == 5) break;

            string value = files.Values.ElementAt(i);

            turn.Native(i, guarded, read!, value, false);

            messages.Add((JsonNode)new JsonObject
            {
                ["role"] = "assistant", ["tool_calls"] = new JsonArray(new JsonObject { ["id"] = Id(50 + i) }),
            });

            messages.Add((JsonNode)new JsonObject
            {
                ["role"] = "tool", ["tool_call_id"] = Id(50 + i),
                ["content"] = i >= 3 && mode.EndsWith("-v2", StringComparison.Ordinal) ? "[Exact duplicate of read 3]" : value,
            });

            if (guarded && i == 0)
            {
                const string action = "read_file:1:1:docs/result.txt";

                turn.Callback(0, action, Seal(Key, "plan-v1", "read_file:1:1:docs/ready.txt", "readRangeCompleted", action));
            }
            else if (guarded) turn.Fallback(i, 2 + i, i == 1 ? "consumed" : "noPlan");
        }

        turn.Complete();

        return turn;
    }
}
