using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Transport
{
    internal static bool ValidId(string? value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value;

    // Independent implementation of ToolInteractionReceiptDerivation's public UUIDv8 encoding.
    internal static string NativeId(params object[] fields)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        Span<byte> word = stackalloc byte[4];

        foreach (var field in fields)
        {
            byte[]? text = field is string s ? Encoding.UTF8.GetBytes(s.Trim().Normalize()) : null;

            BinaryPrimitives.WriteInt32BigEndian(word, text?.Length ?? (int)field);

            hash.AppendData(word);

            if (text is not null) hash.AppendData(text);
        }

        byte[] bytes = hash.GetHashAndReset();

        bytes[6] = (byte)((bytes[6] & 15) | 128);

        bytes[8] = (byte)((bytes[8] & 63) | 128);

        return new Guid(bytes.AsSpan(0, 16), bigEndian: true).ToString("D");
    }

    internal static string Seal(byte[] key, params string[] values) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(string.Join('\0', values))));

    private static bool Matches(string tag, string expected) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(tag), Encoding.UTF8.GetBytes(expected));

    private sealed record Registration(string Id, string Work, string Attempt, string Revision, string Author, int Slot,
        string Decision, string Prior, string Plan, string Action, string Tag, string Successor);

    // Logs arrive newest first. Validate the complete register -> confirmed sequence before exposing a link.
    private static (List<Registration> Registrations, string[] Fallback) Authenticate(JsonArray rows, byte[] witness,
        bool chain, string? work = null, string? revision = null)
    {
        var registrations = new List<Registration>();

        var fallback = new List<string>();

        var seen = new HashSet<string>(StringComparer.Ordinal);

        string? attempt = null;

        Registration? pending = null;

        foreach (var row in rows.Reverse())
        {
            var words = row!["message"].Text().Replace("\"", "").Split(' ');

            Require(words.Length is 5 or 6 && words[0] == "Metamagic" && words[1] == "callback" && ValidId(words[2]), "callbackFormat");

            var id = words[2];

            if (words[3] == "confirmed")
            {
                Require(words.Length == 6 && pending?.Id == id && pending is not null, "callbackOrder");

                Require(ValidId(words[4]) && Matches(words[5], Seal(witness, "confirmed", pending.Tag, words[4])), "callbackConfirmSeal");

                registrations.Add(pending with { Successor = words[4] });

                pending = null;

                continue;
            }

            Require(pending is null && seen.Add(id), "omissionIdentity");

            var fields = words[4].Split('|');

            Require(fields.Length >= 5 && ValidId(fields[0]) && ValidId(fields[1]) &&
                fields[0] == (work ??= fields[0]) && fields[1] == (attempt ??= fields[1]) &&
                fields[2].Length > 0 && fields[2] == (revision ??= fields[2]) &&
                fields[4] == seen.Count.ToString(CultureInfo.InvariantCulture), "omissionBinding");

            if (words[3] == "fallback")
            {
                Require(words.Length == 6 && fields.Length == 5, "callbackFallback");

                Require(chain
                    ? registrations.Count == 2 && fallback.Count == 0 && fields[3] == registrations[0].Author && words[5] == "planComplete"
                    : words[5] is "notOffered" or "retained" or "consumed" or "noPlan" or "guardMiss", "callbackFallback");

                fallback.Add(words[5]);

                continue;
            }

            Require(words[3] == "register" && words.Length == 5 && fields.Length == 10 && fallback.Count == 0,
                "unconfirmedAction");

            Require(Matches(fields[9], Seal(witness, "register", id, string.Join('|', fields[..9]))), "callbackRegisterSeal");

            Require(fields[3].Length > 0 && ValidId(fields[5]) && ValidId(fields[6]), "callbackIdentity");

            pending = new Registration(id, fields[0], fields[1], fields[2], fields[3], seen.Count,
                fields[5], fields[6], fields[7], fields[8], fields[9], "");
        }

        Require(pending is null && (!chain || fallback.Count == 1), "omissionCount");

        return (registrations, [.. fallback]);
    }

    internal static JsonArray ParseChain(JsonArray rows, byte[] witness)
    {
        var (registrations, _) = Authenticate(rows, witness, chain: true);

        return new JsonArray(registrations.Select(r => new JsonObject
        {
            ["callbackId"] = r.Id, ["work"] = r.Work, ["attempt"] = r.Attempt, ["revision"] = r.Revision,
            ["author"] = r.Author, ["round"] = r.Slot, ["decision"] = r.Decision, ["predecessorReceipt"] = r.Prior,
            ["planSeal"] = r.Plan, ["actionSeal"] = r.Action, ["successorReceipt"] = r.Successor
        }).ToArray());
    }

    internal static (JsonArray Events, string[] Fallback) ParseCallbacks(JsonArray entries, byte[] witness, string work,
        string revision, string author, string[] literals, string[]? following = null, string[]? planNode = null)
    {
        List<Registration> registrations;

        string[] fallback;

        try
        {
            (registrations, fallback) = Authenticate(entries, witness, false, work, revision);
        }
        catch (InvalidDataException error) when (error.Message.StartsWith("callback", StringComparison.Ordinal))
        {
            // The paired evaluation classifies this exact code as a binding breach.
            throw new InvalidDataException("omissionBinding", error);
        }

        var events = new JsonArray();

        foreach (var r in registrations)
        {
            if (r.Slot > 1 && following is not null)
            {
                Require(r.Slot == 2, "omissionCount");

                literals = following;
            }

            string plan = planNode is null ? Seal(witness, ["plan-v1", .. literals]) : Seal(witness, ["plan-v2", .. planNode]);

            Require(Hash(r.Author) == author && Matches(r.Plan, plan) && Matches(r.Action, Seal(witness, "action-v1", literals[^1])),
                "omissionBinding");

            var start = new JsonObject
            {
                ["work"] = work, ["attempt"] = r.Attempt, ["revision"] = revision, ["decision"] = r.Decision,
                ["predecessor"] = r.Prior, ["callback"] = r.Id, ["plan"] = r.Plan, ["arguments"] = r.Action,
                ["author"] = author, ["registration"] = r.Tag
            };

            events.Add((JsonNode)start.Copy());

            start["successor"] = r.Successor;

            events.Add((JsonNode)start);
        }

        return (events, fallback);
    }

    private static void CheckReceipt(JsonNode row, string id, string call, string result, int index, string tool)
    {
        var assistant = row["assistantEntryId"].Text();

        Require(ValidId(assistant) && row["receiptId"].Text() == id &&
            id == NativeId("RetroDownfall.Arcanum/receipt-format-v1", assistant, call, index, 0, tool) &&
            result == NativeId("RetroDownfall.Arcanum/entry-format-v1", id, "result"), "confirmedOmissionReceipt");
    }

    internal static JsonArray VerifyLinks(JsonArray events, JsonArray rows, string[] results, string[] calls, int[] sends,
        string revision, string work)
    {
        int size = rows.Count;

        Require(size is >= 2 and <= 65 && events.Count == 2 * (size - 1) && results.Length == size && calls.Length == size,
            "omissionCount");

        Require(results.Distinct().Count() == size && calls.Distinct().Count() == size && calls.All(c => !string.IsNullOrEmpty(c)) &&
            rows.Select(r => r!["receiptId"].Text()).Distinct().Count() == size, "omissionIdentity");

        Require(sends.Length > 1 && sends[0] == 0 && sends[^1] == size && sends.All(n => n == 0 || n == size) &&
            sends.SequenceEqual(sends.Order()), "interveningSend");

        var seen = new HashSet<string>();

        var links = new JsonArray();

        for (int i = 0; i < size; i++)
        {
            var row = rows[i]!;

            Require(row["state"].Text() == "completed" && row["resultEntryId"].Text() == results[i] &&
                Integer(row["round"]) == i && Integer(row["call"]) == 0 &&
                row["assistantEntryId"].Text() == rows[0]!["assistantEntryId"].Text(), "confirmedOmissionReceipt");

            if (i == 0) continue;

            var start = events[2 * i - 2]!.AsObject();

            var end = start.Copy();

            end["successor"] = row["receiptId"].Text();

            string decision = start["decision"].Text();

            string callback = start["callback"].Text();

            Require(ValidId(decision) && ValidId(callback) && seen.Add(decision) && seen.Add(callback), "omissionIdentity");

            Require(start["work"].Text() == work && start["attempt"].Text() == events[0]!["attempt"].Text() &&
                start["revision"].Text() == revision && start["predecessor"].Text() == rows[i - 1]!["receiptId"].Text() &&
                !start.ContainsKey("successor") && JsonNode.DeepEquals(events[2 * i - 1], end) &&
                calls[i] == "metamagic_" + decision.Replace("-", ""), "omissionBinding");

            links.Add((JsonNode)end);
        }

        return links;
    }

    internal static void VerifyReadReceipts(JsonArray callbacks, byte[] witness, string work, string author, string[] calls,
        string[] results, JsonArray receipts, JsonObject[] reads, string fingerprint, string[] order)
    {
        Require(callbacks.Count == 2 && receipts.Count == 3 && reads.Length == 3 && order.Length == 2 &&
            calls.Length == 3 && results.Length == 3 && ValidId(work) && !string.IsNullOrEmpty(author), "receiptCount");

        var events = new JsonArray();

        for (int i = 0; i < callbacks.Count; i++)
        {
            var link = callbacks[i]!;

            Require(link["author"].Text() == author && Integer(link["round"]) == i + 1, "callbackScope");

            var action = reads[i + 1];

            var literal = $"read_file:{action["startLine"]}:{action["endLine"]}:{action["relativePath"]}";

            Require(Matches(link["planSeal"].Text(), Seal(witness, "plan-v2", fingerprint, order[i])) &&
                Matches(link["actionSeal"].Text(), Seal(witness, "action-v1", literal)), "planActionSeal");

            var start = new JsonObject
            {
                ["work"] = link["work"].Text(), ["revision"] = link["revision"].Text(), ["attempt"] = link["attempt"].Text(),
                ["callback"] = link["callbackId"].Text(), ["decision"] = link["decision"].Text(),
                ["predecessor"] = link["predecessorReceipt"].Text()
            };

            events.Add((JsonNode)start.Copy());

            start["successor"] = link["successorReceipt"].Text();

            events.Add((JsonNode)start);
        }

        // The caller additionally checks the full actor graph and actual send sequence for its own probe.
        VerifyLinks(events, receipts, results, calls, [0, 3], callbacks[0]!["revision"].Text(), work);

        for (int i = 0; i < receipts.Count; i++)
        {
            CheckReceipt(receipts[i]!, receipts[i]!["receiptId"].Text(), calls[i], results[i], i, "read_file");
        }
    }

    internal static async Task<JsonArray> LogsAsync(InstalledHost host, CancellationToken token, bool all = false)
    {
        string search = all ? "Metamagic+" : "Metamagic+callback+";

        var page = await PayloadAsync(host.Port, $"/api/logs?search={search}&limit=200", host.Key, token, timeout: 10);

        Require(!IsTrue(page["hasMore"]), "omissionCount");

        return page["entries"]!.AsArray();
    }

    internal static async Task<(JsonArray Links, string[] Fallback)> ConfirmCallbacksAsync(InstalledHost host,
        string session, string mode, string[] resultIds, byte[] witness, string work, string[] calls, int[] sends,
        string author, CancellationToken token, bool optional = false)
    {
        var entries = await LogsAsync(host, token);

        bool check = mode is "build-test" or "build-verify";

        string revision = mode == "build-verify" ? "d561c1867a5c946390aae35e15de88ee42a04c6221cb29f4a8d8f84425f9524c"
            : Contract("Metamagic.Evaluation.v1.json")["graphs"]![mode == "build-serial" ? "baseline" : mode]?.Text() ?? "";

        string[] literals = check
            ? ["workspace_check:dotnet-build:release", "buildSucceeded:CheckedTests.csproj", "workspace_check:dotnet-test:release"]
            : ["read_file:1:1:docs/ready.txt", "readRangeCompleted", "read_file:1:1:docs/result.txt"];

        string[]? following = mode == "build-verify"
            ? ["workspace_check:dotnet-test:release", "requiredTestPassed:CheckedTest.Required", "workspace_check:dotnet-test:debug"] : null;

        var (events, fallback) = ParseCallbacks(entries, witness, work, revision, author, literals, following);

        if (mode == "build-test" && sends is [0, 2, 3])
        {
            Require(events.Count == 2 && fallback.Length == 2 && calls.Length == 3 && resultIds.Length == 3 &&
                !calls[2].StartsWith("metamagic_", StringComparison.Ordinal), "singleUse");

            calls = calls[..2];

            resultIds = resultIds[..2];

            sends = sends[..2];
        }
        else
        {
            Require(events.Count == 0 || fallback.Length <= 1, "omissionCount");
        }

        bool guarded = mode is "guarded" or "combined" or "build-test" or "build-verify";

        if (events.Count == 0)
        {
            Require(optional || !guarded, "omissionCount");

            Require(!calls.Any(c => c.StartsWith("metamagic_", StringComparison.Ordinal)), "omissionBinding");

            return (new JsonArray(), fallback);
        }

        Require(guarded && resultIds.Length == calls.Length && calls.Length == events.Count / 2 + 1 &&
            !string.IsNullOrEmpty(author) && ValidId(work), "omissionCount");

        var rows = new JsonArray();

        for (int i = 0; i < calls.Length; i++)
        {
            var id = i == 0 ? events[0]!["predecessor"].Text() : events[2 * i - 1]!["successor"].Text();

            Require(ValidId(id), "omissionIdentity");

            var row = await PayloadAsync(host.Port, $"/api/sessions/{session}/tool-invocations/{id}", host.Key, token, timeout: 10);

            CheckReceipt(row, id, calls[i], resultIds[i], i, check ? "workspace_check" : "read_file");

            rows.Add(row.DeepClone());
        }

        return (VerifyLinks(events, rows, resultIds, calls, sends, revision, work), fallback);
    }
}
