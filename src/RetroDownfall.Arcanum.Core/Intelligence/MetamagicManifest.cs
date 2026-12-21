using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RetroDownfall.Arcanum.Core.Primitives;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicStrategy;

namespace RetroDownfall.Arcanum.Core.Intelligence;

internal sealed record MetamagicGeneration(string Parent, ImmutableArray<string> Operations)
{
    // Reserve, expose, complete and live admission deserialize separate immutable arrays.
    public bool Equals(MetamagicGeneration? other) => other is not null && Parent == other.Parent
        && Operations.AsSpan().SequenceEqual(other.Operations.AsSpan());

    public override int GetHashCode()
    {
        HashCode hash = new();

        hash.Add(Parent);

        foreach (string operation in Operations.AsSpan()) hash.Add(operation);

        return hash.ToHashCode();
    }
}

// The revision identifies behavior. The patch additionally commits to every ordered generation.
internal sealed record MetamagicRevision(int Version, string Compiler, string Plan, string Context, string Selection,
    string Adapter, string Evidence, string Scope, string Prompt, MetamagicDefinition Graph);

internal sealed record MetamagicManifest(int Version, string Compiler, string Plan, string Context, string Selection,
    string Adapter, string Evidence, string Scope, string Prompt, ImmutableArray<MetamagicGeneration> Lineage)
{
    public bool Equals(MetamagicManifest? other) => other is not null && Version == other.Version
        && Compiler == other.Compiler && Plan == other.Plan && Context == other.Context && Selection == other.Selection
        && Adapter == other.Adapter && Evidence == other.Evidence && Scope == other.Scope && Prompt == other.Prompt
        && Lineage.AsSpan().SequenceEqual(other.Lineage.AsSpan());

    public override int GetHashCode()
    {
        HashCode hash = new();

        hash.Add(HashCode.Combine(Version, Compiler, Plan, Context, Selection, Adapter, Evidence, Scope));

        hash.Add(Prompt);

        foreach (var generation in Lineage.AsSpan()) hash.Add(generation);

        return hash.ToHashCode();
    }

    internal string Encode() => JsonSerializer.Serialize(this, MetamagicJson.Default.MetamagicManifest);

    internal static Result<MetamagicManifest> Decode(string json)
    {
        var parsed = MetamagicJson.Read(json, MetamagicJson.Default.MetamagicManifest);

        if (parsed.IsFailure || parsed.Value.Compile().IsFailure) return MetamagicHarness.Invalid;

        return parsed;
    }

    internal string RevisionDigest(MetamagicDefinition graph)
    {
        MetamagicRevision revision = new(Version, Compiler, Plan, Context, Selection, Adapter, Evidence, Scope, Prompt, graph);

        // Bind the complete instruction and range matcher, including when a routed
        // policy keeps the earlier precise declaration. Historical scopes are unchanged.
        string domain = Scope == "reads" ? "arcanum.metamagic.revision.v2.exact-ranges\0" : "arcanum.metamagic.revision.v2\0";

        if (UsesSequence) domain += "ordered-reads.v3.discovery.v5.terminal-eof.v1\0" + CandidateInstruction + "\0"
            + PagingInstruction + "\0"
            + RequestedInstruction + "\0"
            + SequenceInstruction + "\0" + SequenceHint + "\0"
            + DiscoveryInstruction + "\0" + ReadDiscoveryInstruction + "\0" + CorrectionInstruction + "\0";

        if (RanksDiscovery) domain += "rank-discovery.v2\0" + RankingInstruction + "\0";

        return MetamagicVerifier.Hash(domain + JsonSerializer.Serialize(revision, MetamagicJson.Default.MetamagicRevision));
    }

    internal string PatchDigest() => MetamagicVerifier.Hash("arcanum.metamagic.patch.v2\0" + Encode());

    internal Result<MetamagicHarness> Compile() => MetamagicHarness.Replay(this);

    internal MetamagicManifest? Apply(MetamagicGeneration generation)
    {
        HashSet<string> changed = new(StringComparer.Ordinal);

        var next = this with { Lineage = Lineage.Add(generation) };

        foreach (string operation in generation.Operations)
        {
            if (operation is null or { Length: > 32 } || operation.Split(':') is not [string axis, string value] || !changed.Add(axis)) return null;

            switch (axis, value)
            {
                case ("plan", "retained" or "guarded" or "single" or "chain" or "fixed") when value != Plan:
                    next = next with { Plan = value, Selection = value == "fixed" ? "fixed" : "none" };
                    break;

                case ("context", "full" or "history" or "recent") when value != Context:
                    next = next with { Context = value };
                    break;

                case ("scope", "always" or "knownPair" or "reads") when value != Scope:
                    next = next with { Scope = value };
                    break;

                case ("prompt", "schema" or "hint" or "conditional" or "precise" or "literal" or "recovery" or "paired" or "sequence" or "sequence-fast") when value != Prompt:
                    next = next with { Prompt = value };
                    break;

                default:
                    return null;
            }
        }

        // Only the repeated read interpreter accepts compact, ordered successors.
        if (next.UsesSequence && (next.Scope != "always" || next.Plan != "chain")) return null;

        // The conditional template describes exactly one literal successor. It cannot describe a v2 plan.
        if (next.Scope == "reads" && next.Prompt != "precise" && !next.UsesLiteralPair) return null;

        if (next.UsesLiteralPair && (next.Scope != "reads" || next.Plan is not ("guarded" or "retained"))) return null;

        if (next.Prompt is "conditional" or "precise" && (next.Scope is not ("knownPair" or "reads") || next.Plan is not ("guarded" or "retained"))) return null;

        return next;
    }

    internal bool UsesLiteralPair => Prompt == "literal" || UsesTerminalFallback;

    internal bool UsesTerminalFallback => Prompt is "recovery" or "paired";

    internal bool UsesSequence => Prompt == "sequence" || RanksDiscovery;

    internal bool RanksDiscovery => Prompt == "sequence-fast";

    internal const string RankingInstruction = """
        Choose one optional two-region suggestion for the primary model. Prefer concentrated evidence with less unrelated context. Abstain if the counts alone cannot distinguish the choices. Return only JSON {"id":"a"}, {"id":"b"} or {"id":"abstain"}.
        """;

    internal const string RequestedInstruction =
        "The user requested two ranges in success order. If this matches the task, send one read_file call "
        + "with these exact arguments. The host waits for success before reading the second range.";

    internal const string CandidateInstruction =
        "Candidate read_file arguments from visible search locations. Use only if you need both ranges, in this order, "
        + "and success alone permits the second read. Preserve any requested ranges. Otherwise choose your own action.";

    internal const string PagingInstruction =
        "Candidate read_file arguments for continued paging. If you need both pages in sequence, send one read_file call "
        + "including metamagic as shown. The host reads the second page only after the first page is complete. "
        + "If its contents determine what comes next, read it alone. These ranges are estimates. Preserve requested ranges.";

    internal const string SequenceHint = " Include the remaining known ranges in metamagic.reads when the next read depends only on success.";

    internal const string CorrectionInstruction =
        "The previous invalid read sequence was rejected before execution. Nothing ran. Send a fresh read_file call "
        + "with a new ID, using a valid version 3 sequence of distinct workspace ranges or omitting metamagic.";

    internal const string DiscoveryInstruction = """
        For a source and its test, use read_file ONCE including metamagic with version 3 and reads. This safely implements a requirement that each read must succeed before the next. Use small ranges. If the content determines the next read, omit metamagic.
        """;

    internal const string ReadDiscoveryInstruction = """
        Do you need two more reads? If both are known, use one read_file call with metamagic version 3. The reads array contains the second range. The first read MUST succeed before the host reads the second. Use exact requested ranges. Wait when the next choice depends on unread content.
        """;

    internal const string SequenceInstruction = """
        Always obey the following read_file tool schema. For 2 to 6 distinct known ranges where each follow-up depends only on the previous read succeeding, issue ONE tool call using the metamagic parameter. The host checks that each file read succeeds before it runs the next. Here is a three-range example.
        {"relativePath":"src/a.cs","startLine":1,"endLine":100,"metamagic":{"version":3,"reads":[{"relativePath":"src/a.cs","startLine":101,"endLine":200},{"relativePath":"tests/a.cs","startLine":1,"endLine":40}]}}
        Use exact requested paths and ranges. During exploration, choose your own ranges on paths found by listing or search. Plan related reads together, including a source and its tests. If you need to inspect a result first to determine the next range, omit metamagic. Issue the tool call directly without commentary.
        """;

    internal const string PairedInstruction = """
         For this ordered pair, call read_file ONCE with all four arguments including metamagic. Put the first range at the top level and the second inside metamagic.action.arguments. Use this complete call shape with BOTH paths and ranges replaced from the request
        {"relativePath":"<first path>","startLine":1,"endLine":1,"metamagic":{"version":1,"when":"readRangeCompleted","action":{"tool":"read_file","arguments":{"relativePath":"<second path>","startLine":1,"endLine":1}}}}
        Only defer a known read gated by first-read success. If the contents determine the decision, omit metamagic. Never issue both calls together. On failure follow the user's fallback. With both results answer directly in the exact requested format.
        """;

    internal const string LiteralInstruction = """
         When the second read depends only on the first read succeeding, send ONE read_file call. Include the second range in the first call's metamagic argument. Use the two literal paths and ranges in the user's request. Example metamagic value
        {"version":1,"when":"readRangeCompleted","action":{"tool":"read_file","arguments":{"relativePath":"<second path>","startLine":1,"endLine":1}}}
        The host checks success before reading that range. If the first result determines what to do or which file to open, omit metamagic. If both results arrive, answer directly.
        """;

    internal const string ResponseInstruction = " Follow the user's requested output format exactly. If they request only a value, return the raw value alone, without labels, quotes, Markdown or explanation.";

    internal const string ConditionalInstruction = """
         For two reads where the second depends ONLY on successful completion of the first, include ALL FOUR arguments in your first read_file call. Use this JSON shape with the actual paths and line numbers from the request
        {"relativePath":"FIRST_PATH","startLine":1,"endLine":1,"metamagic":{"version":1,"when":"readRangeCompleted","action":{"tool":"read_file","arguments":{"relativePath":"SECOND_PATH","startLine":1,"endLine":1}}}}
        Replace both paths and both ranges. Send one tool call without narration. The host checks the first result before reading the second. If you receive both results, answer directly. If the target or decision depends on the contents, omit metamagic and wait.
        """;
}

