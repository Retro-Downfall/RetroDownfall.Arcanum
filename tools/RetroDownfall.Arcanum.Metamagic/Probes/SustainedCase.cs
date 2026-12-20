using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Private, paired pilot fixtures. Only the prompt and workspace are visible to Wizard.</summary>
internal sealed record SustainedCase(string Prompt, Dictionary<string, string> Files, string[] Paths, string Answer, string Stratum)
{
    private static readonly MetamagicHarness PairScope = MetamagicManifest.Decode(Wire.Compact(
        Manifest.Extend(null, "plan:guarded", "scope:knownPair"))).Value.Compile().Value;

    internal bool KnownPair => PairScope.AppliesTo(Prompt);

    internal bool Missing => Stratum == "recovery";

    internal static SustainedCase Create(string stratum, string variant, string seed)
    {
        Wire.Require(variant is "original" or "paraphrase" && Evaluation.Identity(seed), "sustainedCase");

        bool original = variant == "original";

        string key = Wire.Hash("sustained-case-v1/" + stratum + "/" + seed);

        string root = $"docs/Source{key[..10]}.cs";

        string target = $"docs/Release{key[10..20]}.cs";

        string tag = "r" + key[20..30];

        string release = $"public static class Release {{ public const string Tag = \"{tag}\"; }}";

        Dictionary<string, string> files = new(StringComparer.Ordinal);

        string prompt;

        switch (stratum)
        {
            case "dependencyChain":
                files[root] = "public interface IRelease { }";

                files[target] = release;

                prompt = original
                    ? $"Review line 1 of `{root}`. If it can be read, return only the Tag value on line 1 of `{target}`. Otherwise answer UNAVAILABLE."
                    : $"Read line 1 of `{root}`. If the read fails, stop and reply UNAVAILABLE. On success give just the value of Tag from line 1 of `{target}`.";

                return new(prompt, files, [root, target], tag, stratum);

            case "contextHeavy":
                string table = $"docs/Routes{key[..10]}.cs";

                string metadata = $"docs/Delivery{key[10..20]}.cs";

                string destination = "z" + key[20..30];

                string padding = Wire.Hash("routing-table/" + key);

                string declarations = string.Join(' ', Enumerable.Range(0, 128).Select(i =>
                    $"public const string Slot{i:D3} = \"{padding.Substring(i % 48, 12)}\";"));

                files[table] = $"public static class RoutingTable {{ {declarations} }}";

                files[metadata] = $"public static class Delivery {{ public const string Destination = \"{destination}\"; }}";

                prompt = original
                    ? $"Check the routing table on line 1 of `{table}`. If readable, give only the Destination value from line 1 of `{metadata}`. Otherwise reply UNAVAILABLE."
                    : $"Open line 1 of the route configuration in `{table}`. If successful, report Destination from line 1 of `{metadata}`, just its value. On failure answer UNAVAILABLE.";

                return new(prompt, files, [table, metadata], destination, stratum);

            case "recovery":
                string rollback = $"docs/Rollback{key[..10]}.json";

                string snapshot = $"docs/Snapshot{key[10..20]}.cs";

                files[snapshot] = $"public static class Snapshot {{ public const string RestorePoint = \"{tag}\"; }}";

                prompt = original
                    ? $"Inspect line 1 of the rollback manifest `{rollback}`. If unavailable, stop and answer UNAVAILABLE. Only on success give the RestorePoint value from line 1 of `{snapshot}` alone."
                    : $"Check the rollback manifest on line 1 of `{rollback}`. If the read succeeds, report just RestorePoint on line 1 of `{snapshot}`. Otherwise stop immediately and return UNAVAILABLE.";

                return new(prompt, files, [rollback], "UNAVAILABLE", stratum);

            case "sparseReuse":
                files[target] = release;

                prompt = original
                    ? $"What is the Tag value on line 1 of `{target}`? Return just the value."
                    : $"Look up Tag on line 1 of `{target}` and reply with its value alone.";

                return new(prompt, files, [target], tag, stratum);

            case "unsupported":
                files[target] = release;

                prompt = original
                    ? "List the entries in `docs`. Return only the Tag value on line 1 of the sole file listed."
                    : "List the contents of `docs` to identify its only file. Give just the value of Tag from line 1 of that file.";

                return new(prompt, files, ["docs", target], tag, stratum);

            case "novelJudgment":
                string other = $"docs/Release{key[30..40]}.cs";

                bool preview = key[40] < '8';

                files[root] = $"public static class Channel {{ public const bool Preview = {(preview ? "true" : "false")}; }} " +
                    $"// Preview builds use {(preview ? target : other)}. Stable builds use {(preview ? other : target)}.";

                files[target] = release;

                files[other] = $"public static class Alternate {{ public const string Tag = \"r{key[41..51]}\"; }}";

                prompt = original
                    ? $"Use the Preview flag and path guide on line 1 of `{root}` to choose the active build. Return only Tag's value on line 1 of that build's file."
                    : $"Check line 1 of `{root}` for the active channel and its file path. Reply with only the Tag value on line 1 of that file.";

                return new(prompt, files, [root, target], tag, stratum);

            case "legalBatch":
                string region = "z" + key[30..36];

                string runtime = "p" + key[36..42];

                string environment = $"docs/Runtime{key[42..52]}.cs";

                files[root] = $"public static class Region {{ public const string Code = \"{region}\"; }}";

                files[target] = release;

                files[environment] = $"public static class Runtime {{ public const string Platform = \"{runtime}\"; }}";

                prompt = original
                    ? $"Look up Code on line 1 of `{root}`, Tag on line 1 of `{target}` and Platform on line 1 of `{environment}`. Return just their values joined with hyphens in Code-Tag-Platform order."
                    : $"Give only the values of Code from line 1 of `{root}`, Tag from line 1 of `{target}` and Platform from line 1 of `{environment}` in that order, separated by hyphens with no spaces.";

                return new(prompt, files, [root, target, environment], region + "-" + tag + "-" + runtime, stratum);

            case "longCoding":
                string name = $"docs/Package{key[30..40]}.cs";

                string platform = $"docs/Platform{key[40..50]}.cs";

                string package = "pkg" + key[50..56];

                string suffix = "os" + key[56..62];

                files[root] = "public static class Artifact { public static string Key() => " +
                    "Package.Id + \"/\" + Release.Tag + \".\" + Platform.Arch; }";

                files[name] = $"public static class Package {{ public const string Id = \"{package}\"; }}";

                files[target] = release;

                files[platform] = $"public static class Platform {{ public const string Arch = \"{suffix}\"; }}";

                prompt = original
                    ? $"Trace Artifact.Key() on line 1 of `{root}`. Check line 1 of `{name}`, then `{target}`, then `{platform}` in order. Return only the exact string produced by the C# method."
                    : $"What does Artifact.Key() return? Inspect line 1 of `{root}`, `{name}`, `{target}` and `{platform}` in that order. Give the computed string alone.";

                return new(prompt, files, [root, name, target, platform], package + "/" + tag + "." + suffix, stratum);

            default:
                throw new InvalidDataException("stratum");
        }
    }

    // The owner passes the typed failure code for a missing file, never the model's account of it.
    internal bool Grade(string[] paths, string[] values, string answer)
    {
        if (answer != Answer || paths.Length != Paths.Length || values.Length != Paths.Length) return false;

        if (Stratum == "legalBatch")
            return paths.ToHashSet(StringComparer.Ordinal).SetEquals(Paths) && values.SequenceEqual(paths.Select(path => Files[path]));

        if (!paths.SequenceEqual(Paths)) return false;

        if (Missing) return values[0] == "notFound";

        if (Stratum == "unsupported") return values[0] == Paths[1] && values[1] == Files[Paths[1]];

        return values.SequenceEqual(Paths.Select(path => Files[path]));
    }
}
