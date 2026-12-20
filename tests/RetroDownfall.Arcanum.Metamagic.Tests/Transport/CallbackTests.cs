using System.Text.Json.Nodes;
using Xunit;
using static RetroDownfall.Arcanum.Metamagic.Transport;

namespace RetroDownfall.Arcanum.Metamagic;

public sealed class CallbackTests
{
    internal static string Id(int n) => $"00000000-0000-0000-0000-{n:x12}";

    internal static readonly byte[] Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

    internal static readonly string[] Calls = ["native", "metamagic_" + Id(10).Replace("-", ""), "metamagic_" + Id(11).Replace("-", "")];

    internal static readonly JsonObject[] Reads = [ReadProof.Ready, ReadProof.Result, Arg("docs/third.txt")];

    internal const string Fingerprint = "5bcb223851470a8fafcbe49ee0cfce7ef0d9c007dc7ade0b3fd0408c6f5444fa";

    private static readonly string[] Literals = ["read_file:1:1:docs/ready.txt", "readRangeCompleted", "read_file:1:1:docs/result.txt"];

    internal static JsonArray Receipts() => new(Calls.Select((call, i) =>
    {
        string id = NativeId("RetroDownfall.Arcanum/receipt-format-v1", Id(4), call, i, 0, "read_file");

        return new JsonObject
        {
            ["state"] = "completed", ["receiptId"] = id, ["round"] = i, ["call"] = 0,
            ["assistantEntryId"] = Id(4), ["resultEntryId"] = NativeId("RetroDownfall.Arcanum/entry-format-v1", id, "result")
        };
    }).ToArray());

    internal static JsonArray Logs(JsonArray receipts, bool chain = true, string? target = null, string? revision = null, int slot = 1,
        string fingerprint = Fingerprint, string[]? nodes = null)
    {
        var events = new JsonArray();

        string scope = $"{Id(1)}|{Id(2)}|{revision ?? "revision"}|{Id(3)}";

        for (int i = 0; i < (chain ? 2 : 1); i++)
        {
            string callback = Id(20 + i);

            string action = target ?? (i == 0 ? Literals[2] : "read_file:1:1:docs/third.txt");

            string plan = chain ? Seal(Key, "plan-v2", fingerprint, nodes?[i] ?? (i == 0 ? "b" : "c"))
                : Seal(Key, "plan-v1", Literals[0], Literals[1], action);

            string binding = $"{scope}|{i + slot}|{Id(10 + i)}|{receipts[i]!["receiptId"]}|{plan}|{Seal(Key, "action-v1", action)}";

            string tag = Seal(Key, "register", callback, binding);

            string successor = receipts[i + 1]!["receiptId"].Text();

            string confirmation = Seal(Key, "confirmed", tag, successor);

            events.Insert(0, new JsonObject { ["message"] = $"Metamagic callback {callback} register \"{binding}|{tag}\"" });

            events.Insert(0, new JsonObject { ["message"] = $"Metamagic callback {callback} confirmed {successor} \"{confirmation}\"" });
        }

        if (chain) events.Insert(0, new JsonObject { ["message"] = $"Metamagic callback {Id(30)} fallback {scope}|3 planComplete" });

        return events;
    }

    [Fact]
    public void NativeReceiptVectorUsesNfcTrimmedUtf8LengthAndBigEndianFields()
    {
        Assert.Equal("a6404de8-ac5d-85e9-a9ef-105bbced97e5", NativeId(" caf ", 5));

        Assert.Equal(NativeId("caf\u00e9", 1), NativeId(" cafe\u0301 ", 1));

        Assert.False(ValidId(Guid.Empty.ToString()));
    }

