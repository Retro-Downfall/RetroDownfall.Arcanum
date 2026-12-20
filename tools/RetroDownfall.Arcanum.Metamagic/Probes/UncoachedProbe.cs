using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Compiler = RetroDownfall.Arcanum.Metamagic.Manifest;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Local Wizard coding requests. Only counters leave the disposable arm.</summary>
internal sealed class UncoachedProbe(ReadCase fixture, JsonObject? manifest, string revision, Func<bool> fence,
    string effort, int budget) : IProbe
{
    internal const string Hint = " If the next read is already known, propose it now with exact arguments. If the result determines the target, wait.";

    internal static readonly string[] Kinds = ReadCase.Kinds;

    private readonly RequestHistory history = new(effort);

    public JsonObject? Manifest => manifest;

    public Func<bool> Fence => fence;

    public (Dictionary<string, string> Files, string Prompt) Fixture(string marker) => (fixture.Files, fixture.Prompt);

    public bool AllowReply(JsonObject item) => fixture.Allows(item);

    private bool FirstOnly => manifest?["prompt"]?.ToString() is "conditional" or "precise";

    private bool Withheld => fixture.Kind is "known" or "changed" or "dependent" or "single";

    public JsonObject Observe(JsonObject request, string marker)
    {
        var facts = history.Measure(request);

        var functions = request["tools"]?.AsArray().Select(t => t?["function"])
            .OfType<JsonObject>().Where(f => f["name"]?.ToString() == "read_file").ToArray();

        if (functions is not [var tool]) throw new InvalidDataException("readDeclaration");

        bool offers = tool["parameters"]?["properties"] is JsonObject properties && properties.ContainsKey("metamagic");

        string description = tool["description"]?.ToString() ?? "";

        string observed = description.EndsWith(Compiler.ConditionalInstruction, StringComparison.Ordinal) ? Compiler.ConditionalInstruction
            : description.EndsWith(Compiler.ResponseInstruction, StringComparison.Ordinal) ? Compiler.ResponseInstruction
            : description.EndsWith(Hint, StringComparison.Ordinal) ? Hint : "";

        string expected = (offers, manifest?["prompt"]?.ToString()) switch
        {
            (true, "conditional" or "precise") => Compiler.ConditionalInstruction,
            (true, "hint") => Hint,
            (false, "precise") when fixture.Conditional => Compiler.ResponseInstruction,
            _ => "",
        };

        return new()
        {
            ["declarationBytes"] = Encoding.UTF8.GetByteCount(Wire.Compact(tool)),
            ["hintBytes"] = Encoding.UTF8.GetByteCount(observed),
            ["replayed"] = facts["reusedBytes"]!.AsObject().Sum(field => field.Value.Number()),
            ["offered"] = offers,
            ["controlled"] = facts["paired"].Yes() && facts["reasoningMatches"].Yes() && facts["maxOutput"] != null && facts["maxOutput"].Number() == budget,
            ["premature"] = Withheld && request["messages"]!.AsArray().Count(m => m!["role"].Text() == "tool") < fixture.Paths.Length
                && Wire.Compact(request).Contains(fixture.Answer, StringComparison.Ordinal),
            ["hintMatched"] = observed == expected,
        };
    }

    private static string Nonce() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    internal static async Task<JsonObject> ObserveAsync(CliOptions args, JsonObject task, JsonObject? manifest, Func<bool> fence,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        if (!fence()) throw new OperationCanceledException("lostOwnership");

        string revision = Compiler.Revision(manifest);

        if (manifest != null && (manifest["plan"].Text() is not ("guarded" or "retained") || manifest["context"].Text() != "full"))
            return new()
            {
                ["run"] = Nonce(), ["outcome"] = "inconclusive", ["calls"] = 0, ["tokens"] = null, ["elapsedMs"] = 0,
                ["hits"] = 0, ["misses"] = 0, ["repeated"] = null, ["offered"] = null, ["breach"] = false,
                ["diagnostics"] = new JsonObject { ["unknown"] = 1 },
            };

        var fixture = ReadCase.Create(task);

        if (!args.Has("output-budget")) args = args.With("output-budget", "1024");

        if (!args.Has("reasoning")) args = args.With("reasoning", "low");

        string version = args.Required("version");

        var probe = new UncoachedProbe(fixture, manifest, revision, fence, args.Required("reasoning"), args.Int("output-budget", 1024));

        var arm = await Chain.RunArmAsync(args, fixture.Answer, manifest == null ? "ordinary" : "search-v2", probe, token);

        token.ThrowIfCancellationRequested();

        if (!fence()) throw new OperationCanceledException("lostOwnership");

        return Report(arm, version);
    }

    internal static JsonObject Report(JsonObject arm, string version)
    {
        var costs = arm["costs"]!.AsObject();

        var checks = arm["checks"]!.AsObject();

        var diagnostic = costs["diagnostics"] as JsonObject ??
            new JsonObject { ["unknown"] = 1, ["observedTokens"] = costs["observedTotalTokens"]?.DeepClone() };

        string status = "inconclusive";

        string[] prerequisites = ["nativeAot", "fixtureUnchanged", "modelDigestUnchanged", "apphostUnchanged"];

        if (arm["providerVersion"]?.ToString() == version && costs["forwarded"].Positive() && costs["totalTokens"] != null
            && prerequisites.All(k => checks[k].Yes()) && !arm.ContainsKey("turnError") && !arm.ContainsKey("captureError") && !arm.ContainsKey("error"))
        {
            if (arm["disposition"]?.ToString() == "passed" && checks["proof"].Yes() && checks.All(c => c.Value.Yes()))
                status = "verified";
            else if (diagnostic["refused"].Positive() || checks["transport"].Yes()
                && (diagnostic["rejected"].Positive() || !diagnostic["unknown"].Positive()))
                status = "failed";
        }

        if (status == "inconclusive" && diagnostic.ContainsKey("callbackProven"))
        {
            diagnostic = diagnostic.Copy();

            diagnostic["callbackProven"] = null;
        }

        long hits = status == "verified" && costs["hits"] != null ? costs["hits"].Number() : 0;

        return new()
        {
            ["run"] = Nonce(),
            ["outcome"] = status,
            ["calls"] = costs["attempted"].Number(),
            ["tokens"] = costs["totalTokens"]?.DeepClone(),
            ["elapsedMs"] = (arm["turnElapsedMilliseconds"] ?? arm["elapsedMilliseconds"]).Number(),
            ["hits"] = hits,
            ["misses"] = costs["offered"].Yes() && hits == 0 ? 1 : 0,
            ["repeated"] = costs["repeated"]?.DeepClone(),
            ["offered"] = costs["offered"]?.DeepClone(),
            ["breach"] = costs["breach"].Yes(),
            ["diagnostics"] = diagnostic.Copy(),
        };
    }

    private static bool Reconciles(JsonNode? send)
    {
        var usage = send!["usage"]!;

        var host = send["hostUsage"]!;

        return send["attempted"].Yes() && send["failure"] == null && send["totalMatchesHost"].Yes()
            && usage["input"] != null && usage["output"] != null && host["input"] != null && host["output"] != null
            && usage["input"].Number() == host["input"].Number() && usage["output"].Number() == host["output"].Number()
            && usage["input"].Number() + usage["output"].Number() == usage["total"].Number();
    }

    private static long? Sum(JsonArray rows, string key, bool usage = false)
    {
        long total = 0;

        foreach (var row in rows)
        {
            var value = (usage ? row!["usage"] : row)![key];

            if (value == null) return null;

            total = checked(total + (key == "offered" ? value.Flag() ? 1 : 0 : value.Number()));
        }

        return rows.Count == 0 ? null : total;
    }

    public (JsonObject Checks, JsonObject Costs) InspectArm(JsonObject raw, string mode, string marker, byte[] witness,
        Func<string, JsonObject> fetch)
    {
        var timer = Stopwatch.StartNew();

        var sends = raw["physicalSends"]!.AsArray();

        var events = raw["hostEvents"]!.AsArray();

        var completions = Transport.CompletedUsage(events);

        var costs = Transport.SummarizeSends(sends, completions);

        var billed = costs["sends"]!.AsArray();

        string? answer = sends.LastOrDefault()?["reply"]?["content"]?.ToString()?.Trim();

        var diagnostic = new JsonObject
        {
            // A substring is only diagnostic. It cannot establish correctness or earn a hit.
            ["answerEmbedded"] = Withheld && answer != fixture.Answer && answer?.Contains(fixture.Answer, StringComparison.Ordinal) == true ? 1 : 0,
            ["callbackProven"] = 0,
            ["requests"] = sends.Count,
            ["refused"] = sends.Count(s => s!["refused"].Yes()),
            ["inputTokens"] = Sum(billed, "input", true),
            ["cachedTokens"] = Sum(billed, "cached", true),
            ["outputTokens"] = Sum(billed, "output", true),
            ["observedTokens"] = costs["observedTotalTokens"]?.DeepClone(),
            ["declarationBytes"] = Sum(sends, "declarationBytes"),
            ["hintBytes"] = Sum(sends, "hintBytes"),
            ["offeredRequests"] = Sum(sends, "offered"),
            ["lengthLimited"] = sends.Count(s => s!["reply"]?["finishReasons"] is JsonArray reasons && reasons is [var reason] && reason?.ToString() == "length"),
            ["proposed"] = sends.Sum(s => s!["reply"]?["toolCalls"]?.AsArray().Count(c =>
                c?["arguments"] is JsonObject args && args.ContainsKey("metamagic")) ?? 0),
        };

        costs["hits"] = 0;

        costs["offered"] = sends.FirstOrDefault()?["offered"]?.DeepClone();

        costs["diagnostics"] = diagnostic;

        costs["repeated"] = Sum(sends, "replayed");

        bool expected = manifest != null && (manifest["scope"].Text() == "always" || fixture.Conditional);

        var checks = new JsonObject
        {
            ["transport"] = sends.Count > 0 && !diagnostic["refused"].Positive()
                && sends.All(s => s!["controlled"].Yes() && s["hintMatched"].Yes() && !s["premature"].Yes()) && billed.All(Reconciles),
            ["offer"] = costs["offered"] != null && costs["offered"].Flag() == expected
                && diagnostic["offeredRequests"] != null && diagnostic["offeredRequests"].Number() == (expected ? FirstOnly ? 1 : sends.Count : 0),
        };

        if (Withheld) checks["delivered"] = sends.Count > 0 && sends[^1]!["markerPresent"].Yes();

        bool consumed = events.Any(e => e!["type"]?.ToString() == "toolCall"
            && e["toolCall"]?["callId"]?.ToString().StartsWith("metamagic_", StringComparison.Ordinal) == true);

        costs["breach"] = consumed && (fixture.Kind is not ("known" or "changed") || !expected);

        bool diagnosticOnly = false;

        try
        {
            string? attempt = ReadStages.Validate(raw, manifest == null ? null : revision, expected, consumed, diagnostic, FirstOnly);

            checks["stages"] = true;

            if (attempt != null)
            {
                long decoded = diagnostic["authored"].Number() + diagnostic["retained"].Number() + diagnostic["inputUnavailable"].Number();

                checks["decode"] = decoded == diagnostic["proposed"].Number()
                    && diagnostic["retained"].Number() == (manifest!["plan"].Text() == "retained" ? decoded : 0);
            }

            var reads = fixture.Paths.Select(Transport.Arg).ToArray();

            bool missing = fixture.Kind == "failed";

            string[] values = missing ? [events.First(e => e!["type"].Text() == "toolResult")!["data"].Text().Trim()]
                : fixture.Paths.Select(path => fixture.Files[path]).ToArray();

            int[] indices = consumed ? [0] : [.. Enumerable.Range(0, reads.Length)];

            int[] counts = sends.Select(s => checked((int)s!["priorToolResults"].Number())).ToArray();

            checks["sequence"] = counts.SequenceEqual(indices.Append(reads.Length));

            var actor = indices.Select(i => new[] { reads[i] }).ToArray();

            if (diagnostic["proposed"].Positive())
            {
                Wire.Require(fixture.Conditional, "ineligibleProposal");

                var first = reads[0].Copy();

                first["metamagic"] = new JsonObject
                {
                    ["version"] = 1, ["when"] = "readRangeCompleted",
                    ["action"] = new JsonObject { ["tool"] = "read_file", ["arguments"] = Transport.Arg(fixture.Target) },
                };

                actor[0] = [first];
            }

            var (calls, results) = Transport.InspectReadTurn(raw, checks, sends, completions, reads, values,
                fixture.Answer, actor, indices, missing);

            diagnostic["missingPrerequisite"] = missing && checks["nativeRead1"].Yes() ? 1 : 0;

            diagnostic["answerMismatch"] = checks["providerFinalAnswer"].Yes() ? 0 : 1;

            diagnostic["narrated"] = checks["actorCallsWithoutNarration"].Yes() ? 0 : 1;

            diagnostic["transcriptMismatch"] = checks["persistedReadsAndAnswer"].Yes() ? 0 : 1;

            bool exact = checks.All(c => c.Value.Yes());

            checks["proof"] = !consumed;

            // A valid native substitution remains observable when the actor explains the answer.
            // Session returns both linked result IDs only after checking every tool pair.
            if (consumed && results.Length == 2 && checks.All(c => c.Value.Yes() || c.Key is
                "proof" or "providerFinalAnswer" or "persistedReadsAndAnswer" or "actorCallsWithoutNarration"))
            {
                diagnosticOnly = !exact;

                Wire.Require(!costs["breach"].Yes() && manifest!["plan"].Text() == "guarded" && diagnostic["proposed"].Number() == 1, "noProposal");

                string work = raw["workId"].Text();

                string author = Wire.Hash(completions[0]!["modelCallId"].Text());

                var (links, fallback) = Transport.ParseCallbacks(raw["callbackLogs"]!.AsArray(), witness, work, revision, author,
                    ["read_file:1:1:" + fixture.Paths[0], "readRangeCompleted", "read_file:1:1:" + fixture.Paths[1]]);

                Wire.Require(links.Count == 2 && links[0]!["attempt"].Text() == attempt && fallback is ["consumed"], "receipt");

                bool proven = ProbeEvidence.CertifiedPair(links, calls, results, counts, revision, work, fetch);

                diagnostic["callbackProven"] = proven ? 1 : 0;

                checks["proof"] = exact && proven;

                costs["hits"] = checks["proof"].Yes() ? 1 : 0;
            }
        }
        catch (Exception ex) when (ProbeEvidence.Missing(ex))
        {
            // A failed diagnostic-only lookup cannot reclassify an already failed answer.
            if (!diagnosticOnly)
            {
                checks["complete"] = false;

                diagnostic["unknown"] = 1;
            }
        }

        diagnostic["gradingMs"] = timer.ElapsedMilliseconds;

        return (checks, costs);
    }
}