internal sealed partial class MetamagicHarness
{
    internal MetamagicManifest? Manifest { get; }

    private MetamagicHarness(MetamagicHarness graph, MetamagicManifest manifest)
    {
        Definition = graph.Definition;

        Entry = graph.Entry;

        _routes = graph._routes;

        Manifest = manifest;

        Digest = manifest.RevisionDigest(Definition);

        PatchDigest = manifest.PatchDigest();
    }

    // This lexical prefilter can withhold a declaration. It never authorizes a read.
    internal bool AppliesTo(string prompt, bool allowBatch = true)
    {
        if (Manifest is not { Scope: "knownPair" or "reads" }) return true;

        if (Manifest.Scope == "reads") return (allowBatch && !IndependentReads(prompt).IsEmpty) || ConditionalReads(prompt).HasValue;

        if (prompt is not { Length: > 0 and <= 4096 } || !Ascii.IsValid(prompt)) return false;

        ReadOnlySpan<char> text = prompt;

        Span<Range> parts = stackalloc Range[6];

        if (text.Split(parts, '`') != 5) return false;

        var first = text[parts[1]];

        var second = text[parts[3]];

        return first.Length <= 256 && second.Length <= 256
            && !first.Equals(second, StringComparison.OrdinalIgnoreCase)
            && SimplePath().IsMatch(first) && SimplePath().IsMatch(second)
            && (Condition().IsMatch(text[parts[0]]) || Condition().IsMatch(text[parts[2]]) || Condition().IsMatch(text[parts[4]]));
    }

