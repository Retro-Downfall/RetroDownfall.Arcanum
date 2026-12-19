using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Tests.Support;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using System.Collections.Immutable;
using System.Text.Json.Nodes;
using RetroDownfall.Arcanum.Core.Intelligence;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicStrategy;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class MetamagicHarnessTests
{
    [Fact]
    public async Task Cache_fallback_prepares_a_fresh_pass_and_duplicate_settlement_is_inert()
    {
        await using ScriptedMcpClient client = new(1);

        using var schema = JsonDocument.Parse("{}");

        McpBridgeTool read = new("read_file", "read", schema.RootElement, client, 4096);

        MetamagicAttempt attempt = new(read, Path.GetTempPath(), new(MetamagicHarness.Guarded, Path.GetTempPath()));

        ContextMaterializationLedger ledger = new(null, new(4, 4, 4096, 4096));

        attempt.Prepare(ledger, 0);

        attempt.Prepare(ledger, 0);

        Assert.True(attempt.Decode([new FunctionCallContent("a", "read_file")], [], 0).IsSuccess);

        Assert.Null(attempt.Settle(0, null, true));

        Assert.Null(attempt.Settle(0, null, true));

        attempt.Prepare(ledger, 1);

        Assert.True(attempt.Decode([], [], 1).IsSuccess);
    }

    [Fact]
    public async Task Only_one_receipt_can_consume_a_literal_and_a_fresh_attempt_cannot_replay_it()
    {
        TempWorkspace workspace = new();

        await workspace.InitializeAsync();

        try
        {
            workspace.WriteFile("first.txt", "ready");

            workspace.WriteFile("second.txt", "answer");

            await using ScriptedMcpClient client = new(1);

            using var schema = JsonDocument.Parse("{}");

            McpBridgeTool read = new("read_file", "read", schema.RootElement, client, 4096);

            var selection = new MetamagicSelection(MetamagicHarness.Guarded, workspace.Root);

            MetamagicAttempt attempt = new(read, workspace.Root, selection);

            ContextMaterializationLedger ledger = new(null, new(4, 4, 4096, 4096));

            attempt.Prepare(ledger, 0);

            const string arguments = """
                {"relativePath":"first.txt","startLine":1,"endLine":1,"metamagic":{
                  "version":1,"when":"readRangeCompleted","action":{"tool":"read_file",
                  "arguments":{"relativePath":"second.txt","startLine":1,"endLine":1}}}}
                """;

            FunctionCallContent call = new("source", "read_file", new Dictionary<string, object?> { ["metamagic"] = true })
            {
                RawRepresentation = OpenAI.Chat.ChatToolCall.CreateFunctionToolCall("source", "read_file", BinaryData.FromString(arguments)),
            };

            var proposal = Assert.IsType<MetamagicAttempt.ReadDecision>(attempt.Decode([call], [], 0).Value);

            var first = Assert.IsType<NativeReadFileInput>(NativeReadFileInput.TryCapture(workspace.Root, "first.txt"));

            ToolExecutionPipeline.ConfirmedNativeRead receipt = new(Guid.NewGuid(), new(first, 1, 1));

            Assert.Null(attempt.Settle(1, receipt, true));

            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<MetamagicAttempt.Callback?> Settle()
            {
                await release.Task;

                return attempt.Settle(0, receipt, true);
            }

            var settlements = Enumerable.Range(0, 8).Select(_ => Settle()).ToArray();

            release.SetResult();

            var winner = Assert.Single((await Task.WhenAll(settlements)).OfType<MetamagicAttempt.Callback>());

            Assert.Same(proposal, winner.Decision);

            Assert.Equal("second.txt", proposal.Successor.RelativePath);

            MetamagicAttempt retry = new(read, workspace.Root, selection);

            Assert.Null(retry.Settle(0, receipt, true));

            retry.Prepare(ledger, 0);

            Assert.True(retry.Decode([call], [], 0).IsFailure);
        }
        finally
        {
            await workspace.DisposeAsync();
        }
    }

    [Fact]
    public async Task Work_freezes_selection_and_workspace_until_settlement()
    {
        const string mode = "ARCANUM_METAMAGIC_QUALIFICATION";

        const string root = "ARCANUM_METAMAGIC_QUALIFICATION_WORKSPACE";

        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection().Build();

        config[mode] = "guarded";

        config[root] = Path.GetTempPath();

        InferenceWorkRegistry registry = new(TimeProvider.System, NullLogger<InferenceWorkRegistry>.Instance, config);

        PingRequest request = new("test", SessionId: Guid.NewGuid(), WorkingDirectory: Path.GetTempPath());

        Assert.Null(MetamagicSelection.Capture(config, request));

        config["ARCANUM_TEST_IN_MEMORY_CREDENTIALS"] = "1";

        config["ASPNETCORE_ENVIRONMENT"] = "Testing";

        var first = registry.Begin(request);

        config[mode] = "baseline";

        config[root] = AppContext.BaseDirectory;

        Assert.Same(MetamagicHarness.Guarded, first.Metamagic!.Harness);

        Assert.Equal(Path.GetTempPath(), first.Metamagic.Workspace);

        Assert.Same(MetamagicHarness.Baseline, registry.Begin(request).Metamagic!.Harness);

        Assert.Null(registry.Begin(request with { ForwardClientTools = true }).Metamagic);

        Assert.Null(registry.Begin(request with { SessionId = null }).Metamagic);

        await first.SettleAsync();

        Assert.True(first.IsSettled);

        Assert.Null(first.Metamagic);
    }

    [Fact]
    public void Canonical_identity_covers_the_program_and_ordered_edits_separately()
    {
        var baseline = MetamagicHarness.Baseline;

        var edits = MetamagicHarness.FlowEdits.Prepend(MetamagicHarness.ContextEdit).ToImmutableArray();

        var patch = new MetamagicPatch(1, baseline.Digest, edits);

        var combined = baseline.Apply(MetamagicPatch.Decode(patch.Encode()).Value).Value;

        var commuted = baseline.Apply(patch with { Operations = [.. edits.Skip(1), edits[0]] }).Value;

        Assert.NotEqual(combined.PatchDigest, commuted.PatchDigest);

        Assert.Equal(combined.Encode(), commuted.Encode());

        Assert.Equal(MetamagicHarness.Combined.Digest, combined.Digest);

        Assert.Equal(4, new[] { baseline, MetamagicHarness.Context, MetamagicHarness.Guarded, combined }
            .Select(graph => graph.Digest).Distinct().Count());

        var reordered = combined.Definition with
        {
            Nodes = [.. combined.Definition.Nodes.Reverse()],
            Edges = [.. combined.Definition.Edges.Reverse()],
        };

        Assert.Equal(combined.Encode(), MetamagicHarness.Compile(reordered).Value.Encode());

        JsonObject document = JsonNode.Parse(combined.Encode())!.AsObject();

        document.Remove("version");

        document["version"] = 1;

        Assert.Equal(combined.Digest, MetamagicHarness.Decode(document.ToJsonString()).Value.Digest);

        Assert.Equal("492016efc1fd91c753677d7a68d45afdae05b6cbfffba9574a31d041f3fe2367", baseline.Digest);
    }

    [Fact]
    public void Edits_require_exact_parent_and_targets_and_publish_only_complete_programs()
    {
        var baseline = MetamagicHarness.Baseline;

        var flow = new MetamagicPatch(1, baseline.Digest, MetamagicHarness.FlowEdits);

        Assert.True(MetamagicHarness.Context.Apply(flow).IsFailure);

        Assert.True(baseline.Apply(flow with { Version = 2 }).IsFailure);

        Assert.True(baseline.Apply(flow with { Operations = [.. flow.Operations, flow.Operations[0]] }).IsFailure);

        Assert.True(baseline.Apply(flow with { Operations = [.. flow.Operations.SkipLast(1)] }).IsFailure);

        Assert.True(baseline.Apply(flow with { Operations = [new(null, null, null, null)] }).IsFailure);

        var guarded = baseline.Apply(flow).Value;

        var undo = new MetamagicPatch(1, guarded.Digest,
            [.. flow.Operations.Reverse().Select(edit => new MetamagicEdit(
                edit.AfterNode, edit.BeforeNode, edit.AfterEdge, edit.BeforeEdge))]);

        Assert.Equal(baseline.Encode(), guarded.Apply(undo).Value.Encode());

        Assert.Equal(MetamagicHarness.Guarded.Digest, guarded.Digest);
    }

    [Fact]
    public void Every_required_port_and_dependency_is_mandatory_even_on_an_alternate_route()
    {
        var graph = MetamagicHarness.Guarded.Definition;

        Assert.True(MetamagicHarness.Compile(graph with { Entry = "model" }).IsFailure);

        Assert.True(MetamagicHarness.Compile(graph with { Nodes = [.. graph.Nodes, graph.Nodes[0]] }).IsFailure);

        Assert.True(MetamagicHarness.Compile(graph with { Nodes = [.. graph.Nodes, new("orphan", CompleteV1)] }).IsFailure);

        Assert.True(MetamagicHarness.Compile(graph with { Edges = [.. graph.Edges, graph.Edges[0]] }).IsFailure);

        foreach (var edge in graph.Edges)
        {
            var rest = graph.Edges.Remove(edge);

            Assert.True(MetamagicHarness.Compile(graph with { Edges = rest }).IsFailure);

            foreach (string target in new[] { edge.From, "dangling" })
            {
                Assert.True(MetamagicHarness.Compile(graph with { Edges = [.. rest, edge with { To = target }] }).IsFailure);
            }

            Assert.True(MetamagicHarness.Compile(graph with
            {
                Edges = [.. graph.Edges, edge with { Id = "bypass", To = "callback" }],
            }).IsFailure);
        }

        var settle = graph.Edges.Single(edge => edge.From == "recovery");

        Assert.True(MetamagicHarness.Compile(graph with
        {
            Edges = graph.Edges.Replace(settle, settle with { To = "callback" }),
        }).IsFailure);
    }

    [Fact]
    public void Decoder_refuses_ambiguous_or_unbounded_revisions_and_patches()
    {
        var graph = MetamagicHarness.Baseline;

        string patch = new MetamagicPatch(1, graph.Digest, [MetamagicHarness.ContextEdit]).Encode();

        foreach (string prefix in new[] { "{\"version\":1,", "{\"unknown\":0,", "{\"Version\":1," })
        {
            Assert.True(MetamagicHarness.Decode(prefix + graph.Encode()[1..]).IsFailure);

            Assert.True(MetamagicPatch.Decode(prefix + patch[1..]).IsFailure);
        }

        foreach (string invalid in new[] { "null", "{}", "[]", new string(' ', 70000) + graph.Encode(),
            graph.Encode().Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal),
            graph.Encode().Replace("\"id\":", "\"id\":\"dup\",\"id\":", StringComparison.Ordinal),
            graph.Encode().Replace("ContextV1", "Unknown", StringComparison.Ordinal) })
        {
            Assert.True(MetamagicHarness.Decode(invalid).IsFailure);
        }
    }
}
