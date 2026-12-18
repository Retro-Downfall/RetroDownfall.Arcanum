using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using OpenAI.Chat;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Infrastructure.Security;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicOutcome;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicStrategy;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>Work owns the immutable selection and duplicate fence. It never holds an executable proposal.</summary>
internal sealed class MetamagicSelection(MetamagicHarness harness, string workspace)
{
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    internal MetamagicHarness Harness { get; } = harness;

    internal string Workspace { get; } = workspace;

    internal bool Reserve(string callId)
    {
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(callId)));

        lock (_seen)
        {
            return _seen.Add(digest);
        }
    }

    internal static MetamagicSelection? Capture(IConfiguration? configuration, PingRequest request)
    {
        if (request.SessionId is null || request.ForwardClientTools || InferenceContextBuilder.HasStatelessMessages(request)
            || configuration?["ARCANUM_METAMAGIC_QUALIFICATION_WORKSPACE"] is not { } root
            || !Path.IsPathFullyQualified(root)) return null;

        MetamagicHarness? harness = configuration["ARCANUM_METAMAGIC_QUALIFICATION"] switch
        {
            "baseline" => MetamagicHarness.Baseline,
            "context" => MetamagicHarness.Context,
            "retained" => MetamagicHarness.Retained,
            "guarded" => MetamagicHarness.Guarded,
            "combined" => MetamagicHarness.Combined,
            _ => null,
        };

        return harness is null ? null : new(harness, root);
    }
}

/// <summary>One interpreter per eligible lease and tool negotiation, including compatibility restarts.</summary>
internal sealed class MetamagicReadExperiment(McpBridgeTool readTool, string workspace, MetamagicSelection selection)
{
    private const string Control = "metamagic";

    private const string Read = "read_file";

    private const int MaxProposalBytes = 16_384;

    private readonly MetamagicHarness _harness = selection.Harness;

    private sealed record Batch(int Round, MetamagicNode Tools, Decision? Proposal);

    private MetamagicNode? _model;

    private Batch? _batch;

    private bool _issued;

    internal string Revision => _harness.Digest;

    // The only executable dependency is from the single provider call at round R, slot zero
    // to one literal read at R+1. Receipt selection can consume the edge but cannot edit it.
    internal sealed record Decision(Guid Id, int Round, ReadArguments Predecessor, ReadArguments Successor, NativeReadFileInput Input)
    {
        internal string CallId => $"metamagic_{Id:N}";
    }

    internal sealed record Callback(Decision Decision, Guid PredecessorReceipt, NativeReadFileInput Prerequisite);

