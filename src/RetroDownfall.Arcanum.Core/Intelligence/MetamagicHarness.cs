using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Serialization;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicStrategy;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicOutcome;

namespace RetroDownfall.Arcanum.Core.Intelligence;

// Each strategy fixes its prompt, input contract and permitted outgoing ports. A semantic change
// requires a new strategy version even if the topology stays the same.
[JsonConverter(typeof(StringOnlyJsonStringEnumConverter<MetamagicStrategy>))]
internal enum MetamagicStrategy
{
    ContextV1,
    CompactWorkspaceV1,
    WizardV1,
    WizardWithReadProposalV1,
    NativeBatchV1,
    RecoveryV1,
    ConfirmedRangeV1,
    LiteralReadV1,
    FallbackV1,
    CompleteV1,
    WizardWithBuildProposalV1,
    ConfirmedBuildV1,
    LiteralTestV1,
    WizardWithReadPlanV2,
    WizardWithReadChainV2,
    WizardWithBuildVerificationV2,
    RelevantHistoryV2,
    RecentHistoryV2,
    WizardWithReadAbstentionV2,
    WizardWithFixedReadOrderV2,
    WizardWithFastReadOrderV2,
}

internal enum MetamagicSelectionPolicy
{
    None,
    Abstain,
    Fixed,
    Fast,
}

[JsonConverter(typeof(StringOnlyJsonStringEnumConverter<MetamagicOutcome>))]
internal enum MetamagicOutcome
{
    Prepared,
    Answer,
    Calls,
    Settled,
    Continue,
    Eligible,
    Abstain,
}

internal sealed record MetamagicNode(string Id, MetamagicStrategy Strategy);

internal sealed record MetamagicEdge(string Id, string From, MetamagicOutcome Outcome, string To);

internal sealed record MetamagicDefinition(
    int Version, string Entry, ImmutableArray<MetamagicNode> Nodes, ImmutableArray<MetamagicEdge> Edges);

// Exactly one pair is populated. Null before means add, null after means delete.
// Replacements compare the entire expected record and preserve its local identity.
internal sealed record MetamagicEdit(
    MetamagicNode? BeforeNode, MetamagicNode? AfterNode, MetamagicEdge? BeforeEdge, MetamagicEdge? AfterEdge)
{
    internal bool Valid => ((BeforeNode ?? AfterNode) is null) != ((BeforeEdge ?? AfterEdge) is null)
        && ValidNode(BeforeNode) && ValidNode(AfterNode) && ValidEdge(BeforeEdge) && ValidEdge(AfterEdge);

    private static bool ValidNode(MetamagicNode? node) => node is null
        || (MetamagicHarness.ValidId(node.Id) && Enum.IsDefined(node.Strategy));

    private static bool ValidEdge(MetamagicEdge? edge) => edge is null
        || (MetamagicHarness.ValidId(edge.Id) && MetamagicHarness.ValidId(edge.From)
            && MetamagicHarness.ValidId(edge.To) && Enum.IsDefined(edge.Outcome));

    internal bool Apply(Dictionary<string, MetamagicNode> nodes, Dictionary<string, MetamagicEdge> edges)
    {
        if (BeforeNode is not null || AfterNode is not null)
        {
            return BeforeEdge is null && AfterEdge is null
                && Replace(nodes, BeforeNode, AfterNode, BeforeNode?.Id, AfterNode?.Id);
        }

        return Replace(edges, BeforeEdge, AfterEdge, BeforeEdge?.Id, AfterEdge?.Id);
    }

    private static bool Replace<T>(Dictionary<string, T> items, T? before, T? after, string? oldId, string? newId)
        where T : class
    {
        if (before is null)
        {
            return after is not null && MetamagicHarness.ValidId(newId) && items.TryAdd(newId!, after);
        }

        if (oldId is null || !items.TryGetValue(oldId, out T? current) || !current.Equals(before)) return false;

        if (after is null) return items.Remove(oldId);

        if (newId != oldId) return false;

        items[oldId] = after;

        return true;
    }
}

internal sealed record MetamagicPatch(int Version, string ParentDigest, ImmutableArray<MetamagicEdit> Operations)
{
    internal string Encode() => JsonSerializer.Serialize(this, MetamagicJson.Default.MetamagicPatch);

    internal static Result<MetamagicPatch> Decode(string json)
    {
        var parsed = MetamagicJson.Read(json, MetamagicJson.Default.MetamagicPatch);

        if (parsed.IsFailure) return parsed.Error;

        return parsed.Value.Valid ? parsed : MetamagicHarness.Invalid;
    }

