using System.Text.Json;
using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed partial class MetamagicChainTests
{
    [Fact]
    public void Nonproposal_tool_rejection_does_not_inflate_the_rejected_plan_count()
    {
        var log = new RetroDownfall.Arcanum.Tests.Support.CapturedLogProvider();

        using (var metrics = new MetamagicSequenceMetrics(log.CreateLogger("test"), Guid.NewGuid()))
        {
            metrics.ObserveActor([new("reserved", "read_file", null)]);

            metrics.ObserveProposal("rejected");
        }

        Assert.EndsWith(" 0 1 0 0 0 0 0 0 0 0 0 0 0", Assert.Single(log.Entries).Message);
    }

    internal const string SequenceManifest = """
        {"version":2,"compiler":"read-v2","plan":"chain","context":"history","selection":"none",
         "adapter":"native-read-v1","evidence":"receipts-v2","scope":"always","prompt":"sequence",
         "lineage":[{"parent":"492016efc1fd91c753677d7a68d45afdae05b6cbfffba9574a31d041f3fe2367",
                     "operations":["plan:chain","context:history","prompt:sequence"]}]}
        """;

    private const string Sequence = """
        {"version":3,"reads":[{"relativePath":"b.txt","startLine":1,"endLine":1},
            {"relativePath":"c.txt","startLine":1,"endLine":1}]}
        """;

    private MetamagicAttempt SequenceAttempt(Func<bool>? bindingCurrent = null)
    {
        _config[Mode] = "search-v2";

        _config["ARCANUM_METAMAGIC_MANIFEST"] = SequenceManifest;

        return CreateAttempt(bindingCurrent: bindingCurrent);
    }

    private static FunctionCallContent SequenceCall(string control = Sequence, string id = "sequence")
    {
        string arguments = $$"""
            {"relativePath":"a.txt","startLine":1,"endLine":1,"metamagic":{{control}}}
            """;

        return new(id, "read_file", new Dictionary<string, object?> { ["metamagic"] = JsonElement.Parse(control) })
        {
            RawRepresentation = OpenAI.Chat.ChatToolCall.CreateFunctionToolCall(id, "read_file", BinaryData.FromString(arguments)),
        };
    }

    [Fact]
    public void Paging_cannot_bridge_a_malformed_proposal_repair()
    {
        var attempt = SequenceAttempt(bindingCurrent: () => true);

        var page = Receipt("a.txt").Evidence with { EndLine = 20 };

        Assert.Null(attempt.ObservePaging(true, page));

        attempt.Prepare(_ledger, 0);

        var invalid = attempt.Decode([SequenceCall("""{"version":3,"reads":[]}""")], [], 0);

        Assert.True(invalid.IsFailure);

        Assert.True(attempt.TryCorrectSequence(invalid.Error));

        Assert.Null(attempt.ObservePaging(true, page with { StartLine = 21, EndLine = 40 }));
    }

    [Fact]
    public void Paging_requires_consecutive_full_receipts_on_the_same_current_input()
    {
        var attempt = SequenceAttempt();

        var page = Receipt("a.txt").Evidence with { EndLine = 20 };

        var next = page with { StartLine = 21, EndLine = 40 };

        Assert.Null(attempt.ObservePaging(true, page));

        Assert.Null(attempt.ObservePaging(true, null));

        Assert.Null(attempt.ObservePaging(true, next));

        Assert.Null(attempt.ObservePaging(true, page));

        Assert.Null(attempt.ObservePaging(true, next with { VerifiedLastLine = 25 }));

        Assert.Null(attempt.ObservePaging(true, page));

        _workspace.WriteFile("a.txt", "different version");

        Assert.Null(attempt.ObservePaging(true, next));

        Assert.Null(attempt.ObservePaging(true, Receipt("a.txt").Evidence with { StartLine = 41, EndLine = 60 }));
    }

    [Fact]
    public void Sequence_only_changes_the_qualified_read_declaration_and_preserves_the_native_tool()
    {
        var sequence = SequenceAttempt();

        _config["ARCANUM_METAMAGIC_MANIFEST"] = SequenceManifest.Replace("sequence", "hint", StringComparison.Ordinal);

        var previous = CreateAttempt();

        ChatOptions native = new() { Tools = [_read] };

        var original = previous.DescribeToProvider(native);

        var presented = sequence.DescribeToProvider(native);

        Assert.Null(native.Instructions);

        Assert.Null(original.Instructions);

        Assert.Equal(MetamagicManifest.SequenceInstruction, presented.Instructions);

        Assert.Contains("metamagic", presented.Instructions, StringComparison.Ordinal);

        Assert.Contains("2 to 6 distinct known ranges", presented.Instructions, StringComparison.Ordinal);

        Assert.Contains("only on the previous read succeeding", presented.Instructions, StringComparison.Ordinal);

        Assert.DoesNotContain(MetamagicManifest.SequenceInstruction, presented.Tools![0].Description, StringComparison.Ordinal);

        Assert.NotEqual(previous.Revision, sequence.Revision);

        Assert.NotEqual(PromptCachePlanner.ComputeToolSchemaDigest(original.Tools),
            PromptCachePlanner.ComputeToolSchemaDigest(presented.Tools));

        Assert.Same(_read, Assert.Single(native.Tools));

        Assert.False(_read.JsonSchema.GetProperty("properties").TryGetProperty("metamagic", out _));

        var declaration = Assert.IsAssignableFrom<AIFunctionDeclaration>(Assert.Single(presented.Tools!));

        var schema = declaration.JsonSchema.GetProperty("properties").GetProperty("metamagic");

        var properties = schema.GetProperty("properties");

        Assert.Equal(3, properties.GetProperty("version").GetProperty("enum")[0].GetInt32());

        var reads = properties.GetProperty("reads");

        Assert.Equal(1, reads.GetProperty("minItems").GetInt32());

        Assert.Equal(5, reads.GetProperty("maxItems").GetInt32());

        Assert.False(reads.GetProperty("items").GetProperty("additionalProperties").GetBoolean());

        Assert.False(properties.TryGetProperty("nodes", out _));

        Assert.True(declaration.JsonSchema.GetRawText().Length < Assert.IsAssignableFrom<AIFunctionDeclaration>(
            Assert.Single(original.Tools!)).JsonSchema.GetRawText().Length);
    }

    [Fact]
    public void Sequence_example_compiles_adjacent_pages_and_another_file_as_one_guarded_plan()
    {
        var options = SequenceAttempt().DescribeToProvider(new ChatOptions { Tools = [_read] });

        string example = Assert.Single(options.Instructions!.Split('\n'), line => line.StartsWith('{'));

        var call = JsonElement.Parse(example);

        Assert.True(MetamagicAttempt.ReadArguments.TryRead(call, out var root));

        var graph = MetamagicPlan.Compile(call.GetProperty("metamagic"),
            new(root.RelativePath, root.StartLine, root.EndLine), sequence: true);

        Assert.NotNull(graph);

        var next = graph.Nodes[1].Read;

        Assert.Equal(root.RelativePath, next.RelativePath);

        Assert.Equal(root.EndLine + 1, next.StartLine);

        Assert.NotEqual(root.RelativePath, graph.Nodes[2].Read.RelativePath);
    }

    [Fact]
    public void Sequence_guidance_follows_the_projected_native_read_and_preserves_existing_instructions()
    {
        var sequence = SequenceAttempt();

        ChatOptions options = new() { Tools = [], Instructions = "Preserve source formatting." };

        Assert.Equal(options.Instructions, sequence.DescribeToProvider(options).Instructions);

        options.Tools.Add(_read);

        var presented = sequence.DescribeToProvider(options);

        Assert.Equal("Preserve source formatting.", options.Instructions);

        Assert.Equal(options.Instructions + "\n\n" + MetamagicManifest.SequenceInstruction, presented.Instructions);

        Assert.Same(_read, Assert.Single(options.Tools));
    }

    [Fact]
    public void Sequence_counts_only_single_literal_reads_without_a_plan()
    {
        var attempt = SequenceAttempt();

        var call = new MetamagicAttempt.ReadArguments("a.txt", 1, 1).CreateCall("read");

        List<FunctionCallContent> calls = [call];

        attempt.Prepare(_ledger, 0);

        Assert.Null(attempt.Decode(calls, [], 0).Value);

        Assert.False(attempt.IsUnplannedCall(calls, []));

        call.RawRepresentation = OpenAI.Chat.ChatToolCall.CreateFunctionToolCall("read", "read_file",
            BinaryData.FromString("""{"relativePath":"a.txt","startLine":1,"endLine":1}"""));

        Assert.True(attempt.IsUnplannedCall(calls, []));

        Assert.False(attempt.IsUnplannedCall([call, new("search", "search_workspace", null)], []));

        call.RawRepresentation = OpenAI.Chat.ChatToolCall.CreateFunctionToolCall("read", "read_file",
            BinaryData.FromString("""{"relativePath":"../a.txt","startLine":1,"endLine":1}"""));

        Assert.False(attempt.IsUnplannedCall(calls, []));
    }

    [Fact]
    public void Sequence_after_a_search_generates_one_guard_per_literal_and_strips_provider_control()
    {
        var attempt = SequenceAttempt();

        attempt.Prepare(_ledger, 0);

        Assert.Null(attempt.Decode([new("search", "search_workspace", new Dictionary<string, object?>())], [], 0).Value);

        Assert.Null(attempt.Settle(0, null, true));

        Assert.Equal("absent", attempt.ProposalOutcome);

        attempt.Prepare(_ledger, 1);

        Assert.False(attempt.RetireDeclaration);

        List<FunctionCallContent> calls = [SequenceCall()];

        var plan = Assert.IsType<MetamagicAttempt.AuthoredPlan>(attempt.Decode(calls, [], 1).Value);

        var root = Assert.Single(calls);

        Assert.Equal("sequence", root.CallId);

        Assert.Null(root.RawRepresentation);

        Assert.DoesNotContain("metamagic", root.Arguments!.Keys);

        Assert.Equal("a.txt", root.Arguments["relativePath"]);

        Assert.Equal("authored", attempt.ProposalOutcome);

        Assert.True(plan.Graph.Evaluate(new Dictionary<string, MetamagicReadOutcome> { ["root"] = MetamagicReadOutcome.Empty }).Fallback);

        var first = Receipt("a.txt");

        var readB = Reserved(attempt.Settle(1, first, true));

        Assert.Equal(first.ReceiptId, readB.PredecessorReceipt);

        var second = Assert.IsType<MetamagicAttempt.ReadDecision>(readB.Decision);

        Assert.Equal("read1", second.NodeId);

        Assert.Equal("b.txt", second.Successor.RelativePath);

        Assert.Equal(plan.Graph.Fingerprint, second.PlanFingerprint);

        Assert.True(attempt.TryConsume(readB));

        var confirmed = Receipt("b.txt");

        var readC = Reserved(attempt.Settle(2, confirmed, true));

        Assert.Equal(confirmed.ReceiptId, readC.PredecessorReceipt);

        var third = Assert.IsType<MetamagicAttempt.ReadDecision>(readC.Decision);

        Assert.Equal("read2", third.NodeId);

        Assert.Equal("c.txt", third.Successor.RelativePath);

        Assert.True(attempt.TryConsume(readC));

        Assert.Null(attempt.Settle(3, Receipt("c.txt"), true));

        Assert.Equal("planComplete", attempt.PlanOutcome);
    }

    [Theory]
    [InlineData("guarded")]
    [InlineData("retained")]
    [InlineData("single")]
    [InlineData("fixed")]
    public void Sequence_cannot_reinterpret_other_strategies(string plan)
    {
        string changed = SequenceManifest.Replace("chain", plan, StringComparison.Ordinal);

        if (plan == "fixed") changed = changed.Replace("none", "fixed", StringComparison.Ordinal);

        Assert.True(MetamagicManifest.Decode(changed).IsFailure);
    }

    [Fact]
    public void Sequence_cannot_change_the_known_pair_contract()
    {
        string scoped = SequenceManifest.Replace("always", "knownPair", StringComparison.Ordinal)
            .Replace("prompt:sequence", "scope:knownPair\",\"prompt:sequence", StringComparison.Ordinal);

        Assert.True(MetamagicManifest.Decode(scoped).IsFailure);
    }

    [Theory]
    [InlineData("\"version\":3", "\"version\":2")]
    [InlineData("\"version\":3", "\"version\":3,\"order\":\"independent\"")]
    [InlineData("\"reads\"", "\"nodes\"")]
    [InlineData("\"endLine\":1", "\"endLine\":1,\"endLine\":1")]
    [InlineData("\"endLine\":1", "\"endLine\":1,\"when\":\"readRangeEmpty\"")]
    [InlineData("\"endLine\":1", "\"endLine\":1,\"tool\":\"write_file\"")]
    [InlineData("\"endLine\":1", "\"endLine\":2001")]
    [InlineData("\"startLine\":1", "\"startLine\":0")]
    [InlineData("\"startLine\":1", "\"startLine\":1.0")]
    [InlineData("c.txt", "a.txt")]
    [InlineData("c.txt", "b.txt")]
    [InlineData("c.txt", "../c.txt")]
    [InlineData("c.txt", "/c.txt")]
    public void Sequence_rejects_the_entire_proposal_for_an_invalid_field_or_repeated_range(string before, string after)
    {
        var attempt = SequenceAttempt();

        attempt.Prepare(_ledger, 0);

        var call = SequenceCall(Sequence.Replace(before, after, StringComparison.Ordinal));

        Assert.True(attempt.Decode([call], [], 0).IsFailure);

        Assert.Equal("rejected", attempt.ProposalOutcome);

        Assert.Null(attempt.Settle(0, Receipt("a.txt"), true));
    }

    [Fact]
    public void Sequence_matches_the_independently_verified_canonical_chain()
    {
        var control = JsonElement.Parse("""
            {"version":3,"reads":[
              {"relativePath":"docs/result.txt","startLine":1,"endLine":1},
              {"relativePath":"docs/third.txt","startLine":1,"endLine":1}]}
            """);

        var root = new MetamagicLiteral("docs/ready.txt", 1, 1);

        var graph = Assert.IsType<MetamagicPlan>(MetamagicPlan.Compile(control, root, sequence: true));

        // Shared with the independent receipt observer's fixed three-read fixture.
        Assert.Equal("43a57e43ccc1a97013a871af4062f1275c58eed575c3c5af82cb3067219fce1f", graph.Fingerprint);
    }

    [Fact]
    public void Sequence_rejects_actor_ids_reserved_for_host_callbacks()
    {
        var attempt = SequenceAttempt();

        attempt.Prepare(_ledger, 0);

        Assert.True(attempt.Decode([SequenceCall(id: "metamagic_actor")], [], 0).IsFailure);

        Assert.Null(attempt.Settle(0, Receipt("a.txt"), true));
    }

    [Fact]
    public void Sequence_cannot_mix_wire_contracts_or_eager_calls()
    {
        var original = CreateAttempt();

        original.Prepare(_ledger, 0);

        Assert.True(original.Decode([SequenceCall()], [], 0).IsFailure);

        var sequence = SequenceAttempt();

        Assert.True(Author(sequence).IsFailure);

        sequence.Prepare(_ledger, 1);

        Assert.True(sequence.Decode([SequenceCall(), new("other", "read_file", null)], [], 1).IsFailure);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public void Sequence_bounds_include_the_root_and_allow_distinct_ranges_in_one_file(int count, bool accepts)
    {
        var attempt = SequenceAttempt();

        attempt.Prepare(_ledger, 0);

        string reads = string.Join(",", Enumerable.Range(2, count).Select(line =>
            $$"""{"relativePath":"a.txt","startLine":{{line}},"endLine":{{line}}}"""));

        var call = SequenceCall($$"""{"version":3,"reads":[{{reads}}]}""");

        var result = attempt.Decode([call], [], 0);

        Assert.Equal(accepts, result.IsSuccess);

        if (!accepts) return;

        var graph = Assert.IsType<MetamagicAttempt.AuthoredPlan>(result.Value).Graph;

        Assert.Equal(count + 1, graph.Nodes.Length);

        Assert.Equal(new MetamagicLiteral("a.txt", 2, 2), graph.Nodes[1].Read);
    }

    [Fact]
    public void Sequence_requires_current_inputs_and_confirmed_full_reads()
    {
        var attempt = SequenceAttempt();

        attempt.Prepare(_ledger, 0);

        Assert.NotNull(attempt.Decode([SequenceCall()], [], 0).Value);

        Assert.True(attempt.TryConsume(Reserved(attempt.Settle(0, Receipt("a.txt"), true))));

        Assert.Null(attempt.Settle(1, null, true));

        Assert.Equal("unconfirmed", attempt.PlanOutcome);

        Assert.Null(attempt.Settle(1, Receipt("b.txt"), true));

        attempt.Prepare(_ledger, 2);

        Assert.NotNull(attempt.Decode([SequenceCall(id: "another")], [], 2).Value);

        var pending = Reserved(attempt.Settle(2, Receipt("a.txt"), true));

        _workspace.WriteFile("b.txt", "replaced after the proposal");

        Assert.False(attempt.TryConsume(pending));
    }
}
