using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Transport;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Check the entire reply before release. Reconcile the wire order independently after settlement.</summary>
internal sealed class IndependentReads(SustainedCase fixture, bool serial)
{
    private readonly List<string> _paths = [];

    private readonly List<string> _ids = [];

    internal bool SerialRefusal { get; private set; }

    internal bool Accept(JsonObject send)
    {
        if (send["reply"]?["toolCalls"] is not JsonArray calls || Integer(send["priorToolResults"]) != _paths.Count
            || _paths.Count + calls.Count > fixture.Paths.Length) return false;

        if (serial && calls.Count > 1)
        {
            SerialRefusal = true;

            return false;
        }

        List<string> paths = [], ids = [];

        foreach (var call in calls)
        {
            if (AsText(call?["name"]) != "read_file" || AsText(call?["id"]) is not { Length: > 0 and <= 256 } id
                || id.StartsWith("metamagic_", StringComparison.Ordinal) || id.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
                || ids.Contains(id) || _ids.Contains(id)
                || call?["arguments"] is not JsonObject args || AsText(args["relativePath"]) is not string path
                || !fixture.Paths.Contains(path) || paths.Contains(path) || _paths.Contains(path)
                || Integer(args["startLine"]) != 1 || Integer(args["endLine"]) != 1 || args.Count != 3)
                return false;

            paths.Add(path);

            ids.Add(id);
        }

        _paths.AddRange(paths);

        _ids.AddRange(ids);

        return true;
    }

    internal static string History(IEnumerable<string> ids) => Digest(new JsonArray([.. ids.Select(id => (JsonNode)id)]));

    // Use the original first-send grouping and every subsequent result prefix, never the mode name.
    internal int Verify(JsonArray sends, string[] paths, string[] ids)
    {
        var copy = new IndependentReads(fixture, serial);

        int groups = 0;

        for (int index = 0; index < sends.Count; index++)
        {
            var send = sends[index]!.AsObject();

            Require(send["history"].Text() == History(copy._ids) && copy.Accept(send), "batchHistory");

            int count = send["reply"]!["toolCalls"]!.AsArray().Count;

            Require((count == 0) == (index == sends.Count - 1), "batchTermination");

            if (count > 1) groups++;
        }

        Require(ids.SequenceEqual(copy._ids) && paths.SequenceEqual(copy._paths), "batchJoin");

        return groups;
    }
}
