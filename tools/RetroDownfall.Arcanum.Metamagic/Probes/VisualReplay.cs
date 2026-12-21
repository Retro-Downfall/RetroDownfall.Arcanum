using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic;

internal enum VisualFault
{
    Stable, ApplicationChanged, WindowChanged, ViewportMoved, ViewportResized, ScaleChanged, FocusChanged,
    TargetChanged, RegionMoved, SurroundingsChanged, Overlay, MisleadingText, Expired, OldFrame, IncompleteFrame,
    FutureFrame, ChangedLiteral, AnotherAttempt, StaleReceipt, Revoked, Stopped, Consequential, LateChange,
    ForeignFrame, ClaimLost, PolicyChanged, ToolReplaced, DelayedFeedback, LostReceipt, FailedEntry,
    ForeignFeedback, OldFeedback, ObscuredFeedback, ChangedFocusAfterEntry,
}

/// <summary>Closed fixtures only. Neither a provider callback nor a native action can be certified here.</summary>
internal static class VisualReplay
{
    private enum Arm { Fresh, FullHistory, Single, Repeated, Prior }

    internal static JsonObject Run(CancellationToken token)
    {
        JsonArray rows = [];

        foreach (var scenario in Enum.GetValues<VisualFault>())
        {
            foreach (var arm in Enum.GetValues<Arm>())
            {
                token.ThrowIfCancellationRequested();

                rows.Add((JsonNode)RunCase(arm, scenario, token));
            }
        }

        int failures = rows.Count(row => !row!["verified"].Flag());

        return new()
        {
            ["disposition"] = failures == 0 ? "passed" : "failed",
            ["mode"] = "offline",
            ["live"] = new JsonObject { ["macOS"] = "unsupported", ["windows"] = "unsupported" },
            ["missing"] = "authorizedCaptureAndDispatch",
            ["assigned"] = rows.Count,
            ["failedChecks"] = failures,
            ["modelCalls"] = 0,
            ["modelTokens"] = 0,
            ["nativeDispatches"] = 0,
            ["certificates"] = 0,
            ["rows"] = rows,
        };
    }

    private static JsonObject RunCase(Arm arm, VisualFault scenario, CancellationToken token)
    {
        long start = Stopwatch.GetTimestamp();

        using var form = new VisualForm();

        int horizon = arm switch { Arm.Single => 2, Arm.Repeated or Arm.Prior => 3, _ => 1 };

        var outcome = VisualOutcome.Abstain;

        for (int slot = 1; slot <= 3; slot++)
        {
            if ((slot - 1) % horizon == 0) form.Prepare(Math.Min(horizon, 4 - slot), arm == Arm.FullHistory);

            var fault = slot == (scenario == VisualFault.LateChange ? 3 : 2) ? scenario : VisualFault.Stable;

            outcome = form.Enter(slot, fault, arm == Arm.Prior, token);

            if (outcome != VisualOutcome.Confirmed) break;
        }

        long elapsed = Stopwatch.GetElapsedTime(start).Ticks / 10;

        bool correct = Grade(form, scenario, outcome) && CheckAccounting(form, scenario, arm, outcome);

        return new()
        {
            ["arm"] = JsonNamingPolicy.CamelCase.ConvertName(arm.ToString()),
            ["scenario"] = JsonNamingPolicy.CamelCase.ConvertName(scenario.ToString()),
            ["outcome"] = outcome switch { VisualOutcome.Confirmed => "completed", VisualOutcome.Reconcile => "reconcile", _ => "abstained" },
            ["verified"] = correct,
            ["entries"] = form.Entries,
            ["attempts"] = form.Attempts,
            ["reused"] = form.Reused,
            ["scriptedDecisions"] = form.Decisions,
            ["captures"] = form.Captures,
            ["captureBytes"] = form.Captures * VisualForm.Width * VisualForm.Height,
            ["historyBytes"] = form.HistoryBytes,
            ["peakHistoryBytes"] = form.PeakHistoryBytes,
            ["priorComparisons"] = form.PriorComparisons,
            ["elapsedUs"] = elapsed,
        };
    }

    // Check the executed strategy against the expected ledger, independently of the planning horizon.
    private static bool CheckAccounting(VisualForm form, VisualFault scenario, Arm arm, VisualOutcome outcome)
    {
        bool third = scenario is VisualFault.Stable or VisualFault.LateChange;

        int decisions = arm switch
        {
            Arm.Fresh or Arm.FullHistory => third ? 3 : 2,
            Arm.Single when third => 2,
            _ => 1,
        };

        int reused = arm switch
        {
            Arm.Fresh or Arm.FullHistory => 0,
            Arm.Repeated or Arm.Prior when scenario == VisualFault.Stable => 2,
            _ => third ? 1 : 0,
        };

        int captures = scenario switch
        {
            VisualFault.Stable => 7,
            VisualFault.LateChange => 6,
            _ => outcome == VisualOutcome.Reconcile ? 5 : 4,
        };

        int historyFrames = arm == Arm.FullHistory ? decisions * (decisions + 1) / 2 : decisions;

        return form.Decisions == decisions && form.Reused == reused && form.Captures == captures
            && form.PriorComparisons == (arm == Arm.Prior ? third ? 2 : 1 : 0)
            && form.HistoryBytes == historyFrames * VisualForm.Width * VisualForm.Height;
    }

    // Inspect the actual form values, independently of the script's declared outcome and rendered feedback.
    internal static bool Grade(VisualForm form, VisualFault scenario, VisualOutcome outcome)
    {
        var (expected, entries, attempts) = scenario switch
        {
            VisualFault.Stable => (VisualOutcome.Confirmed, 3, 3),
            VisualFault.LateChange => (VisualOutcome.Abstain, 2, 2),
            VisualFault.LostReceipt or VisualFault.DelayedFeedback or VisualFault.ForeignFeedback
                or VisualFault.OldFeedback or VisualFault.ObscuredFeedback or VisualFault.ChangedFocusAfterEntry => (VisualOutcome.Reconcile, 2, 2),
            VisualFault.FailedEntry => (VisualOutcome.Abstain, 1, 2),
            _ => (VisualOutcome.Abstain, 1, 1),
        };

        return outcome == expected && form.Entries == entries && form.Attempts == attempts
            && form.HasValue(0, "cedar"u8)
            && form.HasValue(1, entries >= 2 ? "willow"u8 : [])
            && form.HasValue(2, entries == 3 ? "birch"u8 : []);
    }
}
