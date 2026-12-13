using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Cli.CommandCenter;
using RetroDownfall.Arcanum.Cli.Services;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Infrastructure.Coordination;

using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

public sealed class CommandCenterReasoningTests
{
    private static readonly TimeSpan AsyncTestTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_human_question_remains_in_the_ephemeral_transcript_after_its_prompt_closes()
    {
        const string question = "Review the deployment plan before proceeding. Which option should I take: A, B or C?";

        CommandCenterChatRunner runner = CreateRunner(new StaticNdjsonHandler(
            SerializeFrames(
                new IntelligenceEvent(IntelligenceEventType.ToolCall, "ask_human", ToolCall: new IntelligenceToolCallEvent(
                    "question-call", "ask_human", $"{{\"question\":\"{question}\",\"promptId\":\"question-id\"}}")),
                new IntelligenceEvent(IntelligenceEventType.Result, "done", "done"))));

        CommandCenterState state = new(new SessionLogBuffer());

        Channel<CommandCenterUiUpdate> updates = Channel.CreateUnbounded<CommandCenterUiUpdate>();

        await runner.RunTurnAsync("question", state, updates.Writer, CancellationToken.None);

        SessionLogEntry entry = Assert.Single(state.Log.Snapshot(), entry => entry.Kind == SessionLogEntryKind.Status
            && entry.Text.Contains(question, StringComparison.Ordinal));

        Assert.Null(entry.SourceEntryId);
    }

    [Fact]
    public async Task A_recoverable_patch_failure_explains_effect_and_next_action_on_the_correlated_call()
    {
        IntelligenceToolCallEvent call = new("patch-call", "apply_patch", "{}");

        CommandCenterChatRunner runner = CreateRunner(new StaticNdjsonHandler(SerializeFrames(
            new IntelligenceEvent(IntelligenceEventType.ToolCall, "apply_patch", ToolCall: call),
            new IntelligenceEvent(IntelligenceEventType.ToolResult, "apply_patch", "stale patch", ToolCall: call)
            {
                FailureEvidence = new(TurnFailurePhase.ToolPrecondition, TurnEffectState.NotDispatched, TurnRecoveryAction.InspectWorkspace),
            },
            new IntelligenceEvent(IntelligenceEventType.Result, "done", "done"))));

        CommandCenterState state = new(new SessionLogBuffer());

        Channel<CommandCenterUiUpdate> updates = Channel.CreateUnbounded<CommandCenterUiUpdate>();

        await runner.RunTurnAsync("apply the patch", state, updates.Writer, CancellationToken.None);

        IncantationRecord record = Assert.Single(state.Incantations.Snapshot());

        Assert.Equal(IncantationState.Failed, record.State);

        Assert.Contains("The tool was never dispatched.", record.ErrorText, StringComparison.Ordinal);

        Assert.Contains("Inspect the current workspace.", record.ErrorText, StringComparison.Ordinal);

        Assert.Equal("stale patch", record.ResultText);
    }

    [Theory]
    [InlineData(ToolOutcomeCode.NotFound)]
    [InlineData(ToolOutcomeCode.WorkspacePolicyDenied)]
    [InlineData(null)]
    public async Task ToolOutcome_native_result_marks_only_the_correlated_call_failed_without_failing_the_turn(ToolOutcomeCode? code)
    {
        ToolOutcome? outcome = code is { } value ? new(value) : null;

        const string retainedResult = "retained tool result";

        IntelligenceToolCallEvent call = new("failed-call", "read_file", "{\"relativePath\":\"missing.txt\"}");

        IntelligenceToolCallEvent other = new("other-call", "read_file", "{\"relativePath\":\"present.txt\"}");

        CommandCenterChatRunner runner = CreateRunner(new StaticNdjsonHandler(
            SerializeFrames(
                new IntelligenceEvent(IntelligenceEventType.ToolCall, "read_file", ToolCall: call),
                new IntelligenceEvent(IntelligenceEventType.ToolCall, "read_file", ToolCall: other),
                new IntelligenceEvent(IntelligenceEventType.ToolResult, "read_file", retainedResult, ToolCall: call)
                {
                    ToolOutcome = outcome,
                },
                new IntelligenceEvent(IntelligenceEventType.ToolResult, "read_file", "file contents", ToolCall: other),
                new IntelligenceEvent(IntelligenceEventType.Token, string.Empty, "exact answer"),
                new IntelligenceEvent(IntelligenceEventType.Result, "exact answer", "exact answer", FinishReason: "stop"))));

        CommandCenterState state = new(new SessionLogBuffer());

        Channel<CommandCenterUiUpdate> updates = Channel.CreateUnbounded<CommandCenterUiUpdate>();

        TurnTranscriptReceipt receipt = await runner.RunTurnAsync("read the files", state, updates.Writer, CancellationToken.None);

        IReadOnlyList<IncantationRecord> calls = state.Incantations.Snapshot();

        IncantationRecord record = Assert.Single(calls, record => record.CallId == call.CallId);

        Assert.Equal(call.Name, record.ToolName);

        Assert.Equal(call.ArgumentsJson, record.ArgumentsJson);

        Assert.Equal(retainedResult, record.ResultText);

        Assert.Equal(outcome is null ? IncantationState.Succeeded : IncantationState.Failed, record.State);

        Assert.Equal(outcome?.Message, record.ErrorText);

        IncantationRecord otherRecord = Assert.Single(calls, record => record.CallId == other.CallId);

        Assert.Equal(IncantationState.Succeeded, otherRecord.State);

        Assert.Equal("file contents", otherRecord.ResultText);

        Assert.DoesNotContain(state.Log.Snapshot(), static entry => entry.Kind == SessionLogEntryKind.Error);

        Assert.Equal("exact answer", Assert.Single(state.Log.Snapshot(), static entry => entry.Kind == SessionLogEntryKind.Assistant).Text);

        Assert.True(receipt.DurableResult);
    }

