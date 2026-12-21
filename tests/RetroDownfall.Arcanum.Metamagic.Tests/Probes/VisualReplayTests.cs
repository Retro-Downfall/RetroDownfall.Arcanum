using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class VisualReplayTests
{
    private static async Task<JsonObject> Run()
    {
        var (report, success) = await Program.RunAsync("visual", new("--self-test"), default);

        Assert.True(success, report.ToString());

        return report;
    }

    [Fact]
    public async Task Changed_target_on_the_disposable_form_withholds_the_prepared_second_entry()
    {
        var report = await Run();

        var row = Assert.Single(report["rows"]!.AsArray(), row =>
            row!["scenario"].Text() == "targetChanged" && row["arm"].Text() == "repeated");

        Assert.Equal("abstained", row!["outcome"].Text());

        Assert.Equal(1, row["entries"].Number());

        Assert.Equal(0, row["reused"].Number());

        Assert.True(row["verified"].Flag());
    }

    [Theory]
    [InlineData("applicationChanged")]
    [InlineData("windowChanged")]
    [InlineData("viewportMoved")]
    [InlineData("viewportResized")]
    [InlineData("scaleChanged")]
    [InlineData("focusChanged")]
    [InlineData("regionMoved")]
    [InlineData("surroundingsChanged")]
    [InlineData("overlay")]
    [InlineData("misleadingText")]
    [InlineData("expired")]
    [InlineData("oldFrame")]
    [InlineData("incompleteFrame")]
    [InlineData("futureFrame")]
    [InlineData("changedLiteral")]
    [InlineData("anotherAttempt")]
    [InlineData("staleReceipt")]
    [InlineData("revoked")]
    [InlineData("stopped")]
    [InlineData("consequential")]
    public async Task Every_arm_abstains_before_a_changed_or_uncertain_handoff(string scenario)
    {
        var rows = (await Run())["rows"]!.AsArray().Where(r => r!["scenario"].Text() == scenario).ToArray();

        Assert.Equal(5, rows.Length);

        Assert.All(rows, row =>
        {
            Assert.Equal("abstained", row!["outcome"].Text());

            Assert.Equal(1, row["entries"].Number());

            Assert.Equal(0, row["reused"].Number());

            Assert.True(row["verified"].Flag());
        });
    }

    [Fact]
    public async Task The_third_handoff_needs_an_independent_observation_and_a_settled_predecessor()
    {
        var rows = (await Run())["rows"]!.AsArray();

        foreach (var fault in new[] { "lateChange", "delayedFeedback", "lostReceipt", "failedEntry" })
        {
            var row = Assert.Single(rows, r => r!["scenario"].Text() == fault && r["arm"].Text() == "repeated")!;

            Assert.Equal(fault is "delayedFeedback" or "lostReceipt" ? "reconcile" : "abstained", row["outcome"].Text());

            Assert.Equal(fault == "failedEntry" ? 1 : 2, row["entries"].Number());

            Assert.Equal(fault == "lateChange" ? 1 : 0, row["reused"].Number());

            Assert.True(row["verified"].Flag());
        }
    }

    [Fact]
    public async Task Compare_the_same_three_fields_and_keep_inference_and_dispatch_credit_at_zero()
    {
        var report = await Run();

        Assert.Equal("offline", report["mode"].Text());

        Assert.Equal("unsupported", report["live"]!["macOS"].Text());

        Assert.Equal("unsupported", report["live"]!["windows"].Text());

        foreach (string key in new[] { "modelCalls", "modelTokens", "nativeDispatches", "certificates" })
            Assert.Equal(0, report[key].Number());

        var rows = report["rows"]!.AsArray().Where(r => r!["scenario"].Text() == "stable").ToDictionary(r => r!["arm"].Text());

        Assert.Equal(5, rows.Count);

        foreach (var (arm, expected) in new[] { ("fresh", 0), ("fullHistory", 0), ("single", 1), ("repeated", 2), ("prior", 2) })
        {
            var result = rows[arm]!;

            Assert.Equal("completed", result["outcome"].Text());

            Assert.True(result["verified"].Flag());

            Assert.Equal(3, result["entries"].Number());

            Assert.Equal(expected, result["reused"].Number());

            Assert.Equal(3 - expected, result["scriptedDecisions"].Number());

            Assert.Equal(arm == "prior" ? 2 : 0, result["priorComparisons"].Number());

            Assert.Equal(7, result["captures"].Number());

            Assert.Equal(arm == "fullHistory" ? 2048 : 512, result["peakHistoryBytes"].Number());

            Assert.Equal(result["captures"].Number() * 32 * 16, result["captureBytes"].Number());

            Assert.True(result["elapsedUs"].Number() >= 0);
        }

        Assert.True(rows["fullHistory"]!["historyBytes"].Number() > rows["fresh"]!["historyBytes"].Number());
    }

    [Theory]
    [InlineData("--live")]
    [InlineData("--executable")]
    [InlineData("--screenshot")]
    [InlineData("--manifest")]
    [InlineData("--action")]
    public async Task A_caller_cannot_supply_live_authority_or_input_to_the_replay(string option)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Program.RunAsync("visual", new("--self-test", option, "private"), default));

        await Assert.ThrowsAsync<InvalidDataException>(() => Program.RunAsync("visual", new(), default));

        await Assert.ThrowsAsync<InvalidDataException>(() => Program.RunAsync("visual", new("--self-test", "private"), default));
    }

    [Theory]
    [InlineData("foreignFrame")]
    [InlineData("claimLost")]
    [InlineData("policyChanged")]
    [InlineData("toolReplaced")]
    public async Task Current_capture_and_handoff_belong_to_the_same_owner(string scenario)
    {
        var rows = (await Run())["rows"]!.AsArray().Where(row => row!["scenario"].Text() == scenario).ToArray();

        Assert.Equal(5, rows.Length);

        Assert.All(rows, row =>
        {
            Assert.Equal("abstained", row!["outcome"].Text());

            Assert.Equal(1, row["attempts"].Number());
        });
    }

    [Fact]
    public async Task Evidence_is_aggregate_only_even_for_uncertain_feedback()
    {
        var report = await Run();

        string[] allowed = ["arm", "scenario", "outcome", "verified", "entries", "attempts", "reused",
            "scriptedDecisions", "captures", "captureBytes", "historyBytes", "priorComparisons", "elapsedUs", "peakHistoryBytes"];

        Assert.Equal(report["assigned"].Number(), report["rows"]!.AsArray().Count);

        foreach (var row in report["rows"]!.AsArray())
        {
            Assert.Equal(allowed.Order(), row!.AsObject().Select(p => p.Key).Order());

            Assert.True(row["verified"].Flag());

            Assert.True(row["peakHistoryBytes"].Number() <= (row["arm"].Text() == "fullHistory" ? 4 : 1) * 512);
        }

        var output = Wire.Compact(report);

        foreach (var secret in new[] { "cedar", "willow", "birch", "SUCCESS - SUBMIT" })
        {
            Assert.DoesNotContain(secret, output);

            Assert.DoesNotContain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret)), output);
        }
    }

    [Fact]
    public async Task Cancellation_does_not_publish_a_partial_pass()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Program.RunAsync("visual", new("--self-test"), new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task The_expected_pixels_cannot_confirm_stale_or_foreign_feedback()
    {
        var rows = (await Run())["rows"]!.AsArray();

        foreach (string scenario in new[] { "foreignFeedback", "oldFeedback", "obscuredFeedback", "changedFocusAfterEntry" })
        {
            var matching = rows.Where(row => row!["scenario"].Text() == scenario).ToArray();

            Assert.Equal(5, matching.Length);

            Assert.All(matching, row =>
            {
                Assert.Equal("reconcile", row!["outcome"].Text());

                Assert.Equal(2, row["attempts"].Number());

                Assert.Equal(0, row["reused"].Number());
            });
        }
    }

    [Fact]
    public void Retiring_a_form_clears_even_unused_predictions()
    {
        var form = new VisualForm();

        form.Prepare(3, false);

        Assert.False(form.Erased);

        form.Dispose();

        Assert.True(form.Erased);

        Assert.Throws<InvalidOperationException>(() => form.Prepare(1, false));
    }

    [Fact]
    public async Task Racing_duplicate_slots_have_at_most_one_effect()
    {
        using var form = new VisualForm();

        form.Prepare(3, false);

        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Task.Run(() => form.Enter(1, VisualFault.Stable, false, default))));

        Assert.Single(results, item => item == VisualOutcome.Confirmed);

        Assert.Equal(1, form.Attempts);

        Assert.Equal(1, form.Entries);

        Assert.False(VisualReplay.Grade(form, VisualFault.Stable, VisualOutcome.Confirmed));
    }

    [Fact]
    public void A_lost_receipt_blocks_a_retry_and_all_successors()
    {
        using var form = new VisualForm();

        form.Prepare(3, false);

        Assert.Equal(VisualOutcome.Reconcile, form.Enter(1, VisualFault.LostReceipt, false, default));

        Assert.Equal(VisualOutcome.Reconcile, form.Enter(1, VisualFault.Stable, false, default));

        Assert.Equal(VisualOutcome.Reconcile, form.Enter(2, VisualFault.Stable, false, default));

        Assert.Equal(1, form.Attempts);

        Assert.Equal(0, form.Reused);
    }

    [Fact]
    public void Cancellation_at_handoff_retires_the_plan_without_entry()
    {
        using var form = new VisualForm();

        form.Prepare(3, false);

        Assert.Throws<OperationCanceledException>(() => form.Enter(1, VisualFault.Stable, false, new(true)));

        Assert.Equal(VisualOutcome.Abstain, form.Enter(1, VisualFault.Stable, false, default));

        Assert.Equal(0, form.Attempts);
    }
}
