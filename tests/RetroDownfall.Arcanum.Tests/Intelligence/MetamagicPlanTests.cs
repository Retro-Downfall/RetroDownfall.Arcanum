using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RetroDownfall.Arcanum.Core.Intelligence;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicReadOutcome;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class MetamagicPlanTests
{
    private static readonly MetamagicLiteral Root = new("docs/a.txt", 1, 1);

    private const string Chain = """
        {
          "version": 2, "nodes": [
            {"id":"c","requires":[{"id":"b","when":"readRangeCompleted"}],
              "action":{"tool":"read_file","arguments":{"relativePath":"docs/c.txt","startLine":1,"endLine":1}}},
            {"id":"b","requires":[{"id":"root","when":"readRangeCompleted"}],
              "action":{"tool":"read_file","arguments":{"relativePath":"docs/b.txt","startLine":1,"endLine":1}}}
          ]
        }
        """;

    [Fact]
    public void Three_node_chain_advances_and_a_second_plan_uses_its_own_receipts()
    {
        var first = Assert.IsType<MetamagicPlan>(Compile(Chain));

        var second = Assert.IsType<MetamagicPlan>(Compile(Graph([After("other", "root")])));

        Assert.Equal(["root", "b", "c"], first.Nodes.Select(node => node.Id));

        Assert.Equal(Root, first.Nodes[0].Read);

        Assert.Equal(new MetamagicLiteral("docs/b.txt", 1, 1), first.Nodes[1].Read);

        AssertDecision(first, "b", false, ("root", Completed));

        AssertDecision(first, "c", false, ("root", Completed), ("b", Completed));

        AssertDecision(first, null, false, ("root", Completed), ("b", Completed), ("c", Completed));

        AssertDecision(second, null, true, ("root", Completed), ("b", Completed), ("c", Completed));

        AssertDecision(second, "other", false, ("root", Completed));
    }

    [Theory]
    [InlineData(true, "b")]
    [InlineData(false, "empty")]
    public void Confirmed_outcomes_select_exclusive_branches(bool completed, string eligible)
    {
        var plan = Assert.IsType<MetamagicPlan>(Compile(Graph([After("b", "root"), After("empty", "root", Empty)])));

        var outcome = completed ? Completed : Empty;

        AssertDecision(plan, eligible, false, ("root", outcome));

        AssertDecision(plan, null, false, ("root", outcome), (eligible, Completed));
    }

    [Fact]
    public void Missing_failed_unknown_out_of_order_and_nonmatching_receipts_retire_a_valid_plan()
    {
        var plan = Assert.IsType<MetamagicPlan>(Compile(Chain));

        AssertDecision(plan, null, true);

        AssertDecision(plan, null, true, ("root", Failed));

        AssertDecision(plan, null, true, ("root", (MetamagicReadOutcome)47));

        AssertDecision(plan, null, true, ("root", Empty));

        AssertDecision(plan, null, true, ("root", Completed), ("c", Completed));

        AssertDecision(plan, null, true, ("root", Completed), ("b", Failed));

        var caseAliased = new Dictionary<string, MetamagicReadOutcome>(StringComparer.OrdinalIgnoreCase)
        {
            ["ROOT"] = Completed,
        };

        Assert.True(plan.Evaluate(caseAliased).Fallback);
    }

    [Fact]
    public void A_claimed_receipt_cannot_resolve_an_ambiguous_ready_set()
    {
        var plan = Assert.IsType<MetamagicPlan>(Compile(Graph([After("b", "root"), After("c", "root")])));

        AssertDecision(plan, null, true, ("root", Completed));

        AssertDecision(plan, null, true, ("root", Completed), ("b", Completed));
    }

    [Fact]
    public void Fingerprint_is_canonical_and_covers_the_root_literals_guards_and_edges()
    {
        TestNode b = After("b", "root");

        TestNode c = new("c", [("root", Completed), ("b", Completed)]);

        var basis = Assert.IsType<MetamagicPlan>(Compile(Graph([b, c])));

        var reordered = Assert.IsType<MetamagicPlan>(Compile("""
            {"nodes":[
              {"action":{"arguments":{"endLine":1,"startLine":1,"relativePath":"docs/c.txt"},"tool":"read_file"},
               "requires":[{"when":"readRangeCompleted","id":"b"},{"when":"readRangeCompleted","id":"root"}],"id":"c"},
              {"action":{"arguments":{"endLine":1,"startLine":1,"relativePath":"docs/b.txt"},"tool":"read_file"},
               "requires":[{"when":"readRangeCompleted","id":"root"}],"id":"b"}
            ],"version":2}
            """));

        Assert.Matches("^[a-f0-9]{64}$", basis.Fingerprint);

        Assert.Equal(basis.Fingerprint, reordered.Fingerprint);

        MetamagicPlan?[] changed = [
            Compile(Graph([b, c]), Root with { RelativePath = "docs/New.txt" }),
            Compile(Graph([b, c]), Root with { EndLine = 2 }),
            Compile(Graph([b, c]).Replace("docs/c.txt", "docs/C.txt", StringComparison.Ordinal)),
            Compile(Graph([b, c]).Replace("\"endLine\":1", "\"endLine\":2", StringComparison.Ordinal)),
            Compile(Graph([b, After("c", "root")])),
            Compile(Graph([b, c with { Requires = [("root", Completed), ("b", Empty)] }])),
            Compile(Chain),
        ];

        Assert.All(changed, candidate => Assert.NotEqual(basis.Fingerprint, Assert.IsType<MetamagicPlan>(candidate).Fingerprint));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"version":2,"nodes":[]}""")]
    [InlineData("""{"version":2,"nodes":null}""")]
    [InlineData("""{"version":2,"nodes":[null]}""")]
    public void Rejects_invalid_control_shapes(string control) => Assert.Null(Compile(control));

    [Theory]
    [InlineData("\"version\": 2", "\"version\": 1")]
    [InlineData("\"version\": 2", "\"version\": 2.0")]
    [InlineData("\"version\": 2", "\"Version\": 2")]
    [InlineData("\"version\": 2", "\"versi\\uD800\": 2")]
    [InlineData("\"version\": 2", "\"version\": 1,\"version\": 2")]
    [InlineData("\"version\": 2", "\"version\": 2,\"observations\":[]")]
    [InlineData("\"id\":\"c\"", "\"id\":\"c\",\"tool\":\"read_file\"")]
    [InlineData("\"id\":\"c\"", "\"id\":\"c\",\"id\":\"c\"")]
    [InlineData("\"id\":\"c\"", "\"id\":\"root\"")]
    [InlineData("\"id\":\"c\"", "\"id\":\"b\"")]
    [InlineData("\"id\":\"c\"", "\"id\":\"\"")]
    [InlineData("\"id\":\"c\"", "\"id\":\"\u0024{c}\"")]
    [InlineData("\"id\":\"c\"", "\"id\":\"abcdefghijklmnopqrstuvwxyz-abcdefghijklmnopqrstuvw\"")]
    [InlineData("\"id\":\"c\"", "\"id\":\"\\uD800\"")]
    [InlineData("\"id\":\"c\"", "\"i\\uD800\":\"c\"")]
    [InlineData("\"when\":\"readRangeCompleted\"", "\"when\":\"ReadRangeCompleted\"")]
    [InlineData("\"when\":\"readRangeCompleted\"", "\"when\":\"\\uD800\"")]
    [InlineData("\"when\":\"readRangeCompleted\"", "\"when\":\"readRangeCompleted\",\"observed\":true")]
    [InlineData("\"tool\":\"read_file\"", "\"tool\":\"workspace_check\"")]
    [InlineData("\"tool\":\"read_file\"", "\"tool\":\"read_file\",\"tool\":\"read_file\"")]
    [InlineData("\"tool\":\"read_file\"", "\"tool\":\"read_file\",\"action\":{}")]
    [InlineData("\"endLine\":1", "\"endLine\":1,\"continuation\":\"next\"")]
    [InlineData("\"endLine\":1", "\"endLine\":1,\"endLine\":1")]
    [InlineData("\"startLine\":1", "\"startLine\":0")]
    [InlineData("\"startLine\":1", "\"startLine\":2")]
    [InlineData("\"startLine\":1", "\"startLine\":1e0")]
    [InlineData("\"startLine\":1", "\"startLine\":1000001")]
    [InlineData("\"endLine\":1", "\"endLine\":2001")]
    [InlineData("\"endLine\":1", "\"endLine\":2147483648")]
    public void Rejects_open_or_non_literal_proposals(string field, string replacement)
    {
        Assert.Contains(field, Chain, StringComparison.Ordinal);

        Assert.Null(Compile(Chain.Replace(field, replacement, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/etc/config")]
    [InlineData("C:/docs/readme.md")]
    [InlineData("../outside.txt")]
    [InlineData("docs/../outside.txt")]
    [InlineData("docs/./inside.txt")]
    [InlineData("docs//inside.txt")]
    [InlineData("docs/")]
    [InlineData("docs/file.")]
    [InlineData("docs/with space.txt")]
    [InlineData("docs/café.txt")]
    [InlineData("docs/\\uD800.txt")]
    [InlineData("docs/\u0024{receipt.path}.txt")]
    [InlineData("docs/{{file}}.txt")]
    [InlineData("docs/*.txt")]
    [InlineData("docs/%2e%2e/data.txt")]
    [InlineData(@"docs\\..\\outside.txt")]
    public void Rejects_nonportable_traversing_or_substituted_paths(string path) =>
        Assert.Null(Compile(Chain.Replace("docs/c.txt", path, StringComparison.Ordinal)));

    [Fact]
    public void Implicit_root_and_successors_share_the_path_and_range_contract()
    {
        Assert.NotNull(Compile(Chain, new("docs/.samples/A-0_1.txt", 1_000_000, 1_001_999)));

        Assert.Null(Compile(Chain, Root with { RelativePath = "../a.txt" }));

        Assert.Null(Compile(Chain, Root with { StartLine = 1_000_001, EndLine = 1_000_001 }));

        Assert.Null(Compile(Chain, Root with { EndLine = 2001 }));
    }

    [Fact]
    public void Rejects_cycles_dangling_edges_duplicate_edges_and_rootless_nodes()
    {
        Assert.Null(Compile(Graph([After("b", "b")])));

        Assert.Null(Compile(Graph([After("b", "c"), After("c", "b")])));

        Assert.Null(Compile(Graph([After("b", "root"), After("c", "missing")])));

        Assert.Null(Compile(Graph([new("b", [])])));

        Assert.Null(Compile(Graph([new("b", [("root", Completed), ("root", Completed)])])));

        Assert.Null(Compile(Graph([new("b", [("root", Completed), ("root", Empty)])])));

        Assert.Null(Compile(Graph([
            After("b", "root"), After("c", "root", Empty),
            new("d", [("b", Completed), ("c", Completed)]),
        ])));
    }

    [Fact]
    public void Bounds_control_bytes()
    {
        string maximum = Chain.Insert(1, new string(' ', 16_384 - Encoding.UTF8.GetByteCount(Chain)));

        Assert.NotNull(Compile(maximum));

        Assert.Null(Compile(maximum.Insert(1, " ")));
    }

    [Fact]
    public void Includes_the_implicit_root_in_node_and_depth_limits()
    {
        TestNode[] nodes = [.. "bcdefgh".Select(id => After(id.ToString(), "root"))];

        Assert.NotNull(Compile(Graph(nodes)));

        Assert.Null(Compile(Graph([.. nodes, After("i", "root")])));

        TestNode[] chain = [After("b", "root"), After("c", "b"), After("d", "c"), After("e", "d"), After("f", "e")];

        Assert.NotNull(Compile(Graph(chain)));

        Assert.Null(Compile(Graph([.. chain, After("g", "f")])));
    }

    [Fact]
    public void Bounds_total_edges()
    {
        TestNode[] nodes = [
            After("b", "root"),
            new("c", [("root", Completed), ("b", Completed)]),
            new("d", [("root", Completed), ("b", Completed), ("c", Completed)]),
            new("e", [("b", Completed), ("c", Completed), ("d", Completed)]),
            After("f", "root", Empty), After("g", "f"), After("h", "f", Empty),
        ];

        Assert.NotNull(Compile(Graph(nodes)));

        nodes[3] = nodes[3] with { Requires = [.. nodes[3].Requires, ("root", Completed)] };

        Assert.Null(Compile(Graph(nodes)));
    }

    [Fact]
    public void Generated_graphs_and_receipt_traces_match_an_independent_reference()
    {
        string[] ids = ["root", "b", "c", "d"];

        // Every edge from an earlier node is absent, completed, or empty. Non-root nodes need at least one edge.
        for (int shape = 0; shape < 2 * 8 * 26; shape++)
        {
            TestNode[] nodes = GenerateGraph(ids, shape);

            var plan = Compile(Graph([.. nodes.Reverse()]));

            // The oracle enumerates all possible full assignments to detect contradictory joins.
            if (nodes.Any(node => !Enumerable.Range(0, 1 << ids.Length).Any(assignment =>
                IsJustified(node, nodes, ids.Select((id, index) => (id, (assignment & (1 << index)) == 0
                    ? Completed : Empty)).ToArray()))))
            {
                Assert.Null(plan);

                continue;
            }

            var admitted = Assert.IsType<MetamagicPlan>(plan);

            foreach (var outcome in new[] { Completed, Empty, Failed })
            {
                CompareTraces(admitted, nodes, [("root", outcome)]);
            }
        }
    }

    private static TestNode[] GenerateGraph(string[] ids, int shape)
    {
        int[] choices = [2, 8, 26];

        var nodes = new TestNode[choices.Length];

        for (int index = 0; index < choices.Length; index++)
        {
            int edges = (shape % choices[index]) + 1;

            shape /= choices[index];

            List<(string, MetamagicReadOutcome)> requires = [];

            for (int predecessor = 0; predecessor <= index; predecessor++)
            {
                int guard = edges % 3;

                if (guard != 0) requires.Add((ids[predecessor], guard == 1 ? Completed : Empty));

                edges /= 3;
            }

            nodes[index] = new(ids[index + 1], [.. requires]);
        }

        return nodes;
    }

    private static bool IsJustified(TestNode node, TestNode[] graph, (string Id, MetamagicReadOutcome Outcome)[] evidence) =>
        node.Requires.All(edge => evidence.Contains(edge)
            && (edge.Id == "root" || IsJustified(graph.Single(prerequisite => prerequisite.Id == edge.Id), graph, evidence)));

    private static void CompareTraces(
        MetamagicPlan plan, TestNode[] graph, (string Id, MetamagicReadOutcome Outcome)[] trace)
    {
        // The oracle receives an ordered trace and proves eligibility recursively from its premises.
        // Core receives the same receipts in reverse order.
        bool failed = trace[^1].Outcome == Failed;

        string[] ready = failed ? [] : [.. graph
            .Where(node => trace.All(receipt => receipt.Id != node.Id) && IsJustified(node, graph, trace))
            .Select(node => node.Id)];

        if (ready.Length == 1)
        {
            AssertDecision(plan, ready[0], false, [.. trace.Reverse()]);

            foreach (var outcome in new[] { Completed, Empty, Failed })
            {
                CompareTraces(plan, graph, [.. trace, (ready[0], outcome)]);
            }

            return;
        }

        bool fallback = failed || ready.Length > 1 || graph.Any(node => node.Requires.Any(edge => edge.Id == trace[^1].Id));

        AssertDecision(plan, null, fallback, [.. trace.Reverse()]);
    }

    private static void AssertDecision(MetamagicPlan plan, string? eligible, bool fallback,
        params (string Id, MetamagicReadOutcome Outcome)[] evidence)
    {
        var actual = plan.Evaluate(evidence.ToDictionary(receipt => receipt.Id, receipt => receipt.Outcome, StringComparer.Ordinal));

        if (eligible is null) Assert.Empty(actual.Eligible);
        else Assert.Equal(eligible, Assert.Single(actual.Eligible));

        Assert.Equal(eligible is null, actual.Retired);

        Assert.Equal(fallback, actual.Fallback);
    }

    private static MetamagicPlan? Compile(string control, MetamagicLiteral? root = null)
    {
        using var json = JsonDocument.Parse(control);

        return MetamagicPlan.Compile(json.RootElement, root ?? Root);
    }

    private sealed record TestNode(string Id, (string Id, MetamagicReadOutcome Outcome)[] Requires);

    private static TestNode After(string id, string predecessor, MetamagicReadOutcome outcome = Completed) =>
        new(id, [(predecessor, outcome)]);

    private static string Graph(TestNode[] nodes) => new JsonObject
    {
        ["version"] = 2,
        ["nodes"] = new JsonArray(nodes.Select(node => new JsonObject
        {
            ["id"] = node.Id,
            ["requires"] = new JsonArray(node.Requires.Select(edge => new JsonObject
            {
                ["id"] = edge.Id,
                ["when"] = edge.Outcome == Completed ? "readRangeCompleted" : "readRangeEmpty",
            }).ToArray()),
            ["action"] = new JsonObject
            {
                ["tool"] = "read_file",
                ["arguments"] = new JsonObject
                {
                    ["relativePath"] = $"docs/{node.Id}.txt",
                    ["startLine"] = 1,
                    ["endLine"] = 1,
                },
            },
        }).ToArray()),
    }.ToJsonString();
}
