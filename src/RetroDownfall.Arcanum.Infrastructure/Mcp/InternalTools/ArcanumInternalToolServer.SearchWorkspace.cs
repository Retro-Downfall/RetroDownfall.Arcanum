using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Infrastructure.Mcp.Protocol;
using RetroDownfall.Arcanum.Infrastructure.Workspaces.CodingTools;

namespace RetroDownfall.Arcanum.Infrastructure.Mcp;

internal sealed partial class ArcanumInternalToolServer
{
    private const string SearchModeRequirement = "'mode' must be 'literal' or 'regex'.";

    private async Task<McpToolsCallResultWire> ExecuteSearchWorkspaceAsync(
        JsonElement arguments,
        CancellationToken cancellationToken)
    {

        McpToolsCallResultWire? gate = TryRequireWorkspaceRoot();

        if (gate is not null)
        {

            return gate;

        }

        SearchWorkspaceParams? args;

        try
        {

            args = JsonSerializer.Deserialize(arguments, _json.SearchWorkspaceParams);

        }
        catch (JsonException exception)
        {
            return RejectSearchArguments("invalid_arguments", DescribeSearchArgumentError(arguments, exception.Path));
        }

        if (args is null)
        {
            return RejectSearchArguments("invalid_arguments", DescribeSearchArgumentError(arguments, path: null));
        }

        WorkspaceSearchMode mode;

        if (string.Equals(args.Mode, "literal", StringComparison.OrdinalIgnoreCase))
        {

            mode = WorkspaceSearchMode.Literal;

        }
        else if (string.Equals(args.Mode, "regex", StringComparison.OrdinalIgnoreCase))
        {

            mode = WorkspaceSearchMode.Regex;

        }
        else
        {

            return RejectSearchArguments("invalid_mode", SearchModeRequirement);

        }

        WorkspaceSearchEngine engine = new(_workspaceSearchSettings);

        WorkspaceSearchToolResultEnvelope result = await engine.SearchAsync(
            _workspaceRoot!,
            new WorkspaceSearchRequest
            {
                Pattern = args.Pattern,
                Mode = mode,
                CaseSensitive = args.CaseSensitive,
                Root = args.Root,
                Globs = args.Globs ?? [],
                Extensions = args.Extensions ?? [],
                Cursor = args.Cursor,
            },
            cancellationToken).ConfigureAwait(false);

        return BuildBoundedStructuredResult(
            result,
            _json.WorkspaceSearchToolResultEnvelope,
            isError: false);

    }

    private McpToolsCallResultWire RejectSearchArguments(string code, string message) =>
        WithOwnerEvidence(
            BuildBoundedStructuredResult(
                new WorkspaceSearchToolResultEnvelope
                {
                    Status = "invalid_request",
                    Code = code,
                    Message = message,
                },
                _json.WorkspaceSearchToolResultEnvelope,
                isError: false),
            new(TurnFailurePhase.ToolArguments, TurnEffectState.NotDispatched, TurnRecoveryAction.CorrectArguments));

    private static string DescribeSearchArgumentError(JsonElement arguments, string? path) => path switch
    {
        "$.pattern" => "'pattern' must be a string.",
        "$.mode" => SearchModeRequirement,
        "$.caseSensitive" => "'caseSensitive' must be a boolean.",
        "$.root" => "'root' must be a string when supplied.",
        "$.cursor" => "'cursor' must be a string when supplied.",
        "$.globs" => "'globs' must be an array of strings when supplied.",
        "$.extensions" => "'extensions' must be an array of strings when supplied.",
        _ when path?.StartsWith("$.globs[", StringComparison.Ordinal) == true =>
            "'globs' must be an array of strings when supplied.",
        _ when path?.StartsWith("$.extensions[", StringComparison.Ordinal) == true =>
            "'extensions' must be an array of strings when supplied.",
        _ when arguments.ValueKind == JsonValueKind.Object && !arguments.TryGetProperty("pattern", out _) =>
            "'pattern' is required and must be a string.",
        _ when arguments.ValueKind == JsonValueKind.Object && !arguments.TryGetProperty("mode", out _) =>
            "'mode' is required and must be 'literal' or 'regex'.",
        _ when arguments.ValueKind == JsonValueKind.Object && !arguments.TryGetProperty("caseSensitive", out _) =>
            "'caseSensitive' is required and must be a boolean.",
        _ => "Provide an object with 'pattern' (string), 'mode' ('literal' or 'regex'), and 'caseSensitive' (boolean).",
    };

    private McpToolsCallResultWire BuildBoundedStructuredResult<T>(
        T result,
        JsonTypeInfo<T> jsonTypeInfo,
        bool isError,
        Func<T, T>? fallbackCandidateFactory = null)
        where T : IStructuredToolResult<T>
    {

        long budget = ArcanumSettingClamps.EffectiveInProcessToolOutputCapBytes(
            _settings.ToolOutputCapBytes,
            _maxJsonRpcLineBytes);

        string serialized = JsonSerializer.Serialize(
            result,
            jsonTypeInfo);

        if (Encoding.UTF8.GetByteCount(serialized) <= budget)
        {

            return StructuredTextResult(serialized, isError);

        }

        int low = 0;
        int high = result.MaterializationItemCount - 1;
        string? bestFit = null;

        while (low <= high)
        {

            int retainedCount = low + ((high - low) / 2);

            T candidate =
                result.RetainLeadingItems(retainedCount);

            serialized = JsonSerializer.Serialize(
                candidate,
                jsonTypeInfo);

            if (Encoding.UTF8.GetByteCount(serialized) <= budget)
            {

                bestFit = serialized;
                low = retainedCount + 1;

            }
            else
            {

                high = retainedCount - 1;

            }

        }

        if (bestFit is not null)
        {

            return StructuredTextResult(bestFit, isError);

        }

        if (fallbackCandidateFactory is not null)
        {
            serialized = JsonSerializer.Serialize(
                fallbackCandidateFactory(result),
                jsonTypeInfo);

            if (Encoding.UTF8.GetByteCount(serialized) <= budget)
            {
                return StructuredTextResult(serialized, isError);
            }
        }

        string fallback = JsonSerializer.Serialize(
            new MinimalStructuredToolResultEnvelope(),
            _json.MinimalStructuredToolResultEnvelope);

        return StructuredTextResult(fallback, isError);

    }

    private static McpToolsCallResultWire StructuredTextResult(
        string text,
        bool isError) =>
        new()
        {
            Content =
            [
                new McpToolContentTextWire { Text = text },
            ],
            IsError = isError,
        };

}
