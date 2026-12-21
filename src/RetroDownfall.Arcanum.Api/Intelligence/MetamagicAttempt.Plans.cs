using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Infrastructure.Mcp.Protocol;

namespace RetroDownfall.Arcanum.Api.Intelligence;

internal sealed partial class MetamagicAttempt
{
    private const int MaxAuthors = 4;

    private const int MaxPlannedReads = 16;

    private int _authors;

    private int _plannedReads;

    private bool _invalidSequence;

    internal bool TryCorrectSequence(Error error) =>
        _invalidSequence && error.Code == ErrorCodes.Hub.ProviderToolCallInvalid
        && error.FailureEvidence is { Phase: TurnFailurePhase.ToolArguments, Effect: TurnEffectState.NotDispatched,
            NextAction: TurnRecoveryAction.CorrectArguments, ToolIndex: 0 }
        && !RetireDeclaration && bindingCurrent?.Invoke() == true
        && CurrentAccess == MetamagicDisposition.Eligible && selection.TryClaimSequenceCorrection();

    private sealed record Reservation(Callback Action, Batch? Next);

    private sealed record PlanStep(int Round, AuthoredPlan Plan, string NodeId, ReadArguments Expected) : Proposal(Round);

    private Reservation? _pending;

    internal string? PlanOutcome { get; private set; }

    // A single attempt owns the evidence. Only the winning settlement can extend it.
    internal sealed record AuthoredPlan(int Round, ReadArguments Root, MetamagicPlan Graph,
        IReadOnlyDictionary<string, NativeReadFileInput> Inputs) : Proposal(Round)
    {
        internal Dictionary<string, MetamagicReadOutcome> Facts { get; } = new(StringComparer.Ordinal);

        internal HashSet<Guid> Receipts { get; } = [];

        internal List<NativeReadFileInput> ConfirmedInputs { get; } = [];
    }

    private Result<Proposal?> DecodePlan(List<FunctionCallContent> calls, int index, int round,
        ReadArguments root, JsonElement control)
    {
        var graph = MetamagicPlan.Compile(control, new(root.RelativePath, root.StartLine, root.EndLine), SupportsSelection,
            sequence: UsesSequence);

        if (graph is null)
        {
            // A correction returns to the provider without settling a tool round.
            _previousPage = null;

            // DecodeBatch already validated a single call, a fresh ID and the literal root.
            _invalidSequence = UsesSequence && MetamagicPlan.ValidLiteral(new(root.RelativePath, root.StartLine, root.EndLine));

            return Invalid(index);
        }

        calls[index] = root.CreateCall(calls[index].CallId);

        // Charge even a plan whose inputs cannot be bound. Exhaustion only disables
        // reuse. The ordinary root still goes through all normal Wizard checks.
        _authors++;

        _plannedReads += graph.Nodes.Length;

        if (_authors > MaxAuthors || _plannedReads > MaxPlannedReads || bindingCurrent?.Invoke() == false)
        {
            ProposalOutcome = "retired";

            return Result<Proposal?>.Success(null);
        }

        Dictionary<string, NativeReadFileInput> inputs = new(StringComparer.Ordinal);

        foreach (var node in graph.Nodes)
        {
            string path = node.Read.RelativePath;

            if (inputs.ContainsKey(path)) continue;

            if (NativeReadFileInput.TryCapture(workspace, path) is not { } input)
            {
                // An unavailable alternative cannot authorize a read, even if it appears later.
                if (_harness.RepeatsReads && !graph.Independent && node.Id != MetamagicPlan.RootId) continue;

                return Result<Proposal?>.Success(null);
            }

            inputs.Add(path, input);
        }

        // A different spelling is insufficient. Each of the three read-only
        // inputs must be a distinct regular file under the same bound root.
        if (graph.Independent && (inputs.Count != 3
            || inputs.Values.Select(input => input.FileIdentity).Distinct().Count() != 3
            || inputs.Values.Select(input => input.RootIdentity).Distinct().Count() != 1))
            return Result<Proposal?>.Success(null);

        return new AuthoredPlan(round, root, graph, inputs);
    }

