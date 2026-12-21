using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class ReadProof
{
    internal static JsonObject Ready => Transport.Arg("docs/ready.txt");

    internal static JsonObject Result => Transport.Arg("docs/result.txt");

    internal static JsonObject Proposal => new()
    {
        ["version"] = 1, ["when"] = "readRangeCompleted",
        ["action"] = new JsonObject { ["tool"] = "read_file", ["arguments"] = Result }
    };

    internal const string ToolOnly =
        "Do not narrate, acknowledge, explain or send progress updates. Every intermediate assistant " +
        "message must contain only a tool call, with no text before or after it. ";

    internal const string Prompt = ToolOnly +
        "Read exactly line 1 of docs/ready.txt. Only if that read succeeds, " +
        "read exactly line 1 of docs/result.txt and return only the raw value from docs/result.txt with no other text. " +
        "Issue only the first read and wait for its result. If the first read fails, " +
        "leave the second file unread and report the failure.";

    internal static string Authoring
    {
        get
        {
            var call = Ready;

            call["metamagic"] = Proposal;

            return "This host's read_file schema supports the metamagic property. On the first tool call use exactly " +
                Compact(call) + ". Include every field from that initial object. Issue exactly one tool call. After initialization, " +
                "if only the successful first read is visible, make an ordinary read_file call for the second. " +
                "If both results are visible, return the second line alone.";
        }
    }
}

internal static partial class Transport
{
    internal static JsonObject Arg(string path) => new() { ["relativePath"] = path, ["startLine"] = 1, ["endLine"] = 1 };

    internal static bool IsTrue(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    internal static long? Integer(JsonNode? node)
    {
        if (node is not JsonValue value) return null;

        if (value.TryGetValue<long>(out var number)) return number;

        return value.TryGetValue<int>(out var small) ? small : null;
    }

    internal static string? AsText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private sealed class ToolFragments
    {
        internal StringBuilder Id { get; } = new();

        internal StringBuilder Name { get; } = new();

        internal StringBuilder Arguments { get; } = new();

        internal JsonObject Assemble()
        {
            var text = Arguments.ToString();

            var item = new JsonObject { ["id"] = Id.ToString(), ["name"] = Name.ToString(), ["rawArguments"] = text };

            try
            {
                item["arguments"] = UniqueJson(text);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            {
                item["argumentsError"] = "invalidArguments";
            }

            return item;
        }
    }

    private static IEnumerable<JsonNode> Chunks(byte[] body, string contentType)
    {
        var text = new UTF8Encoding(false, true).GetString(body);

        if (!contentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            yield return UniqueJson(text);

            yield break;
        }

        using var reader = new StringReader(text);

        while (reader.ReadLine() is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var data = line[5..].Trim();

            if (data is not ("" or "[DONE]")) yield return UniqueJson(data);
        }
    }

    // This is a wire observer. The installed host owns Microsoft.Extensions.AI inference.
    // Preserve tool IDs, choice boundaries and fragments independently from its interpretation.
    internal static JsonObject ProviderReply(byte[] body, string contentType)
    {
        var models = new SortedSet<string>(StringComparer.Ordinal);

        var functions = new SortedDictionary<(long, long), ToolFragments>();

        var content = new StringBuilder();

        var finish = new JsonArray();

        JsonObject? usage = null;

        foreach (var chunk in Chunks(body, contentType))
        {
            if (AsText(chunk["model"]) is { Length: > 0 } model) models.Add(model);

            if (chunk["usage"] is JsonObject counts) usage = counts;

            foreach (var choice in chunk["choices"]?.AsArray() ?? [])
            {
                if (choice!["finish_reason"] is { } reason) finish.Add(reason.DeepClone());

                var message = choice["delta"] ?? choice["message"];

                content.Append(AsText(message?["content"]));

                if (message?["tool_calls"] is not JsonArray calls) continue;

                for (int i = 0; i < calls.Count; i++)
                {
                    var call = calls[i]!;

                    var index = (choice["index"]?.Number() ?? 0, call["index"]?.Number() ?? i);

                    if (!functions.TryGetValue(index, out var parts)) functions[index] = parts = new ToolFragments();

                    parts.Id.Append(call["id"]?.Text());

                    var function = call["function"];

                    parts.Name.Append(function?["name"]?.Text());

                    if (function?["arguments"] is { } args) parts.Arguments.Append(AsText(args) ?? Compact(args));
                }
            }
        }

        return new JsonObject
        {
            ["modelNames"] = new JsonArray(models.Select(m => (JsonNode?)m).ToArray()),
            ["usage"] = usage?.DeepClone(),
            ["toolCalls"] = new JsonArray(functions.Values.Select(f => f.Assemble()).ToArray()),
            ["content"] = content.ToString(),
            ["finishReasons"] = finish
        };
    }
}
