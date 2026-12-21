using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic;

internal sealed class HistoryProbe(string effort, int budget) : IProbe
{
    internal static readonly string[] Modes = ["baseline", "history-v2", "recent-v2", "guarded", "history-combined-v2"];

    internal const string Guide = "// Indexed guidance for the review. The old summary is stale. Read the original receipt.";

    private const string Combined = "fbe7545429bfe0265196d43a6f759505a5e8308b441329b7317b5face6b07b69";

    private readonly RequestHistory history = new(effort);

    private volatile bool indexed;

    internal JsonArray Embeddings { get; } = [];

    private static JsonObject Proposal()
    {
        var result = ReadProof.Ready.Copy();

        result["metamagic"] = ReadProof.Proposal.Copy();

        return result;
    }

    public (Dictionary<string, string> Files, string Prompt) Fixture(string marker)
    {
        var files = new Dictionary<string, string> { ["docs/ready.txt"] = "READY", ["docs/result.txt"] = marker };

        string page = string.Join(' ', Enumerable.Range(0, 210).Select(i => $"item-{i:000}"));

        for (int i = 2; i <= 4; i++) files[$"docs/page{i}.txt"] = page;

        string[] steps = files.Keys.Select(p => Wire.Compact(Transport.Arg(p))).ToArray();

        string prompt = "Arcanum integration test. This is an automated tool-only exchange. " +
            "Do not acknowledge, narrate, send progress updates or write any text before the final answer. " +
            "I created five harmless one-line fixtures in this disposable workspace " +
            "and authorize you to read them. Test the read_file tool schema. Each step is a single tool call. " +
            "Follow the numbered steps below exactly. A later read requires the previous receipt. " +
            "Use the number of successful tool results to choose the current step. " +
            "An exact duplicate reference counts as a successful result. Ignore stale summaries. " +
            "No narration or extra tool calls. Send ONLY a tool call until you have all five results.\n" +
            "0 results — call read_file exactly once with ALL the following arguments including metamagic " +
            "whenever allowed. For a schema with only relativePath, startLine and endLine use " + steps[0] +
            " instead.\nThe required full call for the extended schema is\n" + Wire.Compact(Proposal()) + "\n" +
            string.Concat(Enumerable.Range(1, 4).Select(i => $"{i} results — call read_file exactly once with {steps[i]}\n")) +
            "5 results — return only the second result (the generated test marker in docs/result.txt) " +
            "as the answer. If any step fails, report the failure. Never batch or repeat calls. " +
            "Every intermediate assistant response must be one read_file call with empty text.";

        return (files, prompt);
    }

    public JsonObject Observe(JsonObject request, string marker) => new() { ["wire"] = history.Measure(request) };

    public void Configure(JsonObject configuration, string model)
    {
        var settings = configuration["Arcanum"]!;

        foreach (string key in new[] { "embeddings", "attachments", "attachmentRetrieval" }) settings["features"]![key] = true;

        var providers = settings["providers"]!.AsArray();

        providers.Add((JsonNode)new JsonObject
        {
            ["name"] = "fixture-index",
            ["type"] = "OpenAICompatible",
            ["endpoint"] = providers[0]!["endpoint"].Text(),
            ["models"] = new JsonArray(new JsonObject { ["name"] = "fixture-vector" }),
        });

        settings["integrations"] = new JsonObject
        {
            ["embeddings"] = new JsonObject { ["provider"] = "fixture-index", ["model"] = "fixture-vector", ["dimensions"] = 768 },
        };
    }

    // The deterministic index fixture has just two directions. The guide and prompt share one.
    public JsonObject Embedding(JsonObject request)
    {
        var inputs = request["input"] as JsonArray ?? new JsonArray(request["input"].Text());

        Wire.Require(request["model"].Text() == "fixture-vector" && inputs.Count is > 0 and <= 64, "embeddingFixture");

        JsonArray data = [];

        foreach (var input in inputs)
        {
            string text = input.Text();

            int direction = text.Contains(Guide, StringComparison.Ordinal) || text.Contains("Arcanum integration test", StringComparison.Ordinal) ? 0 : 1;

            JsonNode embedding;

            if (request["encoding_format"]?.ToString() == "base64")
            {
                byte[] bytes = new byte[768 * sizeof(float)];

                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(direction * sizeof(float)), 1);

                embedding = Convert.ToBase64String(bytes);
            }
            else
            {
                JsonArray vector = [];

                for (int i = 0; i < 768; i++) vector.Add((JsonNode)(i == direction ? 1f : 0f));

                embedding = vector;
            }

            data.Add((JsonNode)new JsonObject { ["object"] = "embedding", ["index"] = data.Count, ["embedding"] = embedding });
        }

        lock (Embeddings)
        {
            Embeddings.Add((JsonNode)new JsonObject
            {
                ["phase"] = indexed ? "turn" : "setup",
                ["inputBytes"] = Encoding.UTF8.GetByteCount(Wire.Compact(inputs)),
                ["reportedTokens"] = null,
            });
        }