    [Fact]
    public void SingleCallbackRequiresExactActionOwnerAndOrderedSeals()
    {
        var receipts = Receipts();

        var logs = Logs(receipts, false);

        var (events, fallback) = ParseCallbacks(logs, Key, Id(1), "revision", Wire.Hash(Id(3)), Literals);

        Assert.Empty(fallback);

        receipts.RemoveAt(2);

        var results = receipts.Select(r => r!["resultEntryId"].Text()).ToArray();

        Assert.Single(VerifyLinks(events, receipts, results, Calls[..2], [0, 2], "revision", Id(1)));

        foreach (int[] sends in new int[][] { [0, 1, 2], [0], [0, 3], [0, -1, 2] })
        {
            Assert.Throws<InvalidDataException>(() => VerifyLinks(events, receipts, results, Calls[..2], sends, "revision", Id(1)));
        }

        var forged = Assert.Throws<InvalidDataException>(() => ParseCallbacks(logs, [1], Id(1), "revision", Wire.Hash(Id(3)), Literals));

        Assert.Equal("omissionBinding", forged.Message);

        Assert.Throws<InvalidDataException>(() => ParseCallbacks(logs, Key, Id(1), "revision", Wire.Hash(Id(5)), Literals));

        Assert.Throws<InvalidDataException>(() => ParseCallbacks(logs, Key, Id(9), "revision", Wire.Hash(Id(3)), Literals));

        foreach (var changed in new[]
        {
            Logs(receipts, false, target: "read_file:2:2:docs/result.txt"),
            Logs(receipts, false, revision: "other"),
            Logs(receipts, false, slot: 2),
            new JsonArray(logs[0]!.DeepClone()),
            new JsonArray(logs[1]!.DeepClone(), logs[0]!.DeepClone())
        })
        {
            Assert.Throws<InvalidDataException>(() => ParseCallbacks(changed, Key, Id(1), "revision", Wire.Hash(Id(3)), Literals));
        }

        logs.Insert(0, new JsonObject { ["message"] = $"Metamagic callback {Id(20)} fallback {Id(1)}|{Id(2)}|revision|{Id(3)}|2 consumed" });

        Assert.Throws<InvalidDataException>(() => ParseCallbacks(logs, Key, Id(1), "revision", Wire.Hash(Id(3)), Literals));
    }

    [Fact]
    public void ChainNeedsTwoIndependentConfirmationsAndOneTerminalPlanComplete()
    {
        var logs = Logs(Receipts());

        Assert.Equal(2, ParseChain(logs, Key).Count);

        foreach (var (index, source, target) in new[]
        {
            (0, "planComplete", "guardMiss"), (0, "|3 ", "|4 "), (0, Id(30), Id(20)),
            (1, Id(21), Id(20)), (2, "revision", "forgery"), (3, "confirmed", "retired")
        })
        {
            var changed = logs.DeepClone().AsArray();

            changed[index]!["message"] = changed[index]!["message"].Text().Replace(source, target);

            Assert.Throws<InvalidDataException>(() => ParseChain(changed, Key));
        }

        for (int i = 0; i < logs.Count; i++)
        {
            var changed = logs.DeepClone().AsArray();

            changed.RemoveAt(i);

            Assert.Throws<InvalidDataException>(() => ParseChain(changed, Key));
        }

        logs.Insert(0, logs[0]!.DeepClone());

        Assert.Throws<InvalidDataException>(() => ParseChain(logs, Key));
    }

    [Fact]
    public void TwoCallbacksShareOnlyTheMiddleReceiptAndUseTheSameAuthorAndPlan()
    {
        var receipts = Receipts();

        var callbacks = ParseChain(Logs(receipts), Key);

        var results = receipts.Select(r => r!["resultEntryId"].Text()).ToArray();

        void Verify(JsonArray links, JsonArray rows) =>
            VerifyReadReceipts(links, Key, Id(1), Id(3), Calls, results, rows, Reads, Fingerprint, ["b", "c"]);

        Verify(callbacks, receipts);

        foreach (string field in new[] { "work", "attempt", "author", "revision", "callbackId", "decision", "predecessorReceipt", "successorReceipt", "planSeal", "actionSeal", "round" })
        {
            var changed = callbacks.DeepClone().AsArray();

            changed[1]![field] = field switch
            {
                "callbackId" or "decision" or "planSeal" or "actionSeal" => callbacks[0]![field]!.DeepClone(),
                "round" => 3,
                _ => Id(42)
            };

            Assert.Throws<InvalidDataException>(() => Verify(changed, receipts));
        }

        foreach (string field in new[] { "state", "resultEntryId", "receiptId", "assistantEntryId", "round", "call" })
        {
            var changed = receipts.DeepClone().AsArray();

            changed[1]![field] = field is "round" or "call" ? 2 : Id(99);

            Assert.Throws<InvalidDataException>(() => Verify(callbacks, changed));
        }
    }
}