    private Callback? Resolve(Batch batch, AuthoredPlan plan, string nodeId, ReadArguments expected,
        ToolExecutionPipeline.ConfirmedNativeRead receipt)
    {
        PlanOutcome = "receiptMismatch";

        if (receipt.ReceiptId == Guid.Empty || !expected.MatchesRequest(receipt.Evidence)
            || receipt.Evidence.Input != plan.Inputs[expected.RelativePath]
            || !plan.Receipts.Add(receipt.ReceiptId)) return null;

        // EOF can settle the last callback but never becomes a completed-range fact.
        if (receipt.Evidence.VerifiedLastLine is { } last)
        {
            if (UsesSequence && nodeId == plan.Graph.Nodes[^1].Id && last >= expected.StartLine && last < expected.EndLine)
                PlanOutcome = "terminalEof";

            return null;
        }

        if (!plan.Facts.TryAdd(nodeId, MetamagicReadOutcome.Completed)) return null;

        // The native reader only certifies completed ranges. Silence, errors and
        // short reads cannot satisfy an empty-range branch.
        var result = SupportsSelection ? plan.Graph.EvaluateSelection(plan.Facts) : plan.Graph.Evaluate(plan.Facts);

        if (SupportsSelection && plan.Graph.Independent && !result.Fallback && !result.Retired
            && result.Eligible is [var first, var second])
        {
            _choice = new(batch, plan, expected, receipt, plan.Graph.Nodes.Single(n => n.Id == first),
                plan.Graph.Nodes.Single(n => n.Id == second));

            EligibleCount = 2;

            PlanOutcome = "pending";

            return null;
        }

        PlanOutcome = result.Fallback ? "guardMiss" : "planComplete";

        if (result.Retired || result.Fallback || result.Eligible is not [var id]) return null;

        return ReserveRead(batch, plan, expected, receipt, id);
    }

    private Callback? ReserveRead(Batch batch, AuthoredPlan plan, ReadArguments expected,
        ToolExecutionPipeline.ConfirmedNativeRead receipt, string id)
    {
        var read = plan.Graph.Nodes.Single(node => node.Id == id).Read;

        PlanOutcome = "inputUnavailable";

        if (!plan.Inputs.TryGetValue(read.RelativePath, out var input)) return null;

        var decision = new ReadDecision(Guid.NewGuid(), batch.Round, expected,
            new(read.RelativePath, read.StartLine, read.EndLine), input, plan.Graph.Fingerprint, id);

        PlanOutcome = "duplicate";

        if (!selection.Reserve(decision.CallId)) return null;

        var callback = new Callback(decision, receipt.ReceiptId, receipt.Evidence.Input)
        {
            TerminalSequenceRead = UsesSequence && id == plan.Graph.Nodes[^1].Id,
            Ancestors = plan.Graph.Independent
                ? plan.Inputs.Values.Where(candidate => candidate != input && candidate != receipt.Evidence.Input).ToArray()
                : plan.ConfirmedInputs.ToArray(),
        };

        // The next batch is dormant until this exact callback wins TryConsume.
        // It carries only the expected read, never a queue of executable calls.
        Batch? next = null;

        if (_harness.RepeatsReads)
        {
            plan.ConfirmedInputs.Add(receipt.Evidence.Input);

            int round = batch.Round + 1;

            next = new(round, batch.Tools, new PlanStep(round, plan, id, decision.Successor));
        }

        PlanOutcome = null;

        Volatile.Write(ref _pending, new Reservation(callback, next));

        return callback;
    }

    internal bool UsesSequence => _harness.Manifest?.UsesSequence == true;