    internal static MetamagicReadExperiment? TryCreate(
        MetamagicSelection? selection, ChatClientLease lease, ChatOptions options,
        ToolExecutionPipeline.TurnContext context, bool ordinaryNativeWork)
    {
        if (selection is null || !lease.UsesOpenAiChatAdapter
            || !ordinaryNativeWork || context.ClaimLease is null
            || context.CampaignId is not null || context.SanctumEnabled || context.SanctumPolicyUnreadable
            || context.Invocation?.Surface is not ArcanumExecutionSurface.SessionBackedOperatorTurn
            || context.WorkspaceRoot is not { } root
            || lease.Provider.Type != AiProviderKind.OpenAICompatible
            || !Uri.TryCreate(lease.Provider.Endpoint, UriKind.Absolute, out Uri? endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttp
            || !IPAddress.TryParse(endpoint.IdnHost, out IPAddress? address) || !IPAddress.IsLoopback(address)
            || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0
            || endpoint.AbsolutePath.TrimEnd('/') != "/v1")
        {
            return null;
        }

        McpBridgeTool? native = ToolExecutionPipeline.ResolveRegisteredFunction(options, Read) as McpBridgeTool;

        if (native is not { OwnsNativeReadFile: true }
            || !WorkspacePathPolicy.TryCanonicalize(root, out string? canonicalRoot, out bool exists) || !exists
            || !WorkspacePathPolicy.TryCanonicalize(selection.Workspace, out string? canonicalFixture, out bool fixtureExists) || !fixtureExists
            || !string.Equals(canonicalRoot, canonicalFixture, StringComparison.Ordinal))
        {
            return null;
        }

        return new(native, canonicalRoot!, selection);
    }

    internal ChatOptions DescribeToProvider(ChatOptions nativeOptions)
    {
        if (_harness.Next(_harness.Entry, Prepared).Strategy == WizardV1) return nativeOptions;

        ChatOptions provider = nativeOptions.Clone();

        provider.Tools = nativeOptions.Tools!.Select(tool =>
            ReferenceEquals(tool, readTool) ? new ReadDeclaration(readTool) : tool).ToList();

        return provider;
    }

    internal void Prepare(ContextMaterializationLedger ledger, int toolRounds)
    {
        // Even a pre-response cache retry needs a new pass. A scheduled callback is
        // already detached from its batch and can never author a proposal of its own.
        if (toolRounds > 0 && _harness.Entry.Strategy == CompactWorkspaceV1) ledger.CompactOptionalWorkspace();

        _model = _harness.Next(_harness.Entry, Prepared);
    }

    internal Callback? Settle(int round, ToolExecutionPipeline.ConfirmedNativeRead? receipt, bool mayReuse)
    {
        Batch? batch = Volatile.Read(ref _batch);

        if (batch is null || batch.Round != round
            || !ReferenceEquals(Interlocked.CompareExchange(ref _batch, null, batch), batch)) return null;

        var recovery = _harness.Next(batch.Tools, Settled);

        var route = _harness.Next(recovery, Continue);

        if (route.Strategy == FallbackV1) return null;

        var action = batch.Proposal;

        bool eligible = mayReuse && action is not null && action.Round == round && receipt is not null
            && receipt.ReceiptId != Guid.Empty && action.Predecessor.Matches(receipt.Evidence);

        return _harness.Next(route, eligible ? Eligible : Abstain).Strategy == LiteralReadV1
            ? new(action!, receipt!.ReceiptId, receipt.Evidence.Input)
            : null;
    }

    internal Result<Decision?> Decode(List<FunctionCallContent> calls, IReadOnlyList<ChatResponseUpdate> updates, int round)
    {
        var model = Interlocked.Exchange(ref _model, null);

        if (model is null || _batch is not null) return Invalid(0);

        var next = _harness.Next(model, calls.Count == 0 ? Answer : Calls);

        if (next.Strategy == CompleteV1) return Result<Decision?>.Success(null);

        var proposal = DecodeBatch(model, next, calls, updates, round);

        if (proposal.IsSuccess) Volatile.Write(ref _batch, new Batch(round, next, proposal.Value));

        return proposal;
    }

    private Result<Decision?> DecodeBatch(MetamagicNode model, MetamagicNode tools,
        List<FunctionCallContent> calls, IReadOnlyList<ChatResponseUpdate> updates, int round)
    {
        for (int i = 0; i < calls.Count; i++)
        {
            if (calls[i].CallId is { Length: > 0 } id && !selection.Reserve(id)) return Invalid(i);
        }

        int index = calls.FindIndex(call => call.Arguments?.Keys.Any(key =>
            string.Equals(key, Control, StringComparison.OrdinalIgnoreCase)) == true);

        if (index < 0) return Result<Decision?>.Success(null);

        FunctionCallContent call = calls[index];

        if (model.Strategy != WizardWithReadProposalV1 || calls.Count != 1 || call.Name != Read || !TryReadWireArguments(call, updates, out var bytes))
            return Invalid(index);

        try
        {
            using JsonDocument wire = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });

            JsonElement args = wire.RootElement;

            if (!HasFields(args, 4, "relativePath", "startLine", "endLine", Control)
                || !ReadArguments.TryRead(args, out var predecessor)
                || !HasFields(args.GetProperty(Control), 3, "version", "when", "action"))
            {
                return Invalid(index);
            }

            JsonElement proposal = args.GetProperty(Control);

            if (!IsInteger(proposal.GetProperty("version"), out int version) || version != 1
                || !IsString(proposal.GetProperty("when"), "readRangeCompleted")
                || !HasFields(proposal.GetProperty("action"), 2, "tool", "arguments"))
            {
                return Invalid(index);
            }

            JsonElement action = proposal.GetProperty("action");

            if (!IsString(action.GetProperty("tool"), Read)
                || !HasFields(action.GetProperty("arguments"), 3, "relativePath", "startLine", "endLine")
                || !ReadArguments.TryRead(action.GetProperty("arguments"), out var successor))
            {
                return Invalid(index);
            }

            // Rebuild from the checked literal fields so neither the SDK raw tool call nor the
            // extension can survive into the native argument binding or a later provider request.
            calls[index] = predecessor.CreateCall(call.CallId);

            var recovery = _harness.Next(tools, Settled);

            if (_issued || _harness.Next(recovery, Continue).Strategy != ConfirmedRangeV1
                || NativeReadFileInput.TryCapture(workspace, successor.RelativePath) is not { } input)
                return Result<Decision?>.Success(null);

            _issued = true;

            var decision = new Decision(Guid.NewGuid(), round, predecessor, successor, input);

            if (!selection.Reserve(decision.CallId)) return Invalid(index);

            return decision;
        }
        catch (JsonException)
        {
            return Invalid(index);
        }
    }

    private static bool TryReadWireArguments(FunctionCallContent call, IReadOnlyList<ChatResponseUpdate> updates,
        out ReadOnlyMemory<byte> bytes)
    {
        bytes = default;

        if (call.RawRepresentation is ChatToolCall raw)
        {
            bytes = raw.FunctionArguments.ToMemory();

            return bytes.Length is > 0 and <= MaxProposalBytes;
        }

        ArrayBufferWriter<byte> assembled = new();

        // The extension is only allowed in a response containing one actionable call.
        // Raw fragments preserve duplicate keys until validation, unlike SDK argument dictionaries.
        foreach (ChatResponseUpdate update in updates)
        {
            if (update.RawRepresentation is not StreamingChatCompletionUpdate chunk) continue;

            foreach (StreamingChatToolCallUpdate fragment in chunk.ToolCallUpdates)
            {
                if (fragment.ToolCallId is { Length: > 0 } id && id != call.CallId) return false;

                if (fragment.FunctionArgumentsUpdate is not { } arguments) continue;

                ReadOnlySpan<byte> part = arguments.ToMemory().Span;

                if (part.Length > MaxProposalBytes - assembled.WrittenCount) return false;

                assembled.Write(part);
            }
        }

        bytes = assembled.WrittenMemory;

        return bytes.Length > 0;
    }

    private static bool HasFields(JsonElement item, int count, params string[] names)
        => item.ValueKind == JsonValueKind.Object && item.EnumerateObject().Count() == count
            && names.All(name => item.TryGetProperty(name, out _));

    private static bool IsInteger(JsonElement item, out int value)
    {
        value = default;

        return item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out value);
    }

    private static bool IsString(JsonElement item, string value)
        => item.ValueKind == JsonValueKind.String && item.ValueEquals(value);

    private static Result<Decision?> Invalid(int index)
        => new Error(ErrorCodes.Hub.ProviderToolCallInvalid, "The provider's deferred read proposal was invalid.")
        {
            FailureEvidence = new(TurnFailurePhase.ToolArguments, TurnEffectState.NotDispatched,
                TurnRecoveryAction.CorrectArguments, index),
        };

    internal readonly record struct ReadArguments(string RelativePath, int StartLine, int EndLine)
    {
        internal bool Matches(NativeReadFileEvidence evidence) =>
            evidence.Input.RelativePath == RelativePath && evidence.StartLine == StartLine && evidence.EndLine == EndLine;

        internal static bool TryRead(JsonElement args, out ReadArguments read)
        {
            read = default;

            JsonElement path = args.GetProperty("relativePath");

            if (path.ValueKind != JsonValueKind.String || path.GetString() is not { Length: > 0 } relative
                || string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains('\0')
                || !IsInteger(args.GetProperty("startLine"), out int start) || start < 1
                || start > McpSecurityLimits.ReadFileChunkMaxStartLine
                || !IsInteger(args.GetProperty("endLine"), out int end) || end < start
                || end - start >= McpSecurityLimits.ReadFileChunkMaxLinesPerRequest)
            {
                return false;
            }

            read = new(relative, start, end);

            return true;
        }

        internal FunctionCallContent CreateCall(string id) => new(id, Read, new Dictionary<string, object?>
        {
            ["relativePath"] = RelativePath,
            ["startLine"] = StartLine,
            ["endLine"] = EndLine,
        });
    }

    private sealed class ReadDeclaration(McpBridgeTool native) : AIFunctionDeclaration
    {
        public override string Name => native.Name;

        public override string Description => native.Description + " For a conditional second read, include the exact deferred read in metamagic on the prerequisite call. Output only one tool call. If you receive the prerequisite result alone, request the second read only if the prerequisite succeeded.";

        public override JsonElement JsonSchema { get; } = Extend(native.JsonSchema);

        private static JsonElement Extend(JsonElement schema)
        {
            using JsonDocument control = JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "version": { "type": "integer", "enum": [1] },
                    "when": { "type": "string", "enum": ["readRangeCompleted"] },
                    "action": {
                      "type": "object",
                      "properties": {
                        "tool": { "type": "string", "enum": ["read_file"] },
                        "arguments": {}
                      },
                      "required": ["tool", "arguments"],
                      "additionalProperties": false
                    }
                  },
                  "required": ["version", "when", "action"],
                  "additionalProperties": false
                }
                """);

            // Inline the original native schema in the successor, keeping the extension out of it.
            var tree = System.Text.Json.Nodes.JsonNode.Parse(schema.GetRawText())!.AsObject();

            var extension = System.Text.Json.Nodes.JsonNode.Parse(control.RootElement.GetRawText())!.AsObject();

            extension["properties"]!["action"]!["properties"]!["arguments"] = tree.DeepClone();

            tree["properties"]!.AsObject().Add(Control, extension);

            using JsonDocument extended = JsonDocument.Parse(tree.ToJsonString());

            return extended.RootElement.Clone();
        }
    }
}
