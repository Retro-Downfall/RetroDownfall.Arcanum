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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Only_one_receipt_can_consume_a_literal_and_a_fresh_attempt_cannot_replay_it(bool compact, bool revoked)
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

            var selection = new MetamagicSelection(compact ? MetamagicHarness.HistoryCombined : MetamagicHarness.Guarded, workspace.Root);

            bool authorized = true;

            MetamagicAttempt attempt = new(read, workspace.Root, selection, () => authorized);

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

            Assert.Equal(compact, attempt.RetireDeclaration);

            // A stale summary and even the original proposal do not stand in for the receipt.
            var missing = new MetamagicAttempt(read, workspace.Root, new(selection.Harness, workspace.Root));

            missing.Prepare(ledger, 0);

            Assert.NotNull(missing.Decode([call], [], 0).Value);

            Assert.Null(missing.Settle(0, null, true));

            Assert.Null(missing.Settle(0, receipt, true));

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

            Assert.False(retry.TryConsume(winner));

            authorized = !revoked;

            Assert.Equal(!revoked, attempt.TryConsume(winner));

            if (revoked)
            {
                ChatOptions ordinary = new() { Tools = [read] };

                Assert.Same(ordinary, attempt.DescribeToProvider(ordinary));
            }

            authorized = true;

            Assert.False(attempt.TryConsume(winner));

            retry.Prepare(ledger, 0);

            Assert.True(retry.Decode([call], [], 0).IsFailure);
        }
        finally
        {
            await workspace.DisposeAsync();
        }
    }

    [Fact]
    public async Task Plan_is_attempt_local_consumable_once_and_bounded_across_new_responses()
    {
        TempWorkspace workspace = new();

        await workspace.InitializeAsync();

        try
        {
            workspace.WriteFile("first.txt", "ready");

            workspace.WriteFile("second.txt", "answer");

            await using ScriptedMcpClient client = new(1);

            using var schema = JsonDocument.Parse("""{"type":"object","properties":{}}""");

            McpBridgeTool read = new("read_file", "read", schema.RootElement, client, 4096);

            IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection().Build();

            config["ARCANUM_METAMAGIC_QUALIFICATION"] = "plan-v2";

            config["ARCANUM_METAMAGIC_QUALIFICATION_WORKSPACE"] = workspace.Root;

            config["ARCANUM_TEST_IN_MEMORY_CREDENTIALS"] = "1";

            config["ASPNETCORE_ENVIRONMENT"] = "Testing";

            var selection = Assert.IsType<MetamagicSelection>(MetamagicSelection.Capture(config, new("test", SessionId: Guid.NewGuid())));

            bool authorized = true;

            MetamagicAttempt attempt = new(read, workspace.Root, selection, () => authorized);

            MetamagicAttempt retry = new(read, workspace.Root, selection);

            MetamagicAttempt guarded = new(read, workspace.Root, new(MetamagicHarness.Guarded, workspace.Root));

            ChatOptions native = new() { Tools = [read] };

            Assert.NotEqual(guarded.Revision, attempt.Revision);

            var restored = MetamagicHarness.Decode(selection.Harness.Encode()).Value;

            var sameRevision = new MetamagicAttempt(read, workspace.Root, new(restored, workspace.Root));

            Assert.Equal(PromptCachePlanner.ComputeToolSchemaDigest(attempt.DescribeToProvider(native).Tools),
                PromptCachePlanner.ComputeToolSchemaDigest(sameRevision.DescribeToProvider(native).Tools));

            Assert.Equal(McpSecurityLimits.ReadFileChunkMaxStartLine, MetamagicPlan.MaxStartLine);

            Assert.Equal(McpSecurityLimits.ReadFileChunkMaxLinesPerRequest, MetamagicPlan.MaxReadLines);

            Assert.Equal(3, new[] { native, guarded.DescribeToProvider(native), attempt.DescribeToProvider(native) }
                .Select(options => PromptCachePlanner.ComputeToolSchemaDigest(options.Tools)).Distinct().Count());

            ContextMaterializationLedger ledger = new(null, new(4, 4, 4096, 4096));

            const string arguments = """
                {"relativePath":"first.txt","startLine":1,"endLine":1,"metamagic":{"version":2,"nodes":[
                  {"id":"b","requires":[{"id":"root","when":"readRangeCompleted"}],"action":{"tool":"read_file",
                  "arguments":{"relativePath":"second.txt","startLine":1,"endLine":1}}}]}}
                """;

            FunctionCallContent Author(string id) => new(id, "read_file", new Dictionary<string, object?> { ["metamagic"] = true })
            {
                RawRepresentation = OpenAI.Chat.ChatToolCall.CreateFunctionToolCall(id, "read_file", BinaryData.FromString(arguments)),
            };

            var first = Assert.IsType<NativeReadFileInput>(NativeReadFileInput.TryCapture(workspace.Root, "first.txt"));

            ToolExecutionPipeline.ConfirmedNativeRead Receipt() => new(Guid.NewGuid(), new(first, 1, 1));

            for (int round = 0; round < 4; round++)
            {
                attempt.Prepare(ledger, round);

                Assert.NotNull(attempt.Decode([Author($"call-{round}")], [], round).Value);

                Assert.True(attempt.Decode([Author("callback")], [], round).IsFailure);

                var ready = attempt.Settle(round, Receipt(), round != 0);

                Assert.Null(attempt.Settle(round, Receipt(), true));

                if (round == 0)
                {
                    Assert.Null(ready);

                    continue;
                }

                Assert.NotNull(ready);

                Assert.False(retry.TryConsume(ready));

                if (round == 2) attempt.Prepare(ledger, round + 1);

                authorized = round != 3;

                Assert.Equal(authorized, await attempt.CheckAuthority!(CancellationToken.None));

                Assert.Equal(round == 1, attempt.TryConsume(ready));

                authorized = true;

                Assert.False(attempt.TryConsume(ready));
            }

            Assert.Same(native, attempt.DescribeToProvider(native));

            attempt.Prepare(ledger, 4);

            Assert.Null(attempt.Decode([Author("over-limit")], [], 4).Value);

            Assert.Null(attempt.Settle(4, Receipt(), true));

            retry.Prepare(ledger, 0);

            Assert.True(retry.Decode([Author("call-0")], [], 0).IsFailure);

            // Two maximal graphs exhaust sixteen planned reads before the author limit.
            var tree = JsonNode.Parse(arguments)!;

            var nodes = tree["metamagic"]!["nodes"]!.AsArray();

            for (int i = 0; i < 6; i++)
            {
                var sibling = nodes[0]!.DeepClone();

                sibling["id"] = $"sibling{i}";

                nodes.Add(sibling);
            }

            string large = tree.ToJsonString();

            for (int i = 0; i < 2; i++)
            {
                string id = $"wide{i}";

                var call = Author(id);

                call.RawRepresentation = OpenAI.Chat.ChatToolCall.CreateFunctionToolCall(id, "read_file", BinaryData.FromString(large));

                retry.Prepare(ledger, i);

                Assert.NotNull(retry.Decode([call], [], i).Value);

                Assert.Null(retry.Settle(i, Receipt(), true));
            }

            Assert.Same(native, retry.DescribeToProvider(native));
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

    [Theory]
    [InlineData("WizardWithReadAbstentionV2")]
    [InlineData("WizardWithFixedReadOrderV2")]
    [InlineData("WizardWithFastReadOrderV2")]
    public void Read_selection_policies_require_the_chain_authority_and_cannot_use_an_unchecked_route(string strategy)
    {
        var chain = MetamagicHarness.ReadChain;

        var revision = MetamagicHarness.Decode(chain.Encode().Replace("WizardWithReadChainV2", strategy, StringComparison.Ordinal));

        Assert.True(revision.IsSuccess);

        Assert.NotEqual(chain.Digest, revision.Value.Digest);

        Assert.True(revision.Value.UsesReadPlans);

        Assert.True(revision.Value.RepeatsReads);

        var uncheckedRoute = MetamagicHarness.Baseline.Encode().Replace("WizardV1", strategy, StringComparison.Ordinal);

        Assert.True(MetamagicHarness.Decode(uncheckedRoute).IsFailure);
    }

    [Fact]
    public void Named_selection_revisions_round_trip_exact_policy_and_remain_outside_v1_admission()
    {
        Assert.Equal(MetamagicSelectionPolicy.None, MetamagicHarness.ReadChain.Selection);

        (MetamagicHarness Program, MetamagicSelectionPolicy Policy, string Digest)[] revisions = [
            (MetamagicHarness.SelectionAbstain, MetamagicSelectionPolicy.Abstain, "f907e09413560efb92ab21e9b170de78c184ef1dcc715fc9db026c924492e048"),
            (MetamagicHarness.SelectionFixed, MetamagicSelectionPolicy.Fixed, "e5734f0f49ad11fcd36034130493d52c6da621723eb4713de8a78a832baafb92"),
            (MetamagicHarness.SelectionFast, MetamagicSelectionPolicy.Fast, "74d9dfd0bf9ce7d7e45a6734e81b5b57ab32a5af01e6ef8b275da7f13439565b"),
        ];

        foreach (var (program, policy, digest) in revisions)
        {
            Assert.Equal(digest, program.Digest);

            Assert.Equal(policy, MetamagicHarness.Decode(program.Encode()).Value.Selection);

            var binding = new MetamagicBinding(Guid.NewGuid(), "", "", "", "", "", "", "", "", "", "", "",
                program.Digest, MetamagicHarness.Baseline.Digest, program.PatchDigest!);

            Assert.Null(MetamagicVerifier.Resolve(binding));
        }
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