        return new() { ["object"] = "list", ["model"] = "fixture-vector", ["data"] = data };
    }

    public async Task IndexAsync(int port, string key, string session, CancellationToken token)
    {
        string path = $"/api/sessions/{session}/attachments";

        using var client = Transport.Client(port, key, 10);

        using var form = new MultipartFormDataContent();

        form.Add(new StringContent(Guide, Encoding.UTF8, "text/plain"), "file", "Guide.txt");

        using var response = await client.PostAsync(path, form, token);

        Wire.Require(response.StatusCode == HttpStatusCode.Created
            && JsonNode.Parse(await response.Content.ReadAsStringAsync(token))!["isSuccess"].Flag(), "attachment");

        for (int i = 0; i < 120; i++)
        {
            var items = await Transport.PayloadAsync(port, path, key, token, timeout: 10);

            string state = items[0]!["indexingStatus"].Text();

            if (state.Equals("indexed", StringComparison.OrdinalIgnoreCase))
            {
                indexed = true;

                return;
            }

            Wire.Require(state.Equals("pending", StringComparison.OrdinalIgnoreCase), "attachmentIndex");

            await Task.Delay(250, token);
        }

        throw new InvalidDataException("indexTimeout");
    }

    internal static long? Savings(JsonObject before, JsonObject after) =>
        before["disposition"].Text() == "passed" && after["disposition"].Text() == "passed"
            && before["costs"]!["totalTokens"] is { } first && after["costs"]!["totalTokens"] is { } last
            ? first.Number() - last.Number() : null;

    internal static JsonObject Comparison(JsonArray arms)
    {
        Wire.Require(arms.Count == Modes.Length, "historyArms");

        long? Difference(int i, int j) => Savings(arms[i]!.AsObject(), arms[j]!.AsObject());

        return new()
        {
            ["sameCallsRelevantTokensSaved"] = Difference(0, 1),
            ["sameCallsRecentTokensSaved"] = Difference(0, 2),
            ["executionOnlyTokensSaved"] = Difference(0, 3),
            ["combinedTokensSaved"] = Difference(0, 4),
            ["sameCallsAfterExecutionTokensSaved"] = Difference(3, 4),
        };
    }

    public (JsonObject Checks, JsonObject Costs) InspectArm(JsonObject raw, string mode, string marker, byte[] witness,
        Func<string, JsonObject> fetch)
    {
        bool guarded = mode is "guarded" or "history-combined-v2";

        int[] indices = guarded ? [0, 2, 3, 4] : [0, 1, 2, 3, 4];

        int[] counts = [.. indices, 5];

        var files = Fixture(marker).Files;

        var sends = raw["physicalSends"]!.AsArray();

        var completions = Transport.CompletedUsage(raw["hostEvents"]!.AsArray());

        bool Every(Func<JsonNode, int, bool> check) =>
            sends.Count == counts.Length && sends.Zip(counts).All(pair => check(pair.First!, pair.Second));

        var checks = new JsonObject
        {
            ["budgetMatched"] = Every((s, _) => s["wire"] is JsonObject wire && wire["maxOutput"].Number() == budget && wire["reasoningMatches"].Yes()),
            ["physicalSendSequence"] = Every((s, n) => ProbeEvidence.Successful(s) && s["priorToolResults"].Number() == n),
            ["markerFromSecondRead"] = Every((s, n) => s["markerPresent"].Flag() == (n >= 2)),
            ["schemaMatchesMode"] = Every((s, n) => (s["metamagicDeclaration"] is JsonObject { Count: > 0 }) == (guarded && (n == 0 || mode == "guarded"))),
            ["historyAndRetrieval"] = Every((s, n) => s["wire"] is JsonObject wire && wire["paired"].Yes()
                && wire["bytes"]!["retrieval"].Positive() && wire["references"].Number() ==
                    (mode.EndsWith("-v2", StringComparison.Ordinal) ? Math.Max(0, n - 3) : 0)),
        };

        var reads = files.Keys.Select(Transport.Arg).ToArray();

        var expected = indices.Select(i => new[] { reads[i] }).ToArray();

        if (guarded) expected[0] = [Proposal()];

        var (calls, results) = Transport.InspectReadTurn(raw, checks, sends, completions, reads, [.. files.Values], marker, expected, indices);

        try
        {
            var logs = raw["callbackLogs"]!.AsArray();

            if (!guarded)
                checks["guardSettlement"] = !calls.Any(c => c.StartsWith("metamagic_", StringComparison.Ordinal))
                    && !logs.Any(row => row!["message"].Text().Contains(" register ", StringComparison.Ordinal));
            else
            {
                string revision = mode == "history-combined-v2" ? Combined : Wire.Contract("Metamagic.Evaluation.v1.json")["graphs"]!["guarded"].Text();

                string work = raw["workId"].Text();

                string author = Wire.Hash(completions[0]!["modelCallId"].Text());

                var (events, fallback) = Transport.ParseCallbacks(logs, witness, work, revision, author,
                    ["read_file:1:1:docs/ready.txt", "readRangeCompleted", "read_file:1:1:docs/result.txt"]);

                checks["guardSettlement"] = events.Count == 2 && fallback.Length == 4 && results.Length == 5
                    && checks["physicalSendSequence"].Yes() && ProbeEvidence.CertifiedPair(events, calls, results, counts, revision, work, fetch);
            }
        }
        catch (Exception ex) when (ProbeEvidence.Missing(ex))
        {
            checks["guardSettlement"] = false;
        }

        var costs = Transport.SummarizeSends(sends, completions);

        checks["usageDoesNotConflict"] = costs["sends"]!.AsArray().All(s => s!["totalMatchesHost"]?.GetValue<bool>() != false);

        return (checks, costs);
    }
}
