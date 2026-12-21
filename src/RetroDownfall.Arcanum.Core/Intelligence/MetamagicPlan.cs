using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace RetroDownfall.Arcanum.Core.Intelligence;

internal enum MetamagicReadOutcome
{
    Failed,
    Completed,
    Empty,
}

internal sealed record MetamagicLiteral(string RelativePath, int StartLine, int EndLine)
{
    internal int Lines => EndLine - StartLine + 1;
}

/// <summary>Advisory ranges from native search hits or confirmed pages. They carry no authority.</summary>
internal sealed record MetamagicReadPair(MetamagicLiteral First, MetamagicLiteral Second)
{
    private const int PageLines = 128;

    private const int RegionGap = 80;

    private const int LeadingLines = 16;

    internal int Hits { get; init; }

    internal int Lines => First.Lines + Second.Lines;

    // A reader may repeat the preceding boundary line. Use only the new lines
    // as the page size and never include an already delivered line in the pair.
    internal static MetamagicReadPair? ContinuePaging(MetamagicLiteral previous, MetamagicLiteral current)
    {
        if (previous.RelativePath != current.RelativePath || current.RelativePath.Length > 256
            || !MetamagicPlan.ValidLiteral(previous) || !MetamagicPlan.ValidLiteral(current)
            || previous.StartLine == previous.EndLine || current.StartLine - previous.EndLine is < 0 or > 1)
            return null;

        int step = current.EndLine - previous.EndLine;

        if (step is < 2 or > PageLines || current.EndLine + step + 1 > MetamagicPlan.MaxStartLine) return null;

        int middle = current.EndLine + step;

        return new(new(current.RelativePath, current.EndLine + 1, middle),
            new(current.RelativePath, middle + 1, middle + step));
    }