    [GeneratedRegex(@"\A(?:[A-Za-z0-9_-]+/)*[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)+\z")]
    private static partial Regex SimplePath();

    [GeneratedRegex(@"\b[iI][fF]\b")]
    private static partial Regex Condition();

    internal static Result<MetamagicHarness> Replay(MetamagicManifest manifest)
    {
        if (manifest.Version != 2 || manifest.Compiler != "read-v2" || manifest.Adapter != "native-read-v1" || manifest.Evidence != "receipts-v2"
            || manifest.Lineage.IsDefaultOrEmpty || manifest.Lineage.Length > 4) return Invalid;

        var graph = Baseline;

        HashSet<string> visited = [graph.Digest];

        var current = manifest with
        {
            Plan = "", Context = "full", Selection = "none", Scope = "always", Prompt = "schema", Lineage = [],
        };

        foreach (var generation in manifest.Lineage)
        {
            if (generation is null || generation.Parent != graph.Digest
                || generation.Operations.IsDefaultOrEmpty || generation.Operations.Length > 4)
                return Invalid;

            var next = current.Apply(generation);

            if (next is null || next.Plan.Length == 0) return Invalid;

            var compiled = graph.Revise(next);

            if (compiled.IsFailure || !visited.Add(compiled.Value.Digest)) return Invalid;

            graph = compiled.Value;

            current = next;
        }

        return current == manifest ? graph : Invalid;
    }

    // Each operation can change one axis only. Guard insertion and removal are atomic
    // with the matching model strategy, and every resulting graph goes through the
    // ordinary port, dependency and reachability checks.
    private Result<MetamagicHarness> Revise(MetamagicManifest next)
    {
        var model = Next(Entry, MetamagicOutcome.Prepared);

        var author = next.Plan switch
        {
            "single" => WizardWithReadPlanV2,
            "chain" => WizardWithReadChainV2,
            "fixed" => WizardWithFixedReadOrderV2,
            _ => WizardWithReadProposalV1,
        };

        var context = next.Context switch
        {
            "history" => RelevantHistoryV2,
            "recent" => RecentHistoryV2,
            _ => ContextV1,
        };

        List<MetamagicEdit> edits = [];

        if (model.Strategy != author) edits.Add(new(model, model with { Strategy = author }, null, null));

        if (Entry.Strategy != context) edits.Add(new(Entry, Entry with { Strategy = context }, null, null));

        bool guarded = Manifest is { Plan: not "retained" };

        if (!guarded && next.Plan != "retained") edits.AddRange(FlowEdits.Skip(1));
        else if (guarded && next.Plan == "retained")
        {
            foreach (var edit in FlowEdits.Skip(1).Reverse())
                edits.Add(new(edit.AfterNode, edit.BeforeNode, edit.AfterEdge, edit.BeforeEdge));
        }

        if (edits.Count == 0) return new MetamagicHarness(this, next);

        var result = ApplyGraph(new(1, Digest, [.. edits]));

        return result.IsFailure ? Invalid : new MetamagicHarness(result.Value, next);
    }
}
