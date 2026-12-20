using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Remember private fingerprints only. Prefixes end on complete JSON units.</summary>
internal sealed partial class RequestHistory(string effort)
{
    private static readonly string[] Sources = ["declarations", "instructions", "caller", "retrieval", "summaries", "toolHistory", "other"];

    private readonly HashSet<string> requests = [];

    private List<(string Source, string Hash)> previous = [];

    // These section boundaries are specific to the controlled fixtures.
    [GeneratedRegex(@"(### (?:Session|Campaign) Summary \(compressed context\).*?(?=\n### |\z)|// Indexed guidance for the review\. The old summary is stale\. Read the original receipt\.)", RegexOptions.Singleline)]
    private static partial Regex Sections();

    internal JsonObject Measure(JsonObject request)
    {
        List<(string Source, string Hash)> units = [];

        var membership = previous.ToHashSet();

        var sizes = Sources.ToDictionary(s => s, _ => 0);

        var reused = Sources.ToDictionary(s => s, _ => 0);

        int prefix = 0, references = 0;

        bool matching = true;

        void Add(string source, JsonNode? value)
        {
            string encoded = Wire.Compact(value);

            int bytes = Encoding.UTF8.GetByteCount(encoded);

            var unit = (source, Wire.Hash(encoded));

            matching &= units.Count < previous.Count && previous[units.Count] == unit;

            if (matching) prefix += bytes;

            if (membership.Contains(unit)) reused[source] += bytes;

            sizes[source] += bytes;

            units.Add(unit);
        }

        foreach (var tool in request["tools"]?.AsArray() ?? []) Add("declarations", tool);

        List<string> calls = [], results = [];

        foreach (var message in request["messages"]!.AsArray())
        {
            string role = message!["role"].Text();

            if (role == "tool")
            {
                results.Add(message["tool_call_id"].Text());

                if (message["content"]?.ToString().StartsWith("[Exact duplicate of read ", StringComparison.Ordinal) == true) references++;
            }

            var invocation = message["tool_calls"]?.AsArray();

            if (invocation != null) calls.AddRange(invocation.Select(call => call!["id"].Text()));

            if (role == "system" && message["content"] is JsonValue content && content.TryGetValue<string>(out var text))
            {
                string[] parts = Sections().Split(text);

                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i].Length > 0)
                        Add(i % 2 == 0 ? "instructions" : parts[i] == HistoryProbe.Guide ? "retrieval" : "summaries", parts[i]);
                }
            }
            else Add(role == "user" ? "caller" : role == "tool" || invocation?.Count > 0 ? "toolHistory" : "other", message);
        }

        string body = Wire.Compact(request);

        previous = units;

        var budget = request["max_completion_tokens"] ?? request["max_tokens"];

        static JsonObject Counters(Func<string, int> get) => new(Sources.Select(s => KeyValuePair.Create<string, JsonNode?>(s, get(s))));

        return new()
        {
            ["prefixBytes"] = prefix,
            ["exactReplay"] = !requests.Add(Wire.Hash(body)),
            ["paired"] = calls.SequenceEqual(results),
            ["breakpoints"] = body.AsSpan().Count("\"cache_control\":"),
            ["bytes"] = Counters(s => sizes[s]),
            ["reusedBytes"] = Counters(s => reused[s]),
            ["estimatedTokens"] = Counters(s => (sizes[s] + 3) / 4),
            ["maxOutput"] = budget is JsonValue number && number.TryGetValue<int>(out int limit) ? limit : null,
            ["reasoningMatches"] = request["reasoning_effort"]?.ToString() == effort,
            ["references"] = references,
        };
    }
}