    internal static MetamagicReadPair? Named(MetamagicReadPair[] pairs, string prompt)
    {
        if (pairs is not [var first, var second] || prompt.Length > 65536) return null;

        static bool Part(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or '/' or '\\' or '.';

        bool Mentions(string path)
        {
            ReadOnlySpan<char> text = prompt;

            while (text.IndexOf(path, StringComparison.Ordinal) is int index && index >= 0)
            {
                int end = index + path.Length;

                if ((index == 0 || !Part(text[index - 1])) && (end == text.Length || !Part(text[end])
                    || (text[end] == '.' && (end + 1 == text.Length || char.IsWhiteSpace(text[end + 1]))))) return true;

                text = text[end..];
            }

            return false;
        }

        bool Found(MetamagicReadPair pair) => Mentions(pair.First.RelativePath) || Mentions(pair.Second.RelativePath);

        return (Found(first), Found(second)) switch
        {
            (true, false) => first,
            (false, true) => second,
            _ => null,
        };
    }

    internal static MetamagicReadPair[] Discover(WorkspaceSearchToolResultEnvelope? page)
    {
        if (page is not { Status: "ok", Truncated: false, Matches.Length: >= 2 and <= 256 }) return [];

        List<MetamagicLiteral> regions = [];

        foreach (var match in page.Matches)
        {
            if (match is null || match.Path is not { Length: <= 256 } || match.Line is < 1 or > MetamagicPlan.MaxStartLine
                || !MetamagicPlan.ValidLiteral(new(match.Path, match.Line, match.Line))) return [];
        }

        // Never include a preview or infer a line past the last observed hit.
        foreach (var file in page.Matches.GroupBy(hit => hit.Path, StringComparer.Ordinal))
        {
            int[] lines = [.. file.Select(hit => hit.Line).Distinct().Order()];

            if (CoverBothRegions(file.Key, lines) is { } complete)
            {
                regions.Add(complete.First);

                regions.Add(complete.Second);

                continue;
            }

            foreach (int line in lines)
            {
                var last = regions.LastOrDefault();

                if (last is not null && last.RelativePath == file.Key && line - last.EndLine <= RegionGap
                    && line - last.StartLine < PageLines)
                    regions[^1] = last with { EndLine = line };
                else
                {
                    int floor = last?.RelativePath == file.Key ? last.EndLine + 1 : 1;

                    regions.Add(new(file.Key, Math.Max(floor, line - LeadingLines), line));
                }
            }
        }

        List<MetamagicReadPair> pairs = [];

        for (int i = 0; i < regions.Count && pairs.Count < 2; i++)
        {
            var first = regions[i];

            if (i + 1 < regions.Count && first.RelativePath == regions[i + 1].RelativePath)
                pairs.Add(new(first, regions[++i]));
            else if (regions.Find(candidate => first.Lines + candidate.Lines <= 2 * PageLines
                && IsTestOf(first.RelativePath, candidate.RelativePath)) is { } test)
                pairs.Add(new(first, test));
        }

        int CountHits(MetamagicLiteral range) => page.Matches
            .Where(hit => hit.Path == range.RelativePath && hit.Line >= range.StartLine && hit.Line <= range.EndLine)
            .Select(hit => hit.Line).Distinct().Count();

        return [.. pairs.OrderBy(pair => pair.First.RelativePath, StringComparer.Ordinal)
            .Select(pair => pair with { Hits = CountHits(pair.First) + CountHits(pair.Second) })];
    }

    // Share the two-page allowance across two separated clusters. A fixed split
    // can otherwise leave the last hit stranded on a third, unpaired page.
    private static MetamagicReadPair? CoverBothRegions(string path, ReadOnlySpan<int> lines)
    {
        int split = 0;

        for (int i = 1; i < lines.Length; i++)
        {
            if (lines[i] - lines[i - 1] <= RegionGap) continue;

            if (split != 0) return null;

            split = i;
        }

        if (split == 0) return null;

        MetamagicLiteral earlier = new(path, Math.Max(1, lines[0] - LeadingLines), lines[split - 1]);

        MetamagicLiteral later = new(path, lines[split] - LeadingLines, lines[^1]);

        // Lead with the region containing more distinct matches. Preserve file order on a tie.
        MetamagicReadPair pair = split < lines.Length - split ? new(later, earlier) : new(earlier, later);

        return pair.Lines <= 2 * PageLines ? pair : null;
    }

    private static bool IsTestOf(string source, string other)
    {
        string name = Path.GetFileNameWithoutExtension(source);

        string test = Path.GetFileNameWithoutExtension(other);

        return name.Length > 0 && Path.GetExtension(source) == Path.GetExtension(other)
            && (test == name + "Tests" || test == "test_" + name || test == name + "_test");
    }
}

internal sealed record MetamagicPlanNode(string Id, MetamagicLiteral Read);

internal sealed record MetamagicPlanEvaluation(ImmutableArray<string> Eligible, bool Retired, bool Fallback);

/// <summary>An immutable, attempt-local proposal. The host owns binding, execution, and receipts.</summary>
internal sealed class MetamagicPlan
{
    internal const string RootId = "root";

    internal const int MaxNodes = 8;

    internal const int MaxEdges = 12;

    internal const int MaxDepth = 6;

    internal const int MaxControlBytes = 16_384;

    internal const int MaxStartLine = 1_000_000;

    internal const int MaxReadLines = 2_000;

    private const string CompletedGuard = "readRangeCompleted";

    private const string EmptyGuard = "readRangeEmpty";

    private static readonly MetamagicPlanEvaluation Fallback = new([], Retired: true, Fallback: true);

    private static readonly MetamagicPlanEvaluation Finished = new([], Retired: true, Fallback: false);

    private sealed record Requirement(string Id, MetamagicReadOutcome Outcome);

    private sealed record Step(MetamagicPlanNode Node, ImmutableArray<Requirement> Requires);

    private sealed record Constraints(int Depth, Dictionary<string, MetamagicReadOutcome> Outcomes);

    private readonly ImmutableArray<Step> _steps;

    internal ImmutableArray<MetamagicPlanNode> Nodes { get; }

    internal string Fingerprint { get; }

    internal bool Independent { get; }

    private MetamagicPlan(ImmutableArray<Step> steps, bool independent)
    {
        _steps = steps;

        Nodes = [.. steps.Select(step => step.Node)];

        Independent = independent;

        Fingerprint = FingerprintFor(steps, independent);
    }

