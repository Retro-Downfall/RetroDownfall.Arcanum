using System.Text.Json;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Transport;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Check the conditional pilot against the physical request and typed native effects.</summary>
internal static class ConditionalEvidence
{
    internal static bool IsPrivate(SustainedCase fixture, JsonObject request, JsonNode declaration)
    {
        // No tool schema may coach the actor with this assignment's filenames or answer.
        string tools = Wire.Compact(request["tools"] ?? declaration);

        if (tools.Contains(fixture.Answer, StringComparison.Ordinal)) return false;

        List<string> withheld = [];

        foreach (string path in fixture.Files.Keys.Union(fixture.Paths))
        {
            if (!path.Contains('/')) continue; // The public directory name is not a fixture filename.

            string name = Path.GetFileName(path);

            if (tools.Contains(name, StringComparison.OrdinalIgnoreCase)) return false;

            if (!fixture.Prompt.Contains(path, StringComparison.Ordinal)) withheld.Add(name);
        }

        // Walk history in order. A subsequent receipt cannot excuse an earlier disclosure.
        int results = 0;

        foreach (var message in request["messages"]!.AsArray())
        {
            if (AsText(message?["role"]) == "tool") results++;

            if (results >= 2) break;

            string text = Wire.Compact(message);

            if (results == 0 && withheld.Any(name => text.Contains(name, StringComparison.OrdinalIgnoreCase))) return false;

            // Recovery's fallback is explicitly public in the user instruction.
            if (!fixture.Missing && text.Contains(fixture.Answer, StringComparison.Ordinal)) return false;
        }

        return true;
    }

    internal static bool Matches(JsonNode function, bool expected, bool literal)
    {
        string description = AsText(function["description"]) ?? "";

        bool baseline = description.EndsWith(Manifest.ConditionalInstruction, StringComparison.Ordinal);

        bool candidate = description.EndsWith(Manifest.LiteralInstruction, StringComparison.Ordinal);

        if (function["parameters"]?["properties"] is not JsonObject parameters) return false;

        if (!parameters.ContainsKey("metamagic")) return !candidate && !baseline;

        if (!expected || !(literal ? candidate : baseline) || parameters["metamagic"] is not JsonObject control) return false;

        static bool Closed(JsonObject schema, params string[] fields) =>
            AsText(schema["type"]) == "object" && schema["additionalProperties"]?.GetValueKind() == JsonValueKind.False
            && schema["required"] is JsonArray required && required.Count == fields.Length
            && fields.All(name => required.Any(field => AsText(field) == name))
            && schema["properties"] is JsonObject properties && Evaluation.Exact(properties, fields);

        if (!Closed(control, "version", "when", "action")) return false;

        var properties = control["properties"]!;

        if ((properties["version"]?["enum"] as JsonArray) is not [var v] || Integer(v) != 1
            || (properties["when"]?["enum"] as JsonArray) is not [var guard] || AsText(guard) != "readRangeCompleted"
            || properties["action"] is not JsonObject action || !Closed(action, "tool", "arguments")) return false;

        var successor = action["properties"]!;

        if ((successor["tool"]?["enum"] as JsonArray) is not [var tool] || AsText(tool) != "read_file"
            || successor["arguments"] is not JsonObject range) return false;

        // The incumbent may advertise native paging. The literal candidate may only defer the three range arguments.
        if (literal && !Closed(range, "relativePath", "startLine", "endLine")) return false;

        return range["properties"] is JsonObject args && AsText(args["relativePath"]?["type"]) == "string"
            && AsText(args["startLine"]?["type"]) == "integer" && AsText(args["endLine"]?["type"]) == "integer"
            && !args.ContainsKey("metamagic");
    }

    // Only a bounded category escapes. Model text, paths, arguments and error payloads stay in the disposable arm.
    internal static string Refusal(SustainedCase fixture, JsonArray sends, JsonArray events)
    {
        var refused = sends.First(s => s!["refused"].Yes())!;

        string kind = (refused["reply"]?["toolCalls"] as JsonArray) switch
        {
            [var call] => AsText(call?["name"]) switch
            {
                "read_file" => "Read",
                "list_directory" => "List",
                _ => "Other",
            },
            { Count: > 1 } => "Multiple",
            _ => "Other",
        };

        if (Integer(refused["priorToolResults"]) is not > 0) return "first" + kind;

        bool missing = fixture.Missing && sends.Count == 2 && ReferenceEquals(sends[1], refused)
            && Integer(refused["priorToolResults"]) == 1 && MissingRead(fixture.Paths[0], sends[0]!, events);

        return (missing ? "afterNotFound" : "followup") + kind;
    }

    private static bool MissingRead(string path, JsonNode first, JsonArray events)
    {
        if (Integer(first["priorToolResults"]) != 0 || !ProbeEvidence.Successful(first)
            || (first["reply"]?["toolCalls"] as JsonArray) is not [var call] || AsText(call?["name"]) != "read_file"
            || AsText(call?["id"]) is not { Length: > 0 } id || id.StartsWith("metamagic_", StringComparison.Ordinal)
            || call?["arguments"] is not JsonObject args || AsText(args["relativePath"]) != path
            || Integer(args["startLine"]) != 1 || Integer(args["endLine"]) != 1) return false;

        var result = events.FirstOrDefault(e => AsText(e?["type"]) == "toolResult");

        if (AsText(result?["data"]) is not string data) return false;

        JsonObject checks = [];

        var ids = NativeReads(events, checks, [Arg(path)], [data.Trim()], true);

        return ids is [var actual] && actual == id && checks.All(field => field.Value.Yes());
    }
}