    internal bool Valid => Version == 1 && ParentDigest is { Length: 64 }
        && ParentDigest.All(char.IsAsciiHexDigitLower)
        && !Operations.IsDefaultOrEmpty && Operations.Length <= 64
        && Operations.All(edit => edit is { Valid: true });
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(MetamagicAttestation))]
[JsonSerializable(typeof(MetamagicPublication))]
[JsonSerializable(typeof(MetamagicEnvelope))]
[JsonSerializable(typeof(MetamagicReceipt))]
[JsonSerializable(typeof(MetamagicDefinition))]
[JsonSerializable(typeof(MetamagicPatch))]
[JsonSerializable(typeof(MetamagicManifest))]
[JsonSerializable(typeof(MetamagicRevision))]
internal sealed partial class MetamagicJson : JsonSerializerContext
{
    internal static Result<T> Read<T>(string json, JsonTypeInfo<T> type) where T : class
    {
        if (json is null || json.Length > 65536 || Encoding.UTF8.GetByteCount(json) > 65536)
            return MetamagicHarness.Invalid;

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 8,
            });

            T? value = document.RootElement.Deserialize(type);

            // String enum converters accept case and whitespace aliases. Require the exact
            // vocabulary while allowing object properties in any order.
            if (value is not null && JsonElement.DeepEquals(document.RootElement, JsonSerializer.SerializeToElement(value, type)))
                return value;
        }
        catch (JsonException)
        {
            return MetamagicHarness.Invalid;
        }

        return MetamagicHarness.Invalid;
    }
}

internal sealed partial class MetamagicHarness
{
    internal static readonly Error Invalid = new(ErrorCodes.Validation.InvalidBody, "Invalid Metamagic revision or edit.");

    internal MetamagicDefinition Definition { get; }

    internal string Digest { get; }

    internal string? PatchDigest { get; }

    private readonly Dictionary<(string, MetamagicOutcome), MetamagicNode> _routes;

    internal MetamagicNode Entry { get; }

    private MetamagicStrategy Author => Next(Entry, Prepared).Strategy;

    internal MetamagicSelectionPolicy Selection => Author switch
    {
        WizardWithReadAbstentionV2 => MetamagicSelectionPolicy.Abstain,
        WizardWithFixedReadOrderV2 => MetamagicSelectionPolicy.Fixed,
        WizardWithFastReadOrderV2 => MetamagicSelectionPolicy.Fast,
        _ => MetamagicSelectionPolicy.None,
    };

    internal bool UsesReadPlans => IsReadPlan(Author);

    internal bool VerifiesBuild => Author == WizardWithBuildVerificationV2;

    internal bool RepeatsReads => UsesReadPlans && Author != WizardWithReadPlanV2;

    internal MetamagicNode Next(MetamagicNode source, MetamagicOutcome outcome) => _routes[(source.Id, outcome)];

    private MetamagicHarness(MetamagicDefinition definition, MetamagicNode entry,
        Dictionary<(string, MetamagicOutcome), MetamagicNode> routes, string? patchDigest)
    {
        Definition = definition;

        Entry = entry;

        _routes = routes;

        Digest = Hash("revision", Encode());

        PatchDigest = patchDigest;
    }