    internal static MetamagicPlan? Compile(JsonElement control, MetamagicLiteral root, bool allowIndependent = false,
        bool sequence = false)
    {
        if (control.ValueKind != JsonValueKind.Object || JsonMarshal.GetRawUtf8Value(control).Length > MaxControlBytes
            || !ValidLiteral(root)) return null;

        if (sequence) return allowIndependent ? null : CompileSequence(control, root);

        bool independent = allowIndependent && HasFields(control, "version", "nodes", "order")
            && ReadString(control.GetProperty("order")) == "independent";

        if ((!independent && !HasFields(control, "version", "nodes"))
            || ReadInteger(control.GetProperty("version")) != 2) return null;

        JsonElement nodes = control.GetProperty("nodes");

        if (nodes.ValueKind != JsonValueKind.Array || nodes.GetArrayLength() is < 1 or >= MaxNodes) return null;

        SortedDictionary<string, Step> pending = new(StringComparer.Ordinal);

        int edges = 0;

        foreach (JsonElement item in nodes.EnumerateArray())
        {
            Step? step = ReadStep(item);

            if (step is null || step.Node.Id == RootId || !pending.TryAdd(step.Node.Id, step)) return null;

            edges += step.Requires.Length;

            if (edges > MaxEdges) return null;
        }

        return Create(pending, root, independent);
    }

    // The actor fixes every literal before execution. Only node IDs and the single
    // success edge per step are generated here. The normalized graph owns execution.
    private static MetamagicPlan? CompileSequence(JsonElement control, MetamagicLiteral root)
    {
        if (!HasFields(control, "version", "reads") || ReadInteger(control.GetProperty("version")) != 3) return null;

        var reads = control.GetProperty("reads");

        if (reads.ValueKind != JsonValueKind.Array || reads.GetArrayLength() is < 1 or >= MaxDepth) return null;

        SortedDictionary<string, Step> pending = new(StringComparer.Ordinal);

        HashSet<MetamagicLiteral> seen = [root];

        string predecessor = RootId;

        foreach (var item in reads.EnumerateArray())
        {
            if (ReadLiteral(item) is not { } read || !seen.Add(read)) return null;

            string id = "read" + (pending.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);

            pending.Add(id, new(new(id, read), [new(predecessor, MetamagicReadOutcome.Completed)]));

            predecessor = id;
        }

        return Create(pending, root, independent: false);
    }

    private static MetamagicPlan? Create(SortedDictionary<string, Step> pending, MetamagicLiteral root, bool independent)
    {
        var steps = OrderAndCheck(pending, root);

        if (steps.IsDefault || (independent && !IndependentPair(steps))) return null;

        return new MetamagicPlan(steps, independent);
    }

