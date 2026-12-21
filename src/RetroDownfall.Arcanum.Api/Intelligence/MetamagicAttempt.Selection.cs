using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Infrastructure.Mcp;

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

    private int _discoveryRanked;

    internal bool RanksDiscovery => _harness.Manifest?.RanksDiscovery == true;

    // A choice here only changes the next projection. It cannot reserve a callback.
    internal async Task<MetamagicReadPair?> RankDiscoveryAsync(MetamagicReadPair[] pairs,
        Func<int, int, CancellationToken, Task<MetamagicSelectorResult>> rank,
        Action<MetamagicSelectorResult> observe, CancellationToken token)
    {
        if (!RanksDiscovery || pairs is not [var first, var second]) return pairs.FirstOrDefault();

        if (first.Lines == second.Lines || Interlocked.Exchange(ref _discoveryRanked, 1) != 0) return null;

        token.ThrowIfCancellationRequested();

        if (CurrentAccess != MetamagicDisposition.Eligible || bindingCurrent?.Invoke() == false) return null;

        List<NativeReadFileInput> inputs = [];

        foreach (string path in pairs.SelectMany(pair => new[] { pair.First.RelativePath, pair.Second.RelativePath })
            .Distinct(StringComparer.Ordinal))
        {
            if (NativeReadFileInput.TryCapture(workspace, path) is not { } input) return null;

            inputs.Add(input);
        }

        var result = await rank(first.Lines, second.Lines, token).ConfigureAwait(false);

        try
        {
            token.ThrowIfCancellationRequested();

            if (result.Outcome != "selected") return null;

            if (bindingCurrent?.Invoke() == false || result.Current?.Invoke() != true
                || CurrentAccess != MetamagicDisposition.Eligible || !inputs.TrueForAll(input => input.IsCurrent()))
            {
                result = result with { Outcome = "stale", Id = null };

                return null;
            }

            return result.Id switch { "a" => first, "b" => second, _ => null };
        }
        finally
        {
            observe(token.IsCancellationRequested ? result with { Outcome = "cancelled", Id = null } : result);
        }
    }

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
