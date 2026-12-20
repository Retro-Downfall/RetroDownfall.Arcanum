using System.Text.Json;
using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic;

internal static class ProbeEvidence
{
    internal static bool Missing(Exception e) => e is InvalidDataException or InvalidOperationException or ArgumentException
        or IndexOutOfRangeException or KeyNotFoundException or FormatException or OverflowException or NullReferenceException
        or IOException or HttpRequestException or JsonException;

    internal static bool Yes(this JsonNode? value) => value?.GetValueKind() == JsonValueKind.True;

    internal static bool Positive(this JsonNode? value) => value is not null && value.Number() > 0;

    internal static string[][] Messages(JsonNode? rows) => rows!.AsArray().Reverse()
        .Select(row => row!["message"].Text().Replace("\"", "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToArray();

    internal static bool Successful(JsonNode? send) => send is not null && send["attempted"].Yes() && send["forwarded"].Yes()
        && send["status"].Number() == 200 && !send["incomplete"].Yes() && send["observationError"] is null;

    // Resolve both receipt slots independently from the captured native calls before trusting a callback link.
    internal static bool CertifiedPair(JsonArray events, string[] calls, string[] results, int[] counts,
        string revision, string work, Func<string, JsonObject> fetch)
    {
        string[] ids = [events[0]!["predecessor"].Text(), events[1]!["successor"].Text()];

        JsonArray rows = [];

        for (int i = 0; i < ids.Length; i++)
        {
            Wire.Require(Transport.ValidId(ids[i]), "receiptId");

            var row = fetch(ids[i]);

            Wire.Require(row["receiptId"].Text() == ids[i] && ids[i] == Transport.NativeId("RetroDownfall.Arcanum/receipt-format-v1",
                row["assistantEntryId"].Text(), calls[i], i, 0, "read_file")
                && results[i] == Transport.NativeId("RetroDownfall.Arcanum/entry-format-v1", ids[i], "result"), "receiptSlot");

            rows.Add((JsonNode)row.Copy());
        }

        return Transport.VerifyLinks(events, rows, results[..2], calls[..2], counts[..2], revision, work).Count == 1;
    }
}