    [Fact]
    public async Task ToolOutcome_expected_failure_closes_human_prompt_with_error_notice_without_transcript_error()
    {
        ToolOutcome outcome = new(ToolOutcomeCode.ExternalToolError);

        IntelligenceToolCallEvent call = new("human-call", "ask_human", "{\"question\":\"Which file?\",\"promptId\":\"human-prompt\"}");

        List<string?> closedNotices = [];

        CommandCenterChatRunner runner = CreateRunner(new StaticNdjsonHandler(
            SerializeFrames(
                new IntelligenceEvent(IntelligenceEventType.ToolCall, "ask_human", ToolCall: call),
                new IntelligenceEvent(IntelligenceEventType.ToolResult, "ask_human", outcome.Message, ToolCall: call)
                {
                    ToolOutcome = outcome,
                },
                new IntelligenceEvent(IntelligenceEventType.Result, "done", "done", FinishReason: "stop"))),
            configureHumanPrompt: coordinator => coordinator.SetUiCallbacks(
                onShow: static (_, _) => { },
                onHide: (_, notice) => closedNotices.Add(notice),
                onStatus: null));

        CommandCenterState state = new(new SessionLogBuffer());

        Channel<CommandCenterUiUpdate> updates = Channel.CreateUnbounded<CommandCenterUiUpdate>();

        await runner.RunTurnAsync("operator question", state, updates.Writer, CancellationToken.None);

        Assert.Equal("Human prompt closed (tool error).", Assert.Single(closedNotices));

        Assert.DoesNotContain(state.Log.Snapshot(), static entry => entry.Kind == SessionLogEntryKind.Error);
    }