    private static string Hash(string domain, string json) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"arcanum.metamagic.{domain}.v1\0{json}")));

    internal string Encode() => JsonSerializer.Serialize(Definition, MetamagicJson.Default.MetamagicDefinition);

    internal static Result<MetamagicHarness> Decode(string json)
    {
        var parsed = MetamagicJson.Read(json, MetamagicJson.Default.MetamagicDefinition);

        return parsed.IsFailure ? parsed.Error : Compile(parsed.Value);
    }

    internal Result<MetamagicHarness> Apply(MetamagicPatch patch) =>
        Manifest is null ? ApplyGraph(patch) : Invalid;

    private Result<MetamagicHarness> ApplyGraph(MetamagicPatch patch)
    {
        if (!patch.Valid || patch.ParentDigest != Digest) return Invalid;

        var nodes = Definition.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);

        var edges = Definition.Edges.ToDictionary(edge => edge.Id, StringComparer.Ordinal);

        foreach (var edit in patch.Operations)
        {
            if (!edit.Apply(nodes, edges)) return Invalid;
        }

        return Compile(Definition with { Nodes = [.. nodes.Values], Edges = [.. edges.Values] }, Hash("patch", patch.Encode()));
    }

    internal static bool ValidId(string? id) => id is { Length: > 0 and <= 48 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static Result<MetamagicHarness> Compile(MetamagicDefinition definition) => Compile(definition, null);

    private static Result<MetamagicHarness> Compile(MetamagicDefinition definition, string? patchDigest)
    {
        if (definition.Version != 1 || !ValidId(definition.Entry)
            || definition.Nodes.IsDefaultOrEmpty || definition.Nodes.Length > 32
            || definition.Edges.IsDefaultOrEmpty || definition.Edges.Length > 64) return Invalid;

        Dictionary<string, MetamagicNode> nodes = new(StringComparer.Ordinal);

        foreach (var node in definition.Nodes)
        {
            if (node is null || !ValidId(node.Id) || !Enum.IsDefined(node.Strategy) || !nodes.TryAdd(node.Id, node))
                return Invalid;
        }

        if (!nodes.TryGetValue(definition.Entry, out var entry) || entry.Strategy is not (ContextV1 or CompactWorkspaceV1 or RelevantHistoryV2 or RecentHistoryV2))
            return Invalid;

        Dictionary<(string, MetamagicOutcome), MetamagicNode> routes = [];

        HashSet<string> edgeIds = new(StringComparer.Ordinal);

        foreach (var edge in definition.Edges)
        {
            if (edge is null || !ValidId(edge.Id) || !edgeIds.Add(edge.Id) || nodes.ContainsKey(edge.Id)
                || edge.From is null || !nodes.TryGetValue(edge.From, out var source)
                || edge.To is null || !nodes.TryGetValue(edge.To, out var target)
                || !Compatible(source.Strategy, edge.Outcome, target.Strategy)
                || !routes.TryAdd((edge.From, edge.Outcome), target)) return Invalid;
        }

        // Compatible ports impose a strict rank, so even a second incoming edge cannot
        // introduce a cycle or bypass settlement. Each port must be connected exactly once.
        HashSet<string> reachable = [];

        void Visit(MetamagicNode node)
        {
            if (!reachable.Add(node.Id)) return;

            foreach (var edge in definition.Edges)
            {
                if (edge.From == node.Id) Visit(nodes[edge.To]);
            }
        }

        Visit(entry);

        if (nodes.Count != reachable.Count || routes.Count != nodes.Values.Sum(node => PortCount(node.Strategy)))
            return Invalid;

        var author = routes[(entry.Id, Prepared)].Strategy;

        bool readGuard = nodes.Values.Any(node => node.Strategy == ConfirmedRangeV1);

        if (author != WizardWithReadProposalV1 && readGuard != IsReadPlan(author)) return Invalid;

        bool buildGuard = nodes.Values.Any(node => node.Strategy == ConfirmedBuildV1);

        if (buildGuard != (author is WizardWithBuildProposalV1 or WizardWithBuildVerificationV2)) return Invalid;

        var canonical = definition with
        {
            Nodes = [.. definition.Nodes.OrderBy(node => node.Id, StringComparer.Ordinal)],
            Edges = [.. definition.Edges.OrderBy(edge => edge.Id, StringComparer.Ordinal)],
        };

        return new MetamagicHarness(canonical, entry, routes, patchDigest);
    }

    private static bool IsReadPlan(MetamagicStrategy strategy) => strategy is WizardWithReadPlanV2
        or WizardWithReadChainV2 or WizardWithReadAbstentionV2 or WizardWithFixedReadOrderV2 or WizardWithFastReadOrderV2;

    private static bool IsAuthor(MetamagicStrategy strategy) => IsReadPlan(strategy)
        || strategy is WizardV1 or WizardWithReadProposalV1 or WizardWithBuildProposalV1 or WizardWithBuildVerificationV2;

    private static int PortCount(MetamagicStrategy strategy) => strategy switch
    {
        ConfirmedRangeV1 or ConfirmedBuildV1 => 2,
        CompleteV1 or FallbackV1 or LiteralReadV1 or LiteralTestV1 => 0,
        _ => IsAuthor(strategy) ? 2 : 1,
    };

    private static bool Compatible(MetamagicStrategy source, MetamagicOutcome output, MetamagicStrategy target) =>
        (source, output, target) switch
        {
            (ContextV1 or CompactWorkspaceV1 or RelevantHistoryV2 or RecentHistoryV2, Prepared, _) => IsAuthor(target),
            (_, Answer, CompleteV1) or (_, Calls, NativeBatchV1) => IsAuthor(source),
            (NativeBatchV1, Settled, RecoveryV1) => true,
            (RecoveryV1, Continue, FallbackV1 or ConfirmedRangeV1 or ConfirmedBuildV1) => true,
            (ConfirmedRangeV1, Eligible, LiteralReadV1) => true,
            (ConfirmedBuildV1, Eligible, LiteralTestV1) => true,
            (ConfirmedRangeV1 or ConfirmedBuildV1, Abstain, FallbackV1) => true,
            _ => false,
        };

    private static readonly MetamagicNode OrdinaryModel = new("model", WizardV1);

    private static readonly MetamagicEdge ReturnToModel = new("resume", "recovery", Continue, "fallback");

    internal static MetamagicHarness Baseline { get; } = Compile(new MetamagicDefinition(1, "context",
        [
            new("context", ContextV1),
            OrdinaryModel,
            new("tools", NativeBatchV1),
            new("recovery", RecoveryV1),
            new("fallback", FallbackV1),
            new("complete", CompleteV1),
        ],
        [
            new("send", "context", Prepared, "model"),
            new("use", "model", Calls, "tools"),
            new("finish", "model", Answer, "complete"),
            new("observe", "tools", Settled, "recovery"),
            ReturnToModel,
        ])).Value;

    internal static MetamagicEdit ContextEdit { get; } =
        new(Baseline.Entry, new("context", CompactWorkspaceV1), null, null);

    private static readonly MetamagicEdit ProposalEdit =
        new(OrdinaryModel, new("model", WizardWithReadProposalV1), null, null);

    internal static ImmutableArray<MetamagicEdit> FlowEdits { get; } =
    [
        ProposalEdit,
        new(null, new("guard", ConfirmedRangeV1), null, null),
        new(null, new("callback", LiteralReadV1), null, null),
        new(null, null, ReturnToModel, ReturnToModel with { To = "guard" }),
        new(null, null, null, new("reuse", "guard", Eligible, "callback")),
        new(null, null, null, new("miss", "guard", Abstain, "fallback")),
    ];

    internal static MetamagicHarness Context { get; } = FromBaseline([ContextEdit]);

    internal static MetamagicHarness Retained { get; } = FromBaseline([ProposalEdit]);

    internal static MetamagicHarness Guarded { get; } = FromBaseline(FlowEdits);

    internal static MetamagicHarness ReadChain { get; } = ReadProgram(WizardWithReadChainV2);

    internal static MetamagicHarness ReadPlan { get; } = ReadProgram(WizardWithReadPlanV2);

    internal static MetamagicHarness SelectionAbstain { get; } = ReadProgram(WizardWithReadAbstentionV2);

    internal static MetamagicHarness SelectionFixed { get; } = ReadProgram(WizardWithFixedReadOrderV2);

    internal static MetamagicHarness SelectionFast { get; } = ReadProgram(WizardWithFastReadOrderV2);

    private static MetamagicHarness ReadProgram(MetamagicStrategy author) => FromBaseline(
        FlowEdits.SetItem(0, new(OrdinaryModel, new("model", author), null, null)));

    internal static MetamagicHarness Combined { get; } = FromBaseline([ContextEdit, .. FlowEdits]);

    private static readonly MetamagicEdit HistoryEdit =
        new(Baseline.Entry, new("context", RelevantHistoryV2), null, null);

    internal static MetamagicHarness History { get; } = FromBaseline([HistoryEdit]);

    internal static MetamagicHarness Recent { get; } = FromBaseline(
        [new(Baseline.Entry, new("context", RecentHistoryV2), null, null)]);

    internal static MetamagicHarness HistoryCombined { get; } = FromBaseline([HistoryEdit, .. FlowEdits]);

    internal static MetamagicHarness BuildTest { get; } = BuildProgram(WizardWithBuildProposalV1);

    internal static MetamagicHarness BuildVerify { get; } = BuildProgram(WizardWithBuildVerificationV2);

    private static MetamagicHarness BuildProgram(MetamagicStrategy author) => FromBaseline(
    [
        new(OrdinaryModel, new("model", author), null, null),
        new(null, new("guard", ConfirmedBuildV1), null, null),
        new(null, new("callback", LiteralTestV1), null, null),
        new(null, null, ReturnToModel, ReturnToModel with { To = "guard" }),
        new(null, null, null, new("reuse", "guard", Eligible, "callback")),
        new(null, null, null, new("miss", "guard", Abstain, "fallback")),
    ]);

    private static MetamagicHarness FromBaseline(ImmutableArray<MetamagicEdit> edits) =>
        Baseline.Apply(new MetamagicPatch(1, Baseline.Digest, edits)).Value;
}
