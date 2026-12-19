using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Primitives;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed partial class MetamagicChainTests
{
    private static readonly string Siblings = FirstNode.Replace("\"endLine\":1", "\"endLine\":2", StringComparison.Ordinal) + "," + SecondNode.Replace(
        "\"id\":\"b\"", "\"id\":\"root\"", StringComparison.Ordinal);

    [Theory]
    [InlineData("selector-abstain-v2")]
    [InlineData("selector-fixed-v2")]
    [InlineData("selector-fast-v2")]
    public void Only_selection_modes_accept_an_explicit_independent_order(string mode)
    {
        Assert.True(DeclarePair(CreateAttempt()).IsFailure);

        _config[Mode] = mode;

        var attempt = CreateAttempt();

        Assert.IsType<MetamagicAttempt.AuthoredPlan>(DeclarePair(attempt).Value);

        var options = attempt.DescribeToProvider(new() { Tools = [_read] });

        var declaration = Assert.IsAssignableFrom<AIFunctionDeclaration>(Assert.Single(options.Tools!));

        var order = declaration.JsonSchema.GetProperty("properties").GetProperty("metamagic")
            .GetProperty("properties").GetProperty("order");

        Assert.Equal("independent", order.GetProperty("enum")[0].GetString());
    }

    [Fact]
    public void Offered_read_without_proposal_has_no_candidate()
    {
        _config[Mode] = "selector-fast-v2";

        var attempt = CreateAttempt();

        attempt.Prepare(_ledger, 0);

        var read = new MetamagicAttempt.ReadArguments("a.txt", 1, 1);

        Assert.Null(attempt.Decode([read.CreateCall("one")], [], 0).Value);

        Assert.Null(attempt.Settle(0, Receipt("a.txt"), true));

        Assert.Equal("absent", attempt.PlanOutcome);
    }

    [Theory]
    [InlineData("selector-abstain-v2", null)]
    [InlineData("selector-fixed-v2", "b")]
    [InlineData("selector-fast-v2", "c")]
    public async Task Two_confirmed_guards_select_only_decided_literals_then_dispatch_unique_remainder(
        string mode, string? selected)
    {
        _config[Mode] = mode;

        var attempt = CreateAttempt();

        Assert.IsType<MetamagicAttempt.AuthoredPlan>(DeclarePair(attempt).Value);

        int requests = 0;

        var next = await attempt.SettleSelectionAsync(0, Receipt("a.txt"), true, (first, second, _) =>
        {
            requests++;

            Assert.Equal((2, 1), (first, second));

            return Task.FromResult(Selected("b"));
        }, _ => { }, default);

        Assert.Equal(mode == "selector-fast-v2" ? 1 : 0, requests);

        Assert.Equal(2, attempt.EligibleCount);

        if (selected is null)
        {
            Assert.Null(next);

            Assert.Equal("abstain", attempt.PlanOutcome);

            return;
        }

        var first = Reserved(next);

        Assert.Equal(selected, Assert.IsType<MetamagicAttempt.ReadDecision>(first.Decision).NodeId);

        Assert.True(attempt.TryConsume(first));

        Assert.False(attempt.TryConsume(first));

        var second = Reserved(await attempt.SettleSelectionAsync(1, Leaf(selected), true, Never, _ => { }, default));

        string remaining = selected == "b" ? "c" : "b";

        Assert.Equal(remaining, Assert.IsType<MetamagicAttempt.ReadDecision>(second.Decision).NodeId);

        Assert.Equal(1, attempt.EligibleCount);

        Assert.True(attempt.TryConsume(second));

        Assert.Null(await attempt.SettleSelectionAsync(2, Leaf(remaining), true, Never, _ => { }, default));

        Assert.Equal("planComplete", attempt.PlanOutcome);

        Assert.Equal(0, attempt.EligibleCount);
    }

    [Theory]
    [InlineData("a\",\"arguments\":{}")]
    [InlineData("b.txt")]
    [InlineData("c")]
    public async Task Selector_cannot_supply_an_argument_rewrite_or_an_actor_id(string invalid)
    {
        var attempt = PairAttempt();

        Assert.Null(await attempt.SettleSelectionAsync(0, Receipt("a.txt"), true,
            (_, _, _) => Task.FromResult(Selected(invalid)), _ => { }, default));

        Assert.Equal("invalid", attempt.PlanOutcome);

        Assert.Null(await attempt.SettleSelectionAsync(0, Receipt("a.txt"), true, Never, _ => { }, default));
    }

    [Theory]
    [InlineData("authority")]
    [InlineData("newPass")]
    [InlineData("a.txt")]
    [InlineData("b.txt")]
    [InlineData("c.txt")]
    public async Task Selection_result_cannot_outlive_any_input_or_its_turn(string change)
    {
        bool active = true;

        var attempt = PairAttempt(() => active);

        TaskCompletionSource<MetamagicSelectorResult> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

        MetamagicSelectorResult? cost = null;

        var result = attempt.SettleSelectionAsync(0, Receipt("a.txt"), true, (_, _, _) => pending.Task,
            observed => cost = observed, default);

        Assert.False(result.IsCompleted);

        Assert.Null(await attempt.SettleSelectionAsync(0, Receipt("a.txt"), true, Never, _ => { }, default));

        if (change == "authority") active = false;
        else if (change == "newPass") attempt.Prepare(_ledger, 1);
        else _workspace.WriteFile(change, "changed during selection");

        pending.SetResult(Selected("a"));

        Assert.Null(await result);

        Assert.Equal("stale", cost!.Outcome);

        Assert.Equal(1, cost.Sends);

        Assert.Equal(17, cost.InputTokens);
    }

    [Fact]
    public async Task Cancellation_is_charged_and_cannot_release_a_read()
    {
        using CancellationTokenSource stop = new();

        var attempt = PairAttempt();

        int charged = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt.SettleSelectionAsync(
            0, Receipt("a.txt"), true, (_, _, _) =>
            {
                stop.Cancel();

                return Task.FromResult(Selected("a"));
            }, observed => charged += observed.Sends, stop.Token));

        Assert.Equal(1, charged);

        Assert.Null(await attempt.SettleSelectionAsync(0, Receipt("a.txt"), true, Never, _ => { }, default));
    }

    [Fact]
    public async Task Missing_binding_conflict_or_failed_guard_never_enters_selection()
    {
        _config[Mode] = "selector-fast-v2";

        var conflict = CreateAttempt();

        Assert.NotNull(Author(conflict, nodes: Siblings).Value);

        Assert.Null(await conflict.SettleSelectionAsync(0, Receipt("a.txt"), true, Never, _ => { }, default));

        Assert.Equal(0, conflict.EligibleCount);

        var guard = PairAttempt();

        Assert.Null(await guard.SettleSelectionAsync(0, null, false, Never, _ => { }, default));

        Assert.Equal("unconfirmed", guard.PlanOutcome);

        Assert.Equal(0, guard.EligibleCount);

        File.Delete(Path.Combine(_workspace.Root, "c.txt"));

        var missing = CreateAttempt();

        Assert.Null(DeclarePair(missing).Value);

        Assert.Equal("inputUnavailable", missing.ProposalOutcome);

        Assert.Null(await missing.SettleSelectionAsync(0, Receipt("a.txt"), true, Never, _ => { }, default));

        Assert.Equal(0, missing.EligibleCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Role_change_after_selection_fences_reservation_and_native_admission(bool consumed)
    {
        bool current = true;

        var attempt = PairAttempt(() => true);

        var callback = Reserved(await attempt.SettleSelectionAsync(0, Receipt("a.txt"), true,
            (_, _, _) => Task.FromResult(Selected("b") with { Current = () => current }), _ => { }, default));

        if (consumed) Assert.True(attempt.TryConsume(callback));

        current = false;

        Assert.False(await attempt.CheckAuthority!(default));

        Assert.False(attempt.TryConsume(callback));
    }

    [Fact]
    public async Task A_rejected_proposal_and_a_missing_proposal_have_different_stage_evidence()
    {
        _config[Mode] = "selector-fast-v2";

        var attempt = CreateAttempt();

        Assert.True(Author(attempt, nodes: "{}").IsFailure);

        Assert.Equal("rejected", attempt.ProposalOutcome);

        Assert.Null(attempt.EligibleCount);

        attempt.Prepare(_ledger, 1);

        var read = new MetamagicAttempt.ReadArguments("a.txt", 1, 1);

        Assert.Null(attempt.Decode([read.CreateCall("read")], [], 1).Value);

        Assert.Equal("absent", attempt.ProposalOutcome);

        Assert.Null(await attempt.SettleSelectionAsync(1, Receipt("a.txt"), true, Never, _ => { }, default));

        Assert.Equal(0, attempt.EligibleCount);
    }

    private MetamagicAttempt PairAttempt(Func<bool>? current = null)
    {
        _config[Mode] = "selector-fast-v2";

        var attempt = CreateAttempt(bindingCurrent: current);

        Assert.NotNull(DeclarePair(attempt).Value);

        return attempt;
    }

    private static MetamagicSelectorResult Selected(string id) => new("selected", id, 1, 17, 4, 8, 500) { Current = () => true };

    private static Task<MetamagicSelectorResult> Never(int first, int second, CancellationToken ct) =>
        throw new InvalidOperationException("The selector cannot be called for this outcome.");

    private ToolExecutionPipeline.ConfirmedNativeRead Leaf(string id)
    {
        var read = Receipt(id + ".txt");

        return id == "b" ? new(read.ReceiptId, read.Evidence with { EndLine = 2 }) : read;
    }

    private Result<MetamagicAttempt.Proposal?> DeclarePair(MetamagicAttempt attempt)
    {
        attempt.Prepare(_ledger, 0);

        string args = $$$"""
            {"relativePath":"a.txt","startLine":1,"endLine":1,
             "metamagic":{"version":2,"order":"independent","nodes":[{{{Siblings}}}]}}
            """;

        FunctionCallContent call = new("pair", "read_file", new Dictionary<string, object?> { ["metamagic"] = true })
        {
            RawRepresentation = OpenAI.Chat.ChatToolCall.CreateFunctionToolCall("pair", "read_file", BinaryData.FromString(args)),
        };

        return attempt.Decode([call], [], 0);
    }
}