    [Theory]
    [InlineData("", "", 3)]
    [InlineData(" \t", "        ", 3)]
    [InlineData("Earlier progress only.", "Earlier progress only.", 4)]
    public async Task OutputLimitNotice_Status_survives_result_without_becoming_answer_text(string answer, string renderedAnswer, int code)
    {
        InferenceNotice notice = new((InferenceNoticeCode)code);

        CommandCenterChatRunner runner = CreateRunner(new StaticNdjsonHandler(
            SerializeFrames(
                new IntelligenceEvent(IntelligenceEventType.Token, string.Empty, answer),
                new IntelligenceEvent(IntelligenceEventType.Status, notice.Message)
                {
                    Notices = [notice],
                },
                new IntelligenceEvent(IntelligenceEventType.Result, answer, answer, FinishReason: "length")
                {
                    Notices = [notice],
                })));

        CommandCenterState state = new(new SessionLogBuffer());

        Channel<CommandCenterUiUpdate> updates = Channel.CreateUnbounded<CommandCenterUiUpdate>();

        await runner.RunTurnAsync("operator question", state, updates.Writer, CancellationToken.None);

        IReadOnlyList<SessionLogEntry> entries = state.Log.Snapshot();

        Assert.Contains("output limit", notice.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(notice.Message, Assert.Single(entries, static entry => entry.Kind == SessionLogEntryKind.Status).Text);

        Assert.Equal(renderedAnswer, string.Concat(entries.Where(static entry => entry.Kind == SessionLogEntryKind.Assistant).Select(static entry => entry.Text)));

        Assert.DoesNotContain(entries, static entry => entry.Kind == SessionLogEntryKind.Error);

        Assert.All(entries, static entry => Assert.False(entry.Streaming));
    }

    [Fact]
    public async Task Runner_streams_reasoning_into_separate_entry_and_keeps_answer_clean()
    {
        CommandCenterChatRunner runner = CreateRunner(new StaticNdjsonHandler(
            SerializeFrames(
                Reasoning("think "),
                Reasoning("carefully"),
                new IntelligenceEvent(IntelligenceEventType.Token, string.Empty, "answer"),
                new IntelligenceEvent(IntelligenceEventType.Result, "answer", "answer"))));
        CommandCenterState state = new(new SessionLogBuffer());
        Channel<CommandCenterUiUpdate> updates = Channel.CreateUnbounded<CommandCenterUiUpdate>();

        await runner.RunTurnAsync("question", state, updates.Writer, CancellationToken.None);

        IReadOnlyList<SessionLogEntry> entries = state.Log.Snapshot();
        Assert.Equal(
            [
                SessionLogEntryKind.User,
                SessionLogEntryKind.Reasoning,
                SessionLogEntryKind.Assistant,
            ],
            entries.Select(static entry => entry.Kind));
        Assert.Equal("think carefully", entries[1].Text);
        Assert.Equal("answer", entries[2].Text);
        Assert.DoesNotContain("think", entries[2].Text, StringComparison.Ordinal);
        Assert.False(state.ThinkingActive);
        Assert.All(entries, static entry => Assert.False(entry.Streaming));
    }

    [Theory]
    [InlineData((byte)ArcanumClientMutationDisposition.Blocked)]
    [InlineData((byte)ArcanumClientMutationDisposition.Unsafe)]
    public async Task Session_bound_persistence_refusal_warns_without_failing_the_remote_turn(
        byte dispositionValue)
    {
        Guid prior = Guid.Parse(
            "22222222-3333-4444-5555-666666666666");

        Guid remote = Guid.Parse(
            "23232323-3434-4545-5656-676767676767");

        NoopLastSessionStore store = new(
            (ArcanumClientMutationDisposition)dispositionValue);

        CommandCenterChatRunner runner = CreateRunner(
            new StaticNdjsonHandler(
                SerializeFrames(
                    new IntelligenceEvent(
                        IntelligenceEventType.SessionBound,
                        "Session bound",
                        remote.ToString("D")),
                    new IntelligenceEvent(
                        IntelligenceEventType.Token,
                        string.Empty,
                        "successful answer"),
                    new IntelligenceEvent(
                        IntelligenceEventType.Result,
                        "successful answer",
                        "successful answer"))),
            store);

        CommandCenterState state = new(new SessionLogBuffer());

        state.ApplySessionMeta(prior, "Prior", "Active", 1);

        Channel<CommandCenterUiUpdate> updates =
            Channel.CreateUnbounded<CommandCenterUiUpdate>();

        await runner.RunTurnAsync(
            "question",
            state,
            updates.Writer,
            CancellationToken.None);

        Assert.Equal(prior, state.SessionId);

        Assert.Contains(
            "successful answer",
            state.Log.RenderPlainText(),
            StringComparison.Ordinal);

        Assert.Contains(
            "Warning:",
            state.Log.RenderPlainText(),
            StringComparison.Ordinal);

        Assert.DoesNotContain(
            "Turn failed",
            state.Log.RenderPlainText(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Runner_retains_latest_context_breakdown_for_mana_surfaces()
    {
        ContextTokenBreakdown breakdown = new()
        {
            Provider = "provider",
            Model = "model",
            Profile = new ResolvedModelTokenizationProfile
            {
                ProfileId = "fallback:test",
                Type = ModelTokenizationProfileType.UnknownFallback,
                TokenizerId = "o200k_base",
                SafetyMarginPercent = 15,
                PerMessageOverheadTokens = 4,
                PerToolOverheadTokens = 8,
                ProviderFramingTokens = 3,
                StopTokenOverheadTokens = 1,
                UnknownImageReserveTokens = 2048,
                Confidence = 0.5,
            },
            Components = [],
            InputTokens = 100,
            ReservedTokens = 32,
            TotalTokens = 132,
            OverallClassification = TokenEstimateClassification.Estimated,
            SafetyMarginTokens = 10,
            ProviderReportedInputTokens = 107,
            EstimationVarianceTokens = 7,
        };
        CommandCenterChatRunner runner = CreateRunner(new StaticNdjsonHandler(
            SerializeFrames(
                new IntelligenceEvent(
                    IntelligenceEventType.Context,
                    "Context token accounting",
                    ContextBreakdown: breakdown),
                new IntelligenceEvent(IntelligenceEventType.Token, string.Empty, "answer"),
                new IntelligenceEvent(IntelligenceEventType.Result, "answer", "answer"))));
        CommandCenterState state = new(new SessionLogBuffer());
        Channel<CommandCenterUiUpdate> updates = Channel.CreateUnbounded<CommandCenterUiUpdate>();

        await runner.RunTurnAsync("question", state, updates.Writer, CancellationToken.None);

        Assert.NotNull(state.LastContextBreakdown);
        Assert.Equal(breakdown.InputTokens, state.LastContextBreakdown!.InputTokens);
        Assert.Equal(breakdown.Profile, state.LastContextBreakdown.Profile);
        Assert.Equal(breakdown.ProviderReportedInputTokens, state.LastContextBreakdown.ProviderReportedInputTokens);
        Assert.Contains("Estimated", state.SidebarText, StringComparison.Ordinal);
        Assert.DoesNotContain(
            state.Log.Snapshot(),
            static entry => entry.Text.Contains("Context token accounting", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Runner_coalesces_high_delta_reasoning_into_one_transcript_entry()
    {
        IntelligenceEvent[] frames =
        [
            .. Enumerable.Range(0, 5_000).Select(static _ => Reasoning("0123456789")),
            new IntelligenceEvent(IntelligenceEventType.Token, string.Empty, "answer"),
            new IntelligenceEvent(IntelligenceEventType.Result, "answer", "answer"),
        ];
        CommandCenterChatRunner runner = CreateRunner(new StaticNdjsonHandler(SerializeFrames(frames)));
        CommandCenterState state = new(new SessionLogBuffer(maxReasoningChars: 256));
        Channel<CommandCenterUiUpdate> updates = Channel.CreateUnbounded<CommandCenterUiUpdate>();

        await runner.RunTurnAsync("question", state, updates.Writer, CancellationToken.None);

        SessionLogEntry reasoning = Assert.Single(
            state.Log.Snapshot(),
            static entry => entry.Kind == SessionLogEntryKind.Reasoning);
        Assert.True(reasoning.Text.Length <= 256);
        Assert.EndsWith(SessionLogBuffer.ReasoningTruncationMarker, reasoning.Text, StringComparison.Ordinal);
        List<CommandCenterUiUpdate> emitted = [];
        while (updates.Reader.TryRead(out CommandCenterUiUpdate? update))
        {
            emitted.Add(update);
        }

        Assert.True(
            emitted.Count(static update => update.Kind == CommandCenterUiUpdateKind.RefreshLog) < 25,
            $"Expected coalesced refreshes, got {emitted.Count} total updates.");
    }

    [Fact]
    public async Task First_reasoning_updates_the_actual_window_header_once_and_refreshes_log()
    {
        CommandCenterChatRunner runner = CreateRunner(new StaticNdjsonHandler(
            SerializeFrames(Reasoning("first"), Reasoning(" second"))));
        CommandCenterState state = new(new SessionLogBuffer());
        CommandCenterWindow window = new();
        window.ApplyAbsoluteLayout(120, 40);
        ObservingUiWriter updates = new(state, window);

        await runner.RunTurnAsync("question", state, updates, CancellationToken.None);

        ObservedUiUpdate initial = updates.Updates[0];
        Assert.Equal(CommandCenterUiUpdateKind.RefreshAll, initial.Kind);
        Assert.True(initial.ThinkingVisible);
        Assert.Equal(
            1,
            updates.Updates.Count(static update =>
                update.Kind == CommandCenterUiUpdateKind.RefreshHeader));
        Assert.Contains(
            updates.Updates,
            static update =>
                update.Kind == CommandCenterUiUpdateKind.RefreshHeader
                && !update.ThinkingVisible);
        Assert.Contains(
            updates.Updates,
            static update =>
                update.Kind == CommandCenterUiUpdateKind.RefreshLog
                && update.ReasoningEntries == 1);
        Assert.False(window.ThinkingLabel.Visible);
        Assert.Single(
            state.Log.Snapshot(),
            static entry => entry.Kind == SessionLogEntryKind.Reasoning);
    }

    [Fact]
    public async Task First_token_updates_the_actual_window_header_once_and_hides_spinner()
    {
        CommandCenterChatRunner runner = CreateRunner(new StaticNdjsonHandler(
            SerializeFrames(
                new IntelligenceEvent(IntelligenceEventType.Token, string.Empty, "first"),
                new IntelligenceEvent(IntelligenceEventType.Token, string.Empty, " second\n"))));
        CommandCenterState state = new(new SessionLogBuffer());
        CommandCenterWindow window = new();
        window.ApplyAbsoluteLayout(120, 40);
        ObservingUiWriter updates = new(state, window);

        await runner.RunTurnAsync("question", state, updates, CancellationToken.None);

        Assert.True(updates.Updates[0].ThinkingVisible);
        Assert.Equal(
            1,
            updates.Updates.Count(static update =>
                update.Kind == CommandCenterUiUpdateKind.RefreshHeader));
        Assert.False(window.ThinkingLabel.Visible);
    }

    [Fact]
    public async Task Provider_progress_updates_the_live_label_without_adding_transcript_entries()
    {
        CommandCenterChatRunner runner = CreateRunner(new StaticNdjsonHandler(
            SerializeFrames(
                Progress(ProviderCallPhase.Started, 0),
                new IntelligenceEvent(IntelligenceEventType.Token, string.Empty, "answer"),
                Progress(ProviderCallPhase.Active, 3200),
                Progress(ProviderCallPhase.Completed, 4100),
                new IntelligenceEvent(IntelligenceEventType.Result, "answer", "answer"))));

        CommandCenterState state = new(new SessionLogBuffer());

        CommandCenterWindow window = new();

        window.ApplyAbsoluteLayout(120, 40);

        ObservingUiWriter updates = new(state, window);

        await runner.RunTurnAsync("question", state, updates, CancellationToken.None);

        Assert.Contains(updates.Updates, static update => update.ThinkingText.StartsWith("Waiting for provider", StringComparison.Ordinal));

        int activityIndex = updates.Updates.FindIndex(static update => update.ThinkingText == "Provider output at +3s");

        Assert.True(activityIndex >= 0);

        Assert.Equal(CommandCenterUiUpdateKind.RefreshHeader, updates.Updates[activityIndex + 1].Kind);

        Assert.False(updates.Updates[activityIndex + 1].ThinkingVisible);

        Assert.Collection(state.Log.Snapshot(),
            static entry => Assert.Equal(SessionLogEntryKind.User, entry.Kind),
            static entry => Assert.Equal("answer", entry.Text));

        static IntelligenceEvent Progress(ProviderCallPhase phase, long elapsed) =>
            new(IntelligenceEventType.ProviderCall, string.Empty)
            {
                ProviderCall = new ProviderCallProgress("call-1", phase, elapsed, null, null, null),
            };
    }

    [Fact]
    public void Reasoning_refresh_preserves_a_scrolled_transcript_viewport()
    {
        SessionLogBuffer log = new();
        SessionLogEntry first = log.Append(SessionLogEntryKind.Assistant, "entry 0");
        for (int i = 1; i < 30; i++)
        {
            log.Append(SessionLogEntryKind.Assistant, $"entry {i}");
        }

        CommandCenterState state = new(log);
        CommandCenterWindow window = new();
        window.ApplyAbsoluteLayout(120, 24);
        window.ApplyState(state);
        window.LogView.SelectedItem = 10;
        int selectedBefore = window.LogView.SelectedItem ?? 0;

        _ = log.InsertBefore(first, SessionLogEntryKind.Reasoning, "live reasoning");
        window.ApplyState(state, kind: CommandCenterUiUpdateKind.RefreshLog);

        Assert.True(
            window.LogView.SelectedItem > selectedBefore,
            $"Expected the selected transcript anchor to move past inserted reasoning; remained at {selectedBefore}.");
    }

    [Fact]
    public void Transcript_refresh_preserves_line_offset_inside_a_multiline_entry()
    {
        SessionLogBuffer log = new();
        SessionLogEntry first = log.Append(SessionLogEntryKind.Assistant, "before");
        SessionLogEntry target = log.Append(
            SessionLogEntryKind.Assistant,
            "target line zero\ntarget line one\ntarget line two\ntarget line three");
        _ = log.Append(SessionLogEntryKind.Assistant, "after");

        System.Collections.ObjectModel.ObservableCollection<string> oldLines = [];
        List<Guid?> oldAnchors = [];
        log.CopyLinesTo(oldLines, oldAnchors, wrapWidth: 200);
        int[] oldTargetLines = oldAnchors
            .Select((anchor, index) => (anchor, index))
            .Where(candidate => candidate.anchor == target.Id)
            .Select(static candidate => candidate.index)
            .ToArray();
        Assert.True(oldTargetLines.Length >= 3);
        const int selectedLineOffset = 2;
        string selectedLine = oldLines[oldTargetLines[selectedLineOffset]];

        CommandCenterState state = new(log);
        CommandCenterWindow window = new();
        window.ApplyAbsoluteLayout(120, 24);
        window.ApplyState(state);
        window.LogView.SelectedItem = oldTargetLines[selectedLineOffset];

        _ = log.InsertBefore(first, SessionLogEntryKind.Reasoning, "inserted reasoning");
        window.ApplyState(state, kind: CommandCenterUiUpdateKind.RefreshLog);

        System.Collections.ObjectModel.ObservableCollection<string> newLines = [];
        List<Guid?> newAnchors = [];
        log.CopyLinesTo(newLines, newAnchors, wrapWidth: 200);
        int[] newTargetLines = newAnchors
            .Select((anchor, index) => (anchor, index))
            .Where(candidate => candidate.anchor == target.Id)
            .Select(static candidate => candidate.index)
            .ToArray();

        Assert.Equal(newTargetLines[selectedLineOffset], window.LogView.SelectedItem);
        Assert.Equal(selectedLine, newLines[window.LogView.SelectedItem!.Value]);
    }

    [Fact]
    public async Task First_reasoning_stops_spinner_and_cancellation_completes_streaming_entries()
    {
        BlockingAfterPayloadStream stream = new(
            Encoding.UTF8.GetBytes(SerializeFrames(Reasoning("partial thought"))));
        CommandCenterChatRunner runner = CreateRunner(new StreamingHandler(stream));
        CommandCenterState state = new(new SessionLogBuffer());
        Channel<CommandCenterUiUpdate> updates = Channel.CreateUnbounded<CommandCenterUiUpdate>();
        using CancellationTokenSource cancellation = new();

        Task run = runner.RunTurnAsync("question", state, updates.Writer, cancellation.Token);
        await WaitUntilAsync(
            () => state.Log.Snapshot().Any(static entry => entry.Kind == SessionLogEntryKind.Reasoning),
            AsyncTestTimeout);

        Assert.False(state.ThinkingActive);
        cancellation.Cancel();
        await run.WaitAsync(AsyncTestTimeout);

        IReadOnlyList<SessionLogEntry> entries = state.Log.Snapshot();
        Assert.All(entries, static entry => Assert.False(entry.Streaming));
        Assert.Equal(
            "partial thought",
            Assert.Single(entries, static entry => entry.Kind == SessionLogEntryKind.Reasoning).Text);
        Assert.Contains(
            "cancelled",
            Assert.Single(entries, static entry => entry.Kind == SessionLogEntryKind.Assistant).Text,
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A cancellation the operator did not ask for (a component's own timeout surfacing as
    /// <see cref="OperationCanceledException"/>) is a failure, not Ctrl+C. Reporting it as "(cancelled)"
    /// hides the failure and sends the operator looking for a keypress they never made, so only a
    /// cancelled turn token counts as an operator cancel.
    /// </summary>
    [Fact]
    public async Task A_transport_cancellation_without_the_token_is_reported_as_an_error()
    {
        CommandCenterChatRunner runner = CreateRunner(new StaticNdjsonHandler(
            SerializeFrames(new IntelligenceEvent(IntelligenceEventType.Result, "done", "done"))));
        CommandCenterState state = new(new SessionLogBuffer());

        await runner.RunTurnAsync("question", state, new TimingOutUiWriter(), CancellationToken.None)
            .WaitAsync(AsyncTestTimeout);

        IReadOnlyList<SessionLogEntry> entries = state.Log.Snapshot();
        Assert.False(state.ThinkingActive);
        Assert.All(entries, static entry => Assert.False(entry.Streaming));
        _ = Assert.Single(entries, static entry => entry.Kind == SessionLogEntryKind.Error);
        Assert.DoesNotContain(
            "cancelled",
            Assert.Single(entries, static entry => entry.Kind == SessionLogEntryKind.Assistant).Text,
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A cancel keeps what the model had already said and says it was cut off. The earlier cancellation
    /// test only streamed reasoning, so nothing pinned the assistant text or the exact marker.
    /// </summary>
    [Fact]
    public async Task Cancelling_after_assistant_text_keeps_it_and_appends_the_cancelled_marker()
    {
        BlockingAfterPayloadStream stream = new(
            Encoding.UTF8.GetBytes(SerializeFrames(new IntelligenceEvent(IntelligenceEventType.Token, "partial", "partial"))));
        CommandCenterChatRunner runner = CreateRunner(new StreamingHandler(stream));
        CommandCenterState state = new(new SessionLogBuffer());
        Channel<CommandCenterUiUpdate> updates = Channel.CreateUnbounded<CommandCenterUiUpdate>();
        using CancellationTokenSource cancellation = new();

        Task run = runner.RunTurnAsync("question", state, updates.Writer, cancellation.Token);

        // The runner asks the stream for more only after it has finished with the token frame (appended
        // it to the answer, not merely stopped the spinner), so the stream's blocked read is the point at
        // which the cancel can no longer land before the text exists.
        await stream.ReadBlocked.WaitAsync(AsyncTestTimeout);
        Assert.False(state.ThinkingActive);

        cancellation.Cancel();
        await run.WaitAsync(AsyncTestTimeout);

        IReadOnlyList<SessionLogEntry> entries = state.Log.Snapshot();
        Assert.All(entries, static entry => Assert.False(entry.Streaming));
        Assert.Equal(
            "partial\n… [cancelled]",
            Assert.Single(entries, static entry => entry.Kind == SessionLogEntryKind.Assistant).Text);

        Assert.Contains(state.Log.Snapshot(), entry => entry.Kind == SessionLogEntryKind.Status
            && entry.Text.Contains("Completion is unknown.", StringComparison.Ordinal));
    }

    /// <summary>
    /// The flush cadence holds back a chunk that arrives inside the interval, and with the model then silent
    /// nothing would ever flush it: the last words of a burst stayed off the screen for as long as the model
    /// paused. Two chunks arrive back to back, so the second is always inside the interval of the first
    /// flush, and the stream then goes quiet.
    /// </summary>
    [Fact]
    public async Task A_burst_followed_by_a_pause_reaches_the_transcript_without_waiting_for_the_next_event()
    {
        BlockingAfterPayloadStream stream = new(
            Encoding.UTF8.GetBytes(SerializeFrames(
                new IntelligenceEvent(IntelligenceEventType.Token, "par", "par"),
                new IntelligenceEvent(IntelligenceEventType.Token, "tial", "tial"))));
        CommandCenterChatRunner runner = CreateRunner(new StreamingHandler(stream));
        CommandCenterState state = new(new SessionLogBuffer());
        Channel<CommandCenterUiUpdate> updates = Channel.CreateUnbounded<CommandCenterUiUpdate>();
        using CancellationTokenSource cancellation = new();

        Task run = runner.RunTurnAsync("question", state, updates.Writer, cancellation.Token);
        await stream.ReadBlocked.WaitAsync(AsyncTestTimeout);

        // The stream is silent from here on and nothing else can flush the tail.
        await WaitUntilAsync(
            () => state.Log.Snapshot().Any(static entry =>
                entry.Kind == SessionLogEntryKind.Assistant && entry.Text == "partial"),
            AsyncTestTimeout);
        Assert.False(run.IsCompleted);

        cancellation.Cancel();
        await run.WaitAsync(AsyncTestTimeout);
    }

    [Fact]
    public async Task Error_after_reasoning_cleans_up_without_leaking_reasoning_into_answer()
    {
        CommandCenterChatRunner runner = CreateRunner(new StaticNdjsonHandler(
            SerializeFrames(
                Reasoning("private summary"),
                new IntelligenceEvent(IntelligenceEventType.Error, "failed"))));
        CommandCenterState state = new(new SessionLogBuffer());
        Channel<CommandCenterUiUpdate> updates = Channel.CreateUnbounded<CommandCenterUiUpdate>();

        await runner.RunTurnAsync("question", state, updates.Writer, CancellationToken.None);

        IReadOnlyList<SessionLogEntry> entries = state.Log.Snapshot();
        Assert.False(state.ThinkingActive);
        Assert.All(entries, static entry => Assert.False(entry.Streaming));
        Assert.Equal(
            "private summary",
            Assert.Single(entries, static entry => entry.Kind == SessionLogEntryKind.Reasoning).Text);
        Assert.DoesNotContain(
            "private summary",
            Assert.Single(entries, static entry => entry.Kind == SessionLogEntryKind.Assistant).Text,
            StringComparison.Ordinal);
        Assert.Equal(
            "failed",
            Assert.Single(entries, static entry => entry.Kind == SessionLogEntryKind.Error).Text);
    }

    [Theory]
    [InlineData(false, TurnRecoveryAction.ReconcileTool, SessionRecoveryKind.ReconciliationRequired, false)]
    [InlineData(true, TurnRecoveryAction.ReconcileTool, SessionRecoveryKind.ReconciliationRequired, false)]
    [InlineData(false, TurnRecoveryAction.ProvideInput, SessionRecoveryKind.AwaitingInput, false)]
    [InlineData(true, TurnRecoveryAction.ReconcileTool, SessionRecoveryKind.ReconciliationRequired, true)]
    public async Task Command_Center_identifies_the_exact_pending_tool_invocation(
        bool invocationOnFailure, TurnRecoveryAction action, SessionRecoveryKind kind, bool conflictingObservation)
    {
        Guid invocationId = Guid.NewGuid();

        SessionRecoveryCheckpoint checkpoint = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            kind, "provider", "model", InvocationId: invocationId);

        Guid? observedInvocation = invocationOnFailure ? invocationId : null;

        if (conflictingObservation) observedInvocation = Guid.NewGuid();

        CommandCenterChatRunner runner = CreateRunner(new StaticNdjsonHandler(SerializeFrames(
            new IntelligenceEvent(IntelligenceEventType.Error, "A tool may still have completed")
            {
                FailureEvidence = new(TurnFailurePhase.ToolExecution, TurnEffectState.Unknown, action)
                {
                    RecoveryCheckpoint = checkpoint,
                    InvocationId = observedInvocation,
                },
            })));

        CommandCenterState state = new(new SessionLogBuffer());

        Channel<CommandCenterUiUpdate> updates = Channel.CreateUnbounded<CommandCenterUiUpdate>();

        await runner.RunTurnAsync("question", state, updates.Writer, CancellationToken.None);

        string error = Assert.Single(state.Log.Snapshot(), static entry => entry.Kind == SessionLogEntryKind.Error).Text;

        Assert.Contains("Completion is unknown.", error, StringComparison.Ordinal);

        Assert.Contains($"GET /api/sessions/{checkpoint.SessionId:D}/tool-invocations/{invocationId:D}", error, StringComparison.Ordinal);

        Assert.Contains(checkpoint.Id.ToString("D"), error, StringComparison.Ordinal);

        Assert.Contains("before continuing", error, StringComparison.Ordinal);

        Assert.DoesNotContain("POST /api/intelligence/ping", error, StringComparison.Ordinal);
    }

    private static IntelligenceEvent Reasoning(string text) =>
        new(
            IntelligenceEventType.Reasoning,
            text,
            Reasoning: new ReasoningContentSegment(text, ReasoningOutputMode.Summary));

    private static string SerializeFrames(params IntelligenceEvent[] frames) =>
        string.Join(
            '\n',
            frames.Select(static frame =>
                JsonSerializer.Serialize(frame, ArcanumJsonContext.Default.IntelligenceEvent)))
        + "\n";

    private static CommandCenterChatRunner CreateRunner(
        HttpMessageHandler handler,
        ILastSessionStore? lastSessionStore = null,
        Action<CommandCenterHumanPromptCoordinator>? configureHumanPrompt = null)
    {
        ArcanumApiClient client = new(
            new FakeHttpClientFactory(handler),
            ArcanumApiCredentialLeaseTestFactory.Create("test-key"));
        SessionWorkspaceService workspace = new(
            client,
            lastSessionStore ?? new NoopLastSessionStore(),
            NullLogger<SessionWorkspaceService>.Instance);
        CommandCenterHardModalArbiter arbiter = new();

        CommandCenterHumanPromptCoordinator humanPrompt = new(client, arbiter);

        configureHumanPrompt?.Invoke(humanPrompt);

        return new CommandCenterChatRunner(
            client,
            new StaticOptionsMonitor(new ArcanumSettings()),
            workspace,
            humanPrompt,
            NullLogger<CommandCenterChatRunner>.Instance);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not reached.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class StaticOptionsMonitor(ArcanumSettings settings) : IOptionsMonitor<ArcanumSettings>
    {
        public ArcanumSettings CurrentValue { get; } = settings;

        public ArcanumSettings Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<ArcanumSettings, string?> listener) => null;
    }

    private sealed class NoopLastSessionStore(
        ArcanumClientMutationDisposition? refusalDisposition = null) :
        ILastSessionStore
    {
        public Guid? GetLastSessionId() => null;

        public Task<ArcanumClientMutationResult<CliContextDocument>>
            SaveSessionIdAsync(
                Guid id,
                Func<Guid, CancellationToken, Task<Result<bool>>> revalidateAsync,
                CancellationToken cancellationToken)
        {
            _ = revalidateAsync;

            if (refusalDisposition is { } disposition)
            {
                Error error = disposition is
                    ArcanumClientMutationDisposition.Blocked
                    ? new Error(
                        ErrorCodes.Data.ResetInProgress,
                        "An installation maintenance operation is active.")
                    : new Error(
                        ErrorCodes.Data.ControlPathUnavailable,
                        "Client mutation admission could not be validated safely.");

                return Task.FromResult(
                    disposition is ArcanumClientMutationDisposition.Blocked
                        ? ArcanumClientMutationResult<CliContextDocument>.Blocked(error)
                        : ArcanumClientMutationResult<CliContextDocument>.Unsafe(error));
            }

            return Task.FromResult(
                ArcanumClientMutationResult<CliContextDocument>.Completed(
                    CliContextDocument.Empty with { SessionId = id }));
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false)
            {
                BaseAddress = new Uri("http://localhost:5001"),
                Timeout = Timeout.InfiniteTimeSpan,
            };
    }

    private sealed class FakeSecretStore : ISecretStore
    {
        public Task<string?> GetApiKeyAsync() => Task.FromResult<string?>("test-key");

        public Task<SecretStoreReadResult> GetApiKeyReadResultAsync() =>
            Task.FromResult(SecretStoreReadResult.Ok("test-key"));

        public Task SaveApiKeyAsync(string apiKey) => Task.CompletedTask;

        public Task<string?> GetGrimoireEncryptionSecretAsync() => Task.FromResult<string?>(null);

        public Task SaveGrimoireEncryptionSecretAsync(string encryptionSecret) => Task.CompletedTask;
    }

    private sealed class StaticNdjsonHandler(string ndjson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson"),
            });
    }

    private sealed record ObservedUiUpdate(
        CommandCenterUiUpdateKind Kind,
        bool ThinkingVisible,
        int ReasoningEntries,
        string ThinkingText);

    private sealed class ObservingUiWriter(
        CommandCenterState state,
        CommandCenterWindow window) : ChannelWriter<CommandCenterUiUpdate>
    {
        public List<ObservedUiUpdate> Updates { get; } = [];

        public override bool TryComplete(Exception? error = null) => true;

        public override bool TryWrite(CommandCenterUiUpdate item)
        {
            window.ApplyState(state, kind: item.Kind);
            Updates.Add(new ObservedUiUpdate(
                item.Kind,
                window.ThinkingLabel.Visible,
                state.Log.Snapshot().Count(static entry =>
                    entry.Kind == SessionLogEntryKind.Reasoning),
                window.ThinkingLabel.Text?.ToString() ?? string.Empty));

            return true;
        }

        public override ValueTask<bool> WaitToWriteAsync(
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(true);
    }

    /// <summary>A UI channel whose writes fail with a cancellation that no caller's token requested.</summary>
    private sealed class TimingOutUiWriter : ChannelWriter<CommandCenterUiUpdate>
    {
        public override bool TryComplete(Exception? error = null) => true;

        public override bool TryWrite(CommandCenterUiUpdate item) => false;

        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default) =>
            throw new TaskCanceledException("A component's own timeout elapsed.");

        public override ValueTask WriteAsync(CommandCenterUiUpdate item, CancellationToken cancellationToken = default) =>
            throw new TaskCanceledException("A component's own timeout elapsed.");
    }

    private sealed class StreamingHandler(Stream stream) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream),
            });
    }

    private sealed class BlockingAfterPayloadStream(byte[] payload) : Stream
    {
        private readonly TaskCompletionSource _readBlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _position;

        /// <summary>Completes when the reader has taken the whole payload and asked for more.</summary>
        public Task ReadBlocked => _readBlocked.Task;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override int Read(Span<byte> buffer)
        {
            if (_position >= payload.Length)
            {
                throw new NotSupportedException("Use async reads after the payload.");
            }

            int count = Math.Min(buffer.Length, payload.Length - _position);
            payload.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_position < payload.Length)
            {
                await Task.Yield();
                return Read(buffer.Span);
            }

            _ = _readBlocked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
