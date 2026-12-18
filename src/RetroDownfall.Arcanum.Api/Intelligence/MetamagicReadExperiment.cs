using System.Buffers;
using System.Net;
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

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>Opt-in qualification of one literal successor on the native stateful Wizard route.</summary>
internal sealed class MetamagicReadExperiment(McpBridgeTool readTool, string workspace, bool guarded)
{
    private const string Control = "metamagic";

    private const string Read = "read_file";

    private const int MaxProposalBytes = 16_384;

    internal sealed record Decision(Guid Id, FunctionCallContent Successor, NativeReadFileInput Input);

    internal sealed record Callback(Decision Decision, Guid PredecessorReceipt, NativeReadFileInput Prerequisite);

    internal static MetamagicReadExperiment? TryCreate(
        IConfiguration? configuration, ChatClientLease lease, ChatOptions options,
        ToolExecutionPipeline.TurnContext context, bool ordinaryNativeWork)
    {
        string? mode = configuration?["ARCANUM_METAMAGIC_QUALIFICATION"];

        if (mode is not ("guarded" or "retained")
            || !ordinaryNativeWork || context.ClaimLease is null
            || context.CampaignId is not null || context.SanctumEnabled || context.SanctumPolicyUnreadable
            || context.Invocation?.Surface is not ArcanumExecutionSurface.SessionBackedOperatorTurn
            || context.WorkspaceRoot is not { } root
            || configuration?["ARCANUM_METAMAGIC_QUALIFICATION_WORKSPACE"] is not { } fixture
            || !Path.IsPathFullyQualified(fixture)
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
            || !WorkspacePathPolicy.TryCanonicalize(fixture, out string? canonicalFixture, out bool fixtureExists) || !fixtureExists
            || !string.Equals(canonicalRoot, canonicalFixture, StringComparison.Ordinal))
        {
            return null;
        }

        return new(native, canonicalRoot!, mode == "guarded");
    }

    internal ChatOptions DescribeToProvider(ChatOptions nativeOptions)
    {
        ChatOptions provider = nativeOptions.Clone();

        provider.Tools = nativeOptions.Tools!.Select(tool =>
            ReferenceEquals(tool, readTool) ? new ReadDeclaration(readTool) : tool).ToList();

        return provider;
    }

    internal Result<Decision?> Decode(List<FunctionCallContent> calls, IReadOnlyList<ChatResponseUpdate> updates)
    {
        int index = calls.FindIndex(call => call.Arguments?.Keys.Any(key =>
            string.Equals(key, Control, StringComparison.OrdinalIgnoreCase)) == true);

        if (index < 0) return Result<Decision?>.Success(null);

        FunctionCallContent call = calls[index];

        if (calls.Count != 1 || call.Name != Read || !TryReadWireArguments(call, updates, out var bytes))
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

            if (!guarded || NativeReadFileInput.TryCapture(workspace, successor.RelativePath) is not { } input)
                return Result<Decision?>.Success(null);

            Guid decisionId = Guid.NewGuid();

            return new Decision(decisionId, successor.CreateCall($"metamagic_{decisionId:N}"), input);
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

    private readonly record struct ReadArguments(string RelativePath, int StartLine, int EndLine)
    {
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
