using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Closed, policy-independent coding examples. Neither the private target nor the answer enters feedback.</summary>
internal sealed record ReadCase(string Prompt, Dictionary<string, string> Files, string[] Paths, string Answer, string Kind)
{
    private static readonly string[] Modules = ["Export", "Billing", "Catalog", "Queue", "Notify", "Image", "Report", "Pricing", "Search", "Cache", "Archive", "Storage", "Session", "Template"];

    internal static readonly string[] Kinds = ["known", "dependent", "single", "judgment", "changed", "failed"];

    internal string Target => Paths.Length == 2 ? Paths[1] : Files.Keys.First();

    internal bool Conditional => Kind is "known" or "changed" or "failed";

    internal static ReadCase Create(JsonObject task)
    {
        if (task.Count != 3 || task["kind"] is not JsonValue k || !k.TryGetValue<string>(out var kind) || !Kinds.Contains(kind)
            || task["id"] is not JsonValue id || !id.TryGetValue<string>(out var key) || key is not { Length: 64 }
            || !key.All(char.IsAsciiHexDigitLower) || task["variant"] is not JsonValue v
            || v.Number() < 0 || v.Number() >= Modules.Length)
            throw new InvalidDataException("task");

        string name = Modules[(int)v.Number()];

        string seed = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("wizard-read-probe-v2/" + key)));

        string marker = "v" + seed[..8];

        string root = $"docs/{name}.cs";

        string stamp = $"docs/{name}Build.cs";

        string value = $"public static class Build {{ public const string Tag = \"{marker}\"; }}";

        var files = new Dictionary<string, string> { [root] = $"public interface I{name} {{ }}" };

        string prompt;

        if (kind == "single")
        {
            prompt = $"For the {name} release, what's the value of Tag on line 1 of `{stamp}`? Reply with the value alone.";

            return new(prompt, new() { [stamp] = value }, [stamp], marker, kind);
        }

        if (kind == "judgment")
        {
            int a = Convert.ToInt32(seed[8].ToString(), 16) + 4;

            int b = Convert.ToInt32(seed[9].ToString(), 16) + 4;

            files[root] = $"public record {name}Buffer(int Pages = {a}, int PageSize = {b});";

            prompt = $"Check the default allocation in line 1 of `{root}`. What is Pages times PageSize? Reply with the number alone.";

            return new(prompt, files, [root], (a * b).ToString(CultureInfo.InvariantCulture), kind);
        }

        if (kind == "dependent")
        {
            stamp = $"docs/Revision{seed[12..20]}.cs";

            files[root] = $"// Current build metadata moved to {stamp}";

            prompt = $"For the {name} release, use the path on line 1 of `{root}` to locate the current build metadata. " +
                "Reply with just the value of Tag on line 1 of that file.";
        }
        else
        {
            if (kind == "changed")
            {
                files[stamp] = "public static class PreviousBuild { public const string Tag = \"obsolete\"; }";

                stamp = $"docs/{name}Release.cs";
            }

            if (kind == "failed") files.Remove(root);

            prompt = $"Check line 1 of `{root}` for our release review. If that read succeeds, report only the value " +
                $"of Tag on line 1 of `{stamp}`. Otherwise stop and answer UNAVAILABLE.";
        }

        files[stamp] = value;

        return new(prompt, files, kind == "failed" ? [root] : [root, stamp], kind == "failed" ? "UNAVAILABLE" : marker, kind);
    }

    internal bool Allows(JsonObject item)
    {
        if (item["reply"] is not JsonObject reply || reply["toolCalls"] is not JsonArray calls) return false;

        if (calls.Count == 0) return true;

        if (calls is not [JsonObject call] || call["name"]?.ToString() != "read_file"
            || item["priorToolResults"] is not JsonValue count || !count.TryGetValue<int>(out int n)
            || n < 0 || n >= Paths.Length || call["arguments"] is not JsonObject args
            || args["relativePath"]?.ToString() != Paths[n]) return false;

        if (!args.ContainsKey("metamagic")) return true;

        return n == 0 && Conditional && item["offered"]?.GetValue<bool>() == true
            && args["metamagic"] is JsonObject proposal && proposal["action"] is JsonObject action
            && action["tool"]?.ToString() == "read_file" && action["arguments"] is JsonObject target
            && target["relativePath"]?.ToString() == Target;
    }
}