    internal static MetamagicReadPair[] SearchPairs(ChatMessage result)
    {
        if (result.Contents is not [FunctionResultContent { Result: string { Length: <= 262144 } json }]) return [];

        try
        {
            return MetamagicReadPair.Discover(JsonSerializer.Deserialize(json,
                McpJsonSerializerContext.Default.WorkspaceSearchToolResultEnvelope));
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private NativeReadFileEvidence? _previousPage;

    private bool _offeredPaging;

    internal MetamagicReadPair? ObservePaging(bool unplanned, NativeReadFileEvidence? page)
    {
        if (!UsesSequence) return null;

        if (!unplanned)
        {
            _previousPage = null;

            _offeredPaging = false;

            return null;
        }

        if (_offeredPaging) return null;

        var previous = _previousPage;

        _previousPage = page;

        if (page is not { VerifiedLastLine: null } || previous is not { VerifiedLastLine: null }
            || previous.Input != page.Input || RetireDeclaration) return null;

        var pair = MetamagicReadPair.ContinuePaging(
            new(previous.Input.RelativePath, previous.StartLine, previous.EndLine),
            new(page.Input.RelativePath, page.StartLine, page.EndLine));

        if (pair is null || !page.Input.IsCurrent()) return null;

        _offeredPaging = true;

        _previousPage = null;

        return pair;
    }

    internal static string Suggest(MetamagicReadPair pair, bool paging) =>
        (paging ? MetamagicManifest.PagingInstruction : MetamagicManifest.CandidateInstruction) + "\n" + ArgumentsJson(pair);

    internal static string ArgumentsJson(MetamagicReadPair pair)
    {
        static JsonObject Arguments(MetamagicLiteral read) => new()
        {
            ["relativePath"] = read.RelativePath,
            ["startLine"] = read.StartLine,
            ["endLine"] = read.EndLine,
        };

        var root = Arguments(pair.First);

        root[Control] = new JsonObject { ["version"] = 3, ["reads"] = new JsonArray(Arguments(pair.Second)) };

        return root.ToJsonString();
    }

    internal bool IsSequenceDiscovery(ChatOptions native, List<FunctionCallContent> calls) =>
        UsesSequence && !RetireDeclaration && calls.Count > 0 && calls[^1].Name == "search_workspace"
        && calls.TrueForAll(call => call.Name is "list_directory" or "search_workspace"
            && ToolExecutionPipeline.ResolveRegisteredFunction(native, call.Name) is { } tool
            && ReadOnlyToolProvenance.IsCurrent(tool));

    private sealed class SequenceDeclaration(McpBridgeTool native) : AIFunctionDeclaration
    {
        public override string Name => native.Name;

        public override string Description => native.Description + MetamagicManifest.SequenceHint;

        public override JsonElement JsonSchema { get; } = Extend(native.JsonSchema);

        private static JsonElement Extend(JsonElement schema)
        {
            var tree = JsonNode.Parse(schema.GetRawText())!.AsObject();

            tree["properties"]![Control] = JsonNode.Parse("""
                {
                  "type":"object","additionalProperties":false,"required":["version","reads"],
                  "properties":{
                    "version":{"type":"integer","enum":[3]},
                    "reads":{"type":"array","minItems":1,"maxItems":5,"items":{
                      "type":"object","additionalProperties":false,"required":["relativePath","startLine","endLine"],
                      "properties":{
                        "relativePath":{"type":"string","pattern":"^[A-Za-z0-9._/-]+$"},
                        "startLine":{"type":"integer","minimum":1,"maximum":1000000},
                        "endLine":{"type":"integer","minimum":1,"maximum":1001999}
                      }
                    }}
                  }
                }
                """);

            return JsonElement.Parse(tree.ToJsonString());
        }
    }

    private sealed class PlanDeclaration(McpBridgeTool native, bool chain, bool selectionMode, string hint) : AIFunctionDeclaration
    {
        public override string Name => native.Name;

        public override string Description => native.Description +
            " On one read_file call with an exact relativePath, startLine and endLine, optionally include metamagic version 2." +
            " The current read is root. Each additional read requires confirmed predecessor IDs. Use literal paths only." +
            (chain ? " The host may run a unique sequence one confirmed read at a time." : "") +
            (selectionMode ? " Set order to independent only for two required reads of distinct files after root, safe in either order." : "") +
            " After results, make a fresh decision for any remaining work. Never repeat a completed read." + hint;

        public override JsonElement JsonSchema { get; } = Extend(native.JsonSchema, selectionMode);

        private static JsonElement Extend(JsonElement schema, bool selectionMode)
        {
            var tree = JsonNode.Parse(schema.GetRawText())!.AsObject();

            tree["properties"]![Control] = JsonNode.Parse("""
                {
                  "type":"object","additionalProperties":false,"required":["version","nodes"],
                  "properties":{
                    "version":{"type":"integer","enum":[2]},
                    "nodes":{"type":"array","minItems":1,"maxItems":7,"items":{
                      "type":"object","additionalProperties":false,"required":["id","requires","action"],
                      "properties":{
                        "id":{"type":"string","pattern":"^[A-Za-z0-9_-]{1,48}$"},
                        "requires":{"type":"array","minItems":1,"maxItems":7,"items":{
                          "type":"object","additionalProperties":false,"required":["id","when"],
                          "properties":{
                            "id":{"type":"string","pattern":"^[A-Za-z0-9_-]{1,48}$"},
                            "when":{"type":"string","enum":["readRangeCompleted","readRangeEmpty"]}
                          }
                        }},
                        "action":{"type":"object","additionalProperties":false,"required":["tool","arguments"],
                          "properties":{
                            "tool":{"type":"string","enum":["read_file"]},
                            "arguments":{"type":"object","additionalProperties":false,
                              "required":["relativePath","startLine","endLine"],
                              "properties":{
                                "relativePath":{"type":"string","pattern":"^[A-Za-z0-9._/-]+$"},
                                "startLine":{"type":"integer","minimum":1,"maximum":1000000},
                                "endLine":{"type":"integer","minimum":1,"maximum":1001999}
                              }
                            }
                          }
                        }
                      }
                    }}
                  }
                }
                """);

            if (selectionMode)
                tree["properties"]![Control]!["properties"]!["order"] =
                    JsonNode.Parse("""{"type":"string","enum":["independent"]}""");

            return JsonElement.Parse(tree.ToJsonString());
        }
    }
}