    // The author may explicitly require both leaf reads in either order. Path spelling
    // is only a prefilter. The host must still prove distinct, current native inputs.
    private static bool IndependentPair(ImmutableArray<Step> steps) =>
        steps.Length == 3
        && steps[1].Requires is [{ Id: RootId, Outcome: MetamagicReadOutcome.Completed }]
        && steps[2].Requires is [{ Id: RootId, Outcome: MetamagicReadOutcome.Completed }]
        && steps.Select(step => step.Node.Read.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3;

    internal MetamagicPlanEvaluation EvaluateSelection(IReadOnlyDictionary<string, MetamagicReadOutcome> receipts)
    {
        if (!Independent) return Evaluate(receipts);

        // Only the proven three-node shape reaches this path. Neither operation can
        // enable the other. Every accepted receipt must identify a completed read.
        HashSet<string> settled = new(StringComparer.Ordinal);

        foreach (var (id, outcome) in receipts)
        {
            if (outcome != MetamagicReadOutcome.Completed || !settled.Add(id)
                || !Nodes.Any(node => node.Id == id)) return Fallback;
        }

        if (!settled.Contains(RootId)) return Fallback;

        if (settled.Count == Nodes.Length) return Finished;

        return new([.. Nodes.Where(node => !settled.Contains(node.Id)).Select(node => node.Id)], Retired: false, Fallback: false);
    }

    private static ImmutableArray<Step> OrderAndCheck(SortedDictionary<string, Step> pending, MetamagicLiteral root)
    {
        var steps = ImmutableArray.CreateBuilder<Step>(pending.Count + 1);

        steps.Add(new(new(RootId, root), []));

        Dictionary<string, Constraints> ordered = new(StringComparer.Ordinal)
        {
            [RootId] = new(1, new(StringComparer.Ordinal)),
        };

        while (pending.Count > 0)
        {
            // By construction every admitted non-root step reaches the implicit root.
            // Running out of candidates proves a cycle or an unknown predecessor.
            Step? next = pending.Values.FirstOrDefault(step => step.Requires.All(edge => ordered.ContainsKey(edge.Id)));

            if (next is null || FindConstraints(next, ordered) is not { } constraints) return default;

            steps.Add(next);

            ordered.Add(next.Node.Id, constraints);

            pending.Remove(next.Node.Id);
        }

        return steps.MoveToImmutable();
    }

    private static Constraints? FindConstraints(Step step, Dictionary<string, Constraints> ancestors)
    {
        Dictionary<string, MetamagicReadOutcome> outcomes = new(StringComparer.Ordinal);

        int depth = 1;

        foreach (Requirement edge in step.Requires)
        {
            Constraints ancestor = ancestors[edge.Id];

            depth = Math.Max(depth, ancestor.Depth + 1);

            if (depth > MaxDepth || !Require(edge.Id, edge.Outcome)
                || ancestor.Outcomes.Any(outcome => !Require(outcome.Key, outcome.Value)))
            {
                return null;
            }
        }

        return new(depth, outcomes);

        bool Require(string id, MetamagicReadOutcome outcome) => outcomes.TryAdd(id, outcome) || outcomes[id] == outcome;
    }

    internal MetamagicPlanEvaluation Evaluate(IReadOnlyDictionary<string, MetamagicReadOutcome> receipts)
    {
        if (receipts.Count < 1 || receipts.Count > Nodes.Length) return Fallback;

        // Replay from the implicit provider call. A receipt cannot consume a decision
        // that previously had no unique authorization, regardless of receipt order.
        Dictionary<string, MetamagicReadOutcome> remaining = new(StringComparer.Ordinal);

        foreach (var (id, outcome) in receipts)
        {
            if (outcome is not (MetamagicReadOutcome.Completed or MetamagicReadOutcome.Empty) || !remaining.TryAdd(id, outcome))
                return Fallback;
        }

        if (!remaining.Remove(RootId, out MetamagicReadOutcome root)) return Fallback;

        Dictionary<string, MetamagicReadOutcome> settled = new(StringComparer.Ordinal) { [RootId] = root };

        string last = RootId;

        while (true)
        {
            Step? next = null;

            foreach (Step step in _steps)
            {
                if (settled.ContainsKey(step.Node.Id) || !step.Requires.All(edge =>
                    settled.TryGetValue(edge.Id, out MetamagicReadOutcome outcome) && outcome == edge.Outcome))
                {
                    continue;
                }

                if (next is not null) return Fallback;

                next = step;
            }

            if (next is null)
            {
                // Finishing the selected branch at its leaf is ordinary exhaustion.
                // A settled step with authored successors that did not match is a guard miss.
                return remaining.Count != 0 || _steps.Any(step => step.Requires.Any(edge => edge.Id == last))
                    ? Fallback : Finished;
            }

            if (!remaining.Remove(next.Node.Id, out MetamagicReadOutcome evidence))
            {
                return remaining.Count == 0
                    ? new([next.Node.Id], Retired: false, Fallback: false) : Fallback;
            }

            last = next.Node.Id;

            settled.Add(last, evidence);
        }
    }

    private static Step? ReadStep(JsonElement item)
    {
        if (!HasFields(item, "id", "requires", "action") || ReadString(item.GetProperty("id")) is not { } id
            || !MetamagicHarness.ValidId(id)) return null;

        var requires = ReadRequirements(item.GetProperty("requires"));

        JsonElement action = item.GetProperty("action");

        if (requires.IsDefault || !HasFields(action, "tool", "arguments")
            || ReadString(action.GetProperty("tool")) != "read_file") return null;

        return ReadLiteral(action.GetProperty("arguments")) is { } literal ? new(new(id, literal), requires) : null;
    }

    private static MetamagicLiteral? ReadLiteral(JsonElement args)
    {
        if (!HasFields(args, "relativePath", "startLine", "endLine")
            || ReadString(args.GetProperty("relativePath")) is not { } path
            || ReadInteger(args.GetProperty("startLine")) is not { } start
            || ReadInteger(args.GetProperty("endLine")) is not { } end) return null;

        MetamagicLiteral literal = new(path, start, end);

        return ValidLiteral(literal) ? literal : null;
    }

    private static ImmutableArray<Requirement> ReadRequirements(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() is < 1 or >= MaxNodes) return default;

        var requires = ImmutableArray.CreateBuilder<Requirement>(item.GetArrayLength());

        HashSet<string> predecessors = new(StringComparer.Ordinal);

        foreach (JsonElement edge in item.EnumerateArray())
        {
            if (!HasFields(edge, "id", "when") || ReadString(edge.GetProperty("id")) is not { } id
                || !MetamagicHarness.ValidId(id) || !predecessors.Add(id)) return default;

            MetamagicReadOutcome outcome = ReadString(edge.GetProperty("when")) switch
            {
                CompletedGuard => MetamagicReadOutcome.Completed,
                EmptyGuard => MetamagicReadOutcome.Empty,
                _ => MetamagicReadOutcome.Failed,
            };

            if (outcome == MetamagicReadOutcome.Failed) return default;

            requires.Add(new(id, outcome));
        }

        requires.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Id, right.Id));

