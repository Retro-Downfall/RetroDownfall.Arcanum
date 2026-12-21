using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Tests.Support;
using ConfirmedRead = RetroDownfall.Arcanum.Api.Intelligence.ToolExecutionPipeline.ConfirmedNativeRead;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed partial class MetamagicChainTests(Xunit.Abstractions.ITestOutputHelper output) : IAsyncLifetime
{
    private const string Mode = "ARCANUM_METAMAGIC_QUALIFICATION";

    private const string FirstNode = """
        {"id":"b","requires":[{"id":"root","when":"readRangeCompleted"}],"action":{"tool":"read_file",
            "arguments":{"relativePath":"b.txt","startLine":1,"endLine":1}}}
        """;

    private const string SecondNode = """
        {"id":"c","requires":[{"id":"b","when":"readRangeCompleted"}],"action":{"tool":"read_file",
            "arguments":{"relativePath":"c.txt","startLine":1,"endLine":1}}}
        """;

    private const string LinearNodes = FirstNode + "," + SecondNode;

    private const string AfterC = """
        {"id":"d","requires":[{"id":"c","when":"readRangeCompleted"}],"action":{"tool":"read_file",
            "arguments":{"relativePath":"d.txt","startLine":1,"endLine":1}}}
        """;

    private const string ExtendedNodes = LinearNodes + "," + AfterC;

    private const string EmptyBranch = """
        {"id":"empty","requires":[{"id":"root","when":"readRangeEmpty"}],"action":{"tool":"read_file",
            "arguments":{"relativePath":"d.txt","startLine":1,"endLine":1}}}
        """;

    private readonly TempWorkspace _workspace = new();

    private readonly ScriptedMcpClient _client = new(1);

    private readonly JsonDocument _schema = JsonDocument.Parse("""{"type":"object","properties":{}}""");

    private readonly ConfigurationManager _config = new();

    private readonly ContextMaterializationLedger _ledger = new(null, new(8, 8, 4096, 4096));

    private McpBridgeTool _read = null!;

    public async Task InitializeAsync()
    {
        await _workspace.InitializeAsync();

        _workspace.WriteFile("a.txt", "alpha");

        _workspace.WriteFile("b.txt", "beta");

        _workspace.WriteFile("c.txt", "charlie");

        _workspace.WriteFile("d.txt", "delta");

        _config[Mode] = "chain-v2";

        _config["ARCANUM_METAMAGIC_QUALIFICATION_WORKSPACE"] = _workspace.Root;

        _config["ARCANUM_TEST_IN_MEMORY_CREDENTIALS"] = "1";

        _config["ASPNETCORE_ENVIRONMENT"] = "Testing";

        _read = new("read_file", "read", _schema.RootElement, _client, 4096);
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();

        _schema.Dispose();

        _config.Dispose();

        await _workspace.DisposeAsync();
    }

    [Fact]
    public void One_authored_graph_advances_after_each_confirmed_read()
    {
        var attempt = CreateAttempt();

        var plan = Assert.IsType<MetamagicAttempt.AuthoredPlan>(Author(attempt).Value);

        var a = Receipt("a.txt");

        var b = Receipt("b.txt");

        Assert.Null(attempt.Settle(1, b, true));

        var next = Assert.IsType<MetamagicAttempt.Callback>(attempt.Settle(0, a, true));

        var readB = Assert.IsType<MetamagicAttempt.ReadDecision>(next.Decision);

        Assert.Equal(a.ReceiptId, next.PredecessorReceipt);

        Assert.Equal("b", readB.NodeId);

        Assert.Equal("b.txt", readB.Successor.RelativePath);

        Assert.Equal(plan.Graph.Fingerprint, readB.PlanFingerprint);

        Assert.Null(attempt.Settle(1, b, true));

        Assert.True(attempt.TryConsume(next));

        var last = Assert.IsType<MetamagicAttempt.Callback>(attempt.Settle(1, b, true));

        var readC = Assert.IsType<MetamagicAttempt.ReadDecision>(last.Decision);

        Assert.Equal(b.ReceiptId, last.PredecessorReceipt);

        Assert.Equal("c", readC.NodeId);

        Assert.Equal("c.txt", readC.Successor.RelativePath);

        Assert.Equal(plan.Graph.Fingerprint, readC.PlanFingerprint);

        Assert.NotEqual(readB.CallId, readC.CallId);

        Assert.True(attempt.TryConsume(last));

        Assert.Null(attempt.Settle(2, Receipt("c.txt"), true));
    }

    [Fact]
    public async Task Concurrent_settlement_and_consumption_admit_one_callback_per_hop()
    {
        var attempt = CreateAttempt();

        Assert.IsType<MetamagicAttempt.AuthoredPlan>(Author(attempt).Value);

        var receipts = new[] { Receipt("a.txt"), Receipt("b.txt") };

        for (int round = 0; round < receipts.Length; round++)
        {
            var settlements = await RaceAsync(() => attempt.Settle(round, receipts[round], true));

            var winner = Assert.Single(settlements.OfType<MetamagicAttempt.Callback>());

            Assert.Equal(receipts[round].ReceiptId, winner.PredecessorReceipt);

            var consumption = await RaceAsync(() => attempt.TryConsume(winner));

            Assert.Single(consumption, consumed => consumed);

            Assert.False(attempt.TryConsume(winner));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Revocation_after_reservation_fences_the_callback(int round)
    {
        bool authorized = true;

        var attempt = CreateAttempt(bindingCurrent: () => authorized);

        var next = round == 0 ? ReserveB(attempt, ExtendedNodes) : ReserveC(attempt, ExtendedNodes);

        authorized = false;

        Assert.False(await attempt.CheckAuthority!(CancellationToken.None));

        Assert.False(attempt.TryConsume(next));

        authorized = true;

        Assert.False(attempt.TryConsume(next));

        Assert.Null(attempt.Settle(round + 1, Receipt(round == 0 ? "b.txt" : "c.txt"), true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Cancellation_between_reservation_and_handoff_fences_the_callback(int round)
    {
        using CancellationTokenSource cancellation = new();

        var attempt = CreateAttempt(bindingCurrent: () => !cancellation.IsCancellationRequested);

        var next = round == 0 ? ReserveB(attempt, ExtendedNodes) : ReserveC(attempt, ExtendedNodes);

        cancellation.Cancel();

        Assert.False(attempt.TryConsume(next));

        Assert.Null(attempt.Settle(round + 1, Receipt(round == 0 ? "b.txt" : "c.txt"), true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Rolling_back_selection_preserves_the_in_flight_work_revision(int round)
    {
        InferenceWorkRegistry registry = new(TimeProvider.System, NullLogger<InferenceWorkRegistry>.Instance, _config);

        PingRequest request = new("test", SessionId: Guid.NewGuid(), WorkingDirectory: _workspace.Root);

        var running = registry.Begin(request);

        InferenceWorkRegistry.Work? subsequent = null;

        try
        {
            var pinned = Assert.IsType<MetamagicSelection>(running.Metamagic);

            var attempt = CreateAttempt(pinned);

            var next = round == 0 ? ReserveB(attempt) : ReserveC(attempt);

            _config[Mode] = "baseline";

            subsequent = registry.Begin(request);

            Assert.Same(MetamagicHarness.Baseline, subsequent.Metamagic!.Harness);

            Assert.Same(pinned, running.Metamagic);

            Assert.True(attempt.TryConsume(next));
        }
        finally
        {
            if (subsequent is not null) await subsequent.SettleAsync();

            await running.SettleAsync();
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("emptyId")]
    [InlineData("pathMismatch")]
    [InlineData("rangeMismatch")]
    public void Middle_step_requires_a_distinct_matching_receipt(string failure)
    {
        var attempt = CreateAttempt();

        var a = Receipt("a.txt");

        Assert.True(attempt.TryConsume(ReserveB(attempt, firstReceipt: a)));

        var b = Receipt("b.txt");

        ConfirmedRead? invalid = failure switch
        {
            "missing" => null,
            "duplicate" => b with { ReceiptId = a.ReceiptId },
            "emptyId" => b with { ReceiptId = Guid.Empty },
            "pathMismatch" => Receipt("c.txt"),
            "rangeMismatch" => b with { Evidence = b.Evidence with { EndLine = 2 } },
            _ => throw new ArgumentOutOfRangeException(nameof(failure)),
        };

        Assert.Null(attempt.Settle(1, invalid, true));

        Assert.Null(attempt.Settle(1, b, true));
    }

    [Fact]
    public void No_progress_disposition_retires_the_chain_even_with_a_confirmed_read()
    {
        var attempt = CreateAttempt();

        Assert.True(attempt.TryConsume(ReserveB(attempt)));

        var b = Receipt("b.txt");

        Assert.Null(attempt.Settle(1, b, false));

        Assert.Null(attempt.Settle(1, b, true));
    }

    [Fact]
    public void Fresh_provider_judgment_replaces_the_unconsumed_plan()
    {
        const string freshNodes = """
            {"id":"new","requires":[{"id":"root","when":"readRangeCompleted"}],"action":{"tool":"read_file",
                "arguments":{"relativePath":"d.txt","startLine":1,"endLine":1}}}
            """;

        var attempt = CreateAttempt();

        var obsolete = ReserveC(attempt);

        var plan = Assert.IsType<MetamagicAttempt.AuthoredPlan>(
            Author(attempt, "replan", round: 2, root: "c.txt", nodes: freshNodes).Value);

        var replacement = Reserved(attempt.Settle(2, Receipt("c.txt"), true));

        Assert.False(attempt.TryConsume(obsolete));

        var decision = Assert.IsType<MetamagicAttempt.ReadDecision>(replacement.Decision);

        Assert.Equal("d.txt", decision.Successor.RelativePath);

        Assert.Equal(plan.Graph.Fingerprint, decision.PlanFingerprint);

        Assert.True(attempt.TryConsume(replacement));

        Assert.Null(attempt.Settle(3, Receipt("d.txt"), true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Retry_cannot_inherit_an_executable_callback_or_replay_its_author(int round)
    {
        var selection = Capture();

        var original = CreateAttempt(selection);

        var pending = round == 0 ? ReserveB(original) : ReserveC(original);

        var retry = CreateAttempt(selection);

        Assert.False(retry.TryConsume(pending));

        Assert.Null(retry.Settle(round, Receipt(round == 0 ? "a.txt" : "b.txt"), true));

        Assert.True(Author(retry).IsFailure);

        Assert.Null(retry.Settle(0, Receipt("a.txt"), true));

        Assert.IsType<MetamagicAttempt.AuthoredPlan>(Author(retry, "fresh-author").Value);
    }

    [Theory]
    [InlineData("a.txt")]
    [InlineData("b.txt")]
    [InlineData("c.txt")]
    public void Changing_any_bound_input_after_the_second_reservation_blocks_handoff(string path)
    {
        var attempt = CreateAttempt();

        var next = ReserveC(attempt, ExtendedNodes);

        _workspace.WriteFile(path, "different bytes and length");

        Assert.False(attempt.TryConsume(next));

        Assert.Null(attempt.Settle(2, Receipt("c.txt"), true));
    }

    [Fact]
    public void Confirmed_completion_excludes_the_alternative_empty_branch()
    {
        var attempt = CreateAttempt();

        var next = ReserveB(attempt, LinearNodes + "," + EmptyBranch);

        var readB = Assert.IsType<MetamagicAttempt.ReadDecision>(next.Decision);

        Assert.Equal("b", readB.NodeId);

        Assert.True(attempt.TryConsume(next));

        var last = Reserved(attempt.Settle(1, Receipt("b.txt"), true));

        var readC = Assert.IsType<MetamagicAttempt.ReadDecision>(last.Decision);

        Assert.Equal("c", readC.NodeId);

        Assert.True(attempt.TryConsume(last));

        Assert.Null(attempt.Settle(2, Receipt("c.txt"), true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Handoff_rechecks_live_binding_after_asynchronous_authority(int round)
    {
        TaskCompletionSource<bool> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        var selection = new MetamagicSelection(MetamagicHarness.ReadChain, _workspace.Root, recheck: _ => gate.Task);

        bool current = true;

        var attempt = CreateAttempt(selection, () => current);

        var callback = round == 0 ? ReserveB(attempt) : ReserveC(attempt);

        Assert.True(attempt.TryConsume(callback));

        var check = attempt.CheckAuthority!(CancellationToken.None);

        Assert.False(check.IsCompleted);

        current = false;

        gate.SetResult(true);

        Assert.False(await check);

        Assert.Null(attempt.Settle(round + 1, null, false));

        Assert.False(attempt.TryConsume(callback));
    }

    [Fact]
    public void Missing_inputs_remain_unbound_without_blocking_an_exclusive_alternative()
    {
        var attempt = CreateAttempt();

        string nodes = LinearNodes.Replace("c.txt", "late.txt", StringComparison.Ordinal) + ","
            + EmptyBranch.Replace("d.txt", "missing.txt", StringComparison.Ordinal);

        var callback = ReserveB(attempt, nodes);

        _workspace.WriteFile("late.txt", "arrived");

        Assert.True(attempt.TryConsume(callback));

        Assert.Null(attempt.Settle(1, Receipt("b.txt"), true));

        Assert.Equal("inputUnavailable", attempt.PlanOutcome);
    }

    [Fact]
    public void Chain_has_a_distinct_revision_and_provider_schema_identity()
    {
        var chain = CreateAttempt();

        var single = CreateAttempt(new(MetamagicHarness.ReadPlan, _workspace.Root));

        ChatOptions options = new() { Tools = [_read] };

        Assert.NotEqual(single.Revision, chain.Revision);

        Assert.Equal(chain.Revision, MetamagicHarness.Decode(MetamagicHarness.ReadChain.Encode()).Value.Digest);

        Assert.NotEqual(PromptCachePlanner.ComputeToolSchemaDigest(single.DescribeToProvider(options).Tools),
            PromptCachePlanner.ComputeToolSchemaDigest(chain.DescribeToProvider(options).Tools));

        _config["ASPNETCORE_ENVIRONMENT"] = "Production";

        Assert.Null(MetamagicSelection.Capture(_config, new("test", SessionId: Guid.NewGuid())));
    }

    [Fact]
    public void Missing_evidence_cannot_select_an_empty_branch()
    {
        var attempt = CreateAttempt();

        Assert.IsType<MetamagicAttempt.AuthoredPlan>(Author(attempt, nodes: LinearNodes + "," + EmptyBranch).Value);

        Assert.Null(attempt.Settle(0, null, true));

        Assert.Null(attempt.Settle(0, Receipt("a.txt"), true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Join_waits_for_both_required_receipts(bool confirmed)
    {
        const string join = """
            {"id":"join","requires":[{"id":"root","when":"readRangeCompleted"},{"id":"b","when":"readRangeCompleted"}],
                "action":{"tool":"read_file","arguments":{"relativePath":"c.txt","startLine":1,"endLine":1}}}
            """;

        var attempt = CreateAttempt();

        var next = ReserveB(attempt, FirstNode + "," + join);

        Assert.Equal("b", Assert.IsType<MetamagicAttempt.ReadDecision>(next.Decision).NodeId);

        Assert.True(attempt.TryConsume(next));

        var b = Receipt("b.txt");

        var merged = attempt.Settle(1, confirmed ? b : null, true);

        if (confirmed)
        {
            Assert.Equal("join", Assert.IsType<MetamagicAttempt.ReadDecision>(Reserved(merged).Decision).NodeId);
        }
        else
        {
            Assert.Null(merged);

            Assert.Null(attempt.Settle(1, b, true));
        }
    }

    [Fact]
    public void Ambiguity_after_a_host_read_retires_the_graph()
    {
        const string alternative = """
            {"id":"alternative","requires":[{"id":"b","when":"readRangeCompleted"}],"action":{"tool":"read_file",
                "arguments":{"relativePath":"d.txt","startLine":1,"endLine":1}}}
            """;

        var attempt = CreateAttempt();

        Assert.True(attempt.TryConsume(ReserveB(attempt, LinearNodes + "," + alternative)));

        var b = Receipt("b.txt");

        Assert.Null(attempt.Settle(1, b, true));

        Assert.Null(attempt.Settle(1, b, true));
    }

    [Fact]
    public void Exhausted_authoring_budget_allows_the_last_admitted_chain_to_finish()
    {
        var attempt = CreateAttempt();

        for (int author = 0; author < 4; author++)
        {
            int round = 3 * author;

            Assert.IsType<MetamagicAttempt.AuthoredPlan>(Author(attempt, $"author-{author}", round).Value);

            Assert.True(attempt.TryConsume(Reserved(attempt.Settle(round, Receipt("a.txt"), true))));

            Assert.True(attempt.TryConsume(Reserved(attempt.Settle(round + 1, Receipt("b.txt"), true))));

            Assert.Null(attempt.Settle(round + 2, Receipt("c.txt"), true));
        }

        AssertOrdinaryRootAfterExhaustion(attempt, 12);
    }

    [Fact]
    public void Planned_read_budget_counts_all_literals_in_ambiguous_plans()
    {
        var attempt = CreateAttempt();

        string wide = string.Join(",", Enumerable.Range(0, 7).Select(index =>
            FirstNode.Replace("\"id\":\"b\"", $"\"id\":\"sibling{index}\"", StringComparison.Ordinal)));

        for (int round = 0; round < 2; round++)
        {
            Assert.IsType<MetamagicAttempt.AuthoredPlan>(Author(attempt, $"wide-{round}", round, nodes: wide).Value);

            Assert.Null(attempt.Settle(round, Receipt("a.txt"), true));
        }

        AssertOrdinaryRootAfterExhaustion(attempt, 2);
    }

    private void AssertOrdinaryRootAfterExhaustion(MetamagicAttempt attempt, int round)
    {
        ChatOptions native = new() { Tools = [_read] };

        Assert.Same(native, attempt.DescribeToProvider(native));

        attempt.Prepare(_ledger, round);

        List<FunctionCallContent> calls = [AuthorCall("over-limit", "a.txt", LinearNodes)];

        Assert.Null(attempt.Decode(calls, [], round).Value);

        var root = Assert.Single(calls);

        Assert.Equal("over-limit", root.CallId);

        Assert.Equal("a.txt", root.Arguments!["relativePath"]);

        Assert.DoesNotContain("metamagic", root.Arguments.Keys);

        Assert.Null(attempt.Settle(round, Receipt("a.txt"), true));
    }

    private MetamagicAttempt.Callback ReserveB(MetamagicAttempt attempt, string nodes = LinearNodes, ConfirmedRead? firstReceipt = null)
    {
        Assert.IsType<MetamagicAttempt.AuthoredPlan>(Author(attempt, nodes: nodes).Value);

        return Reserved(attempt.Settle(0, firstReceipt ?? Receipt("a.txt"), true));
    }

    private MetamagicAttempt.Callback ReserveC(MetamagicAttempt attempt, string nodes = LinearNodes)
    {
        Assert.True(attempt.TryConsume(ReserveB(attempt, nodes)));

        return Reserved(attempt.Settle(1, Receipt("b.txt"), true));
    }

    private static MetamagicAttempt.Callback Reserved(MetamagicAttempt.Callback? callback) =>
        Assert.IsType<MetamagicAttempt.Callback>(callback);

    private static async Task<T[]> RaceAsync<T>(Func<T> operation)
    {
        TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<T> Compete()
        {
            await start.Task.ConfigureAwait(false);

            return operation();
        }

        var tasks = Enumerable.Range(0, 8).Select(_ => Compete()).ToArray();

        start.SetResult();

        return await Task.WhenAll(tasks);
    }

    private MetamagicSelection Capture() =>
        Assert.IsType<MetamagicSelection>(MetamagicSelection.Capture(_config, new("test", SessionId: Guid.NewGuid())));

    private MetamagicAttempt CreateAttempt(MetamagicSelection? selection = null, Func<bool>? bindingCurrent = null) =>
        new(_read, _workspace.Root, selection ?? Capture(), bindingCurrent);

    private Result<MetamagicAttempt.Proposal?> Author(MetamagicAttempt attempt,
        string authorId = "author", int round = 0, string root = "a.txt", string nodes = LinearNodes)
    {
        attempt.Prepare(_ledger, round);

        return attempt.Decode([AuthorCall(authorId, root, nodes)], [], round);
    }

    private static FunctionCallContent AuthorCall(string id, string root, string nodes)
    {
        string arguments = $$$"""
            {"relativePath":"{{{root}}}","startLine":1,"endLine":1,"metamagic":{"version":2,"nodes":[{{{nodes}}}]}}
            """;

        return new(id, "read_file", new Dictionary<string, object?> { ["metamagic"] = true })
        {
            RawRepresentation = OpenAI.Chat.ChatToolCall.CreateFunctionToolCall(id, "read_file", BinaryData.FromString(arguments)),
        };
    }

    private ConfirmedRead Receipt(string path)
    {
        var input = Assert.IsType<NativeReadFileInput>(NativeReadFileInput.TryCapture(_workspace.Root, path));

        return new(Guid.NewGuid(), new(input, 1, 1));
    }
}
