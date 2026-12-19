using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Api.Intelligence;

internal sealed partial class MetamagicAttempt
{
    // A choice contains no executable call. Only a current, single-use settlement
    // can convert a position in this frozen pair into a native reservation.
    private sealed record Choice(Batch Batch, AuthoredPlan Plan, ReadArguments Expected,
        ToolExecutionPipeline.ConfirmedNativeRead Receipt, MetamagicPlanNode First, MetamagicPlanNode Second);

    private Choice? _choice;

    // Retain the role check through both reservations and native admission. It
    // carries no client or action, and expires on the next provider pass.
    private Func<bool>? _selectorCurrent;

    internal bool SupportsSelection => _harness.Selection != MetamagicSelectionPolicy.None;

    internal int? EligibleCount { get; private set; }

    internal string ProposalOutcome { get; private set; } = "unknown";

    private bool Current(Choice choice)
    {
        if (!ReferenceEquals(Volatile.Read(ref _choice), choice) || bindingCurrent?.Invoke() == false) return false;

        var eligible = choice.Plan.Graph.EvaluateSelection(choice.Plan.Facts).Eligible;

        return eligible is [var first, var second] && first == choice.First.Id && second == choice.Second.Id
            && choice.Plan.Inputs.Values.All(static input => input.IsCurrent());
    }

    internal async Task<Callback?> SettleSelectionAsync(int round, ToolExecutionPipeline.ConfirmedNativeRead? receipt,
        bool mayReuse, Func<int, int, CancellationToken, Task<MetamagicSelectorResult>> rank,
        Action<MetamagicSelectorResult> observe, CancellationToken ct, Action? begin = null)
    {
        Choice choice;

        lock (_settlement)
        {
            if (_batch?.Round != round) return null;

            var result = Settle(round, receipt, mayReuse);

            if (_choice is null) return result;

            choice = _choice;
        }

        // Never hold the settlement lock over a filesystem check or a model call.
        MetamagicSelectorResult decision = new("abstain", null, 0, null, null, 0, null);

        try
        {
            begin?.Invoke();

            ct.ThrowIfCancellationRequested();

            if (!Current(choice)) decision = decision with { Outcome = "stale" };
            else if (_harness.Selection == MetamagicSelectionPolicy.Fixed)
                decision = decision with { Outcome = "fixed", Id = "a" };
            else if (_harness.Selection == MetamagicSelectionPolicy.Fast)
                decision = await rank(Lines(choice.First), Lines(choice.Second), ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            bool current = Current(choice) && (decision.Outcome != "selected" || decision.Current?.Invoke() == true);

            lock (_settlement)
            {
                if (!current || !ReferenceEquals(_choice, choice))
                    decision = decision with { Outcome = "stale", Id = null };

                if (!ReferenceEquals(_choice, choice)) return null;

                PlanOutcome = decision.Outcome;

                if (decision.Outcome is not ("selected" or "fixed")) return null;

                if (decision.Id is not ("a" or "b"))
                {
                    decision = decision with { Outcome = "invalid", Id = null };

                    PlanOutcome = decision.Outcome;

                    return null;
                }

                _selectorCurrent = decision.Current;

                return ReserveRead(choice.Batch, choice.Plan, choice.Expected, choice.Receipt,
                    decision.Id == "a" ? choice.First.Id : choice.Second.Id);
            }
        }
        finally
        {
            lock (_settlement)
            {
                if (ReferenceEquals(_choice, choice)) _choice = null;
            }

            observe(ct.IsCancellationRequested ? decision with { Outcome = "cancelled", Id = null } : decision);
        }

        static int Lines(MetamagicPlanNode node) => node.Read.EndLine - node.Read.StartLine + 1;
    }
}