        return requires.MoveToImmutable();
    }

    private static bool HasFields(JsonElement item, params ReadOnlySpan<string> fields)
    {
        if (item.ValueKind != JsonValueKind.Object || item.GetPropertyCount() != fields.Length) return false;

        try
        {
            foreach (string field in fields)
            {
                if (!item.TryGetProperty(field, out _)) return false;
            }

            return true;
        }
        catch (InvalidOperationException)
        {
            // A property lookup can encounter an ill-formed name in an otherwise parsed document.
            return false;
        }
    }

    private static string? ReadString(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;

        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            // JsonDocument defers decoding ill-formed string escapes, such as an unpaired surrogate.
            return null;
        }
    }

    private static int? ReadInteger(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : null;

    internal static bool ValidLiteral(MetamagicLiteral read) =>
        read.StartLine is >= 1 and <= MaxStartLine && read.EndLine >= read.StartLine
        && read.EndLine - read.StartLine < MaxReadLines && ValidRelativePath(read.RelativePath);

    private static bool ValidRelativePath(string path)
    {
        if (path is not { Length: > 0 and <= MaxControlBytes }
            || !path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '-' or '_')) return false;

        ReadOnlySpan<char> chars = path;

        foreach (Range range in chars.Split('/'))
        {
            ReadOnlySpan<char> segment = chars[range];

            if (segment.IsEmpty || segment[^1] == '.') return false;
        }

        return true;
    }

    private static string FingerprintFor(ImmutableArray<Step> steps, bool independent)
    {
        ArrayBufferWriter<byte> buffer = new();

        using Utf8JsonWriter json = new(buffer);

        json.WriteStartArray();

        json.WriteStringValue(independent ? "arcanum.metamagic.plan.v2.independent" : "arcanum.metamagic.plan.v2");

        foreach (Step step in steps)
        {
            json.WriteStartArray();

            json.WriteStringValue(step.Node.Id);

            json.WriteStringValue(step.Node.Read.RelativePath);

            json.WriteNumberValue(step.Node.Read.StartLine);

            json.WriteNumberValue(step.Node.Read.EndLine);

            json.WriteStartArray();

            foreach (Requirement edge in step.Requires)
            {
                json.WriteStartArray();

                json.WriteStringValue(edge.Id);

                json.WriteStringValue(edge.Outcome == MetamagicReadOutcome.Completed ? CompletedGuard : EmptyGuard);

                json.WriteEndArray();
            }

            json.WriteEndArray();

            json.WriteEndArray();
        }

        json.WriteEndArray();

        json.Flush();

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }
}
