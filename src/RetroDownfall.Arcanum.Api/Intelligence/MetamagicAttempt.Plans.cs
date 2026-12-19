using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.Mcp;

namespace RetroDownfall.Arcanum.Api.Intelligence;

internal sealed partial class MetamagicAttempt
{
    private const int MaxAuthors = 4;

    private const int MaxPlannedReads = 16;

    private int _authors;

    private int _plannedReads;

    private Callback? _pending;

    // Data from the actor is never itself callable. Only Resolve can turn a confirmed
    // root into a reserved native decision. A new provider pass retires the remainder.
    internal sealed record AuthoredPlan(int Round, ReadArguments Root, MetamagicPlan Graph,
        IReadOnlyDictionary<string, NativeReadFileInput> Inputs) : Proposal(Round);

    private Result<Proposal?> DecodePlan(List<FunctionCallContent> calls, int index, int round,
        ReadArguments root, JsonElement control)
    {
        var graph = MetamagicPlan.Compile(control, new(root.RelativePath, root.StartLine, root.EndLine));

        if (graph is null) return Invalid(index);

        calls[index] = root.CreateCall(calls[index].CallId);

        // Charge even a plan whose inputs cannot be bound. Exhaustion only disables
        // reuse. The ordinary root still goes through all normal Wizard checks.
        _authors++;

        _plannedReads += graph.Nodes.Length;

        if (_authors > MaxAuthors || _plannedReads > MaxPlannedReads
            || bindingCurrent?.Invoke() == false) return Result<Proposal?>.Success(null);

        Dictionary<string, NativeReadFileInput> inputs = new(StringComparer.Ordinal);

        foreach (var node in graph.Nodes)
        {
            string path = node.Read.RelativePath;

            if (inputs.ContainsKey(path)) continue;

            if (NativeReadFileInput.TryCapture(workspace, path) is not { } input)
                return Result<Proposal?>.Success(null);

            inputs.Add(path, input);
        }

        return new AuthoredPlan(round, root, graph, inputs);
    }

    private Callback? Resolve(AuthoredPlan plan, ToolExecutionPipeline.ConfirmedNativeRead receipt)
    {
        if (receipt.ReceiptId == Guid.Empty || !plan.Root.Matches(receipt.Evidence)
            || receipt.Evidence.Input != plan.Inputs[plan.Root.RelativePath]) return null;

        // Native evidence currently certifies only a completed range. A short,
        // missing or failed read never implies a confirmed empty range.
        var result = plan.Graph.Evaluate(new Dictionary<string, MetamagicReadOutcome>(StringComparer.Ordinal)
        {
            [MetamagicPlan.RootId] = MetamagicReadOutcome.Completed,
        });

        if (result.Retired || result.Fallback || result.Eligible is not [var id]) return null;

        var read = plan.Graph.Nodes.Single(node => node.Id == id).Read;

        var decision = new ReadDecision(Guid.NewGuid(), plan.Round, plan.Root,
            new(read.RelativePath, read.StartLine, read.EndLine), plan.Inputs[read.RelativePath],
            plan.Graph.Fingerprint, id);

        if (!selection.Reserve(decision.CallId)) return null;

        var callback = new Callback(decision, receipt.ReceiptId, receipt.Evidence.Input);

        return Interlocked.CompareExchange(ref _pending, callback, null) is null ? callback : null;
    }

    private sealed class PlanDeclaration(McpBridgeTool native) : AIFunctionDeclaration
    {
        public override string Name => native.Name;

        public override string Description => native.Description +
            " On one read_file call with an exact relativePath, startLine and endLine, optionally include metamagic version 2." +
            " The current read is root. Each additional read requires confirmed predecessor IDs. Use literal paths only." +
            " After results, make a fresh decision for any remaining work. Never repeat a completed read.";

        public override JsonElement JsonSchema { get; } = Extend(native.JsonSchema);

        private static JsonElement Extend(JsonElement schema)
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

            return JsonElement.Parse(tree.ToJsonString());
        }
    }
}
