using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Cli.Services;
using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Tower;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

/// <summary>Local evidence for the Host's authenticated post-turn snapshot read.</summary>
internal sealed record TurnTranscriptReceipt(
    bool DurableResult,
    (Guid? SessionId, long Revision) Binding,
    IReadOnlyList<Guid> ProvisionalEntryIds,
    string? ReportedStop = null);

/// <summary>
/// Streams a chat turn via <see cref="ArcanumApiClient"/>. Does not call <c>ChatCommand</c>.
/// Updates flow through <see cref="CommandCenterState"/> and the serialized turn output.
/// </summary>
internal sealed class CommandCenterChatRunner(
    ArcanumApiClient apiClient,
    IOptionsMonitor<ArcanumSettings> settingsMonitor,
    SessionWorkspaceService sessionWorkspace,
    CommandCenterHumanPromptCoordinator humanPromptCoordinator,
    ILogger<CommandCenterChatRunner> logger)
{
    /// <summary>
    /// Builds the turn's attachments. A seam: production reads the files, and a test substitutes a build
    /// that blocks the way a read stalled inside the operating system does.
    /// </summary>
    internal AttachmentBuildDelegate BuildAttachmentsAsync { get; set; } =
        CommandCenterTurnAttachmentBuilder.BuildAsync;

    public async Task<TurnTranscriptReceipt> RunTurnAsync(
        string prompt,
        CommandCenterState state,
        ChannelWriter<CommandCenterUiUpdate> uiUpdates,
        CancellationToken cancellationToken,
        ICommandCenterTurnOutput? output = null,
        bool replay = false)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(uiUpdates);

        state.FooterHint = null;
        state.StreamingAssistantText = string.Empty;
        state.ThinkingActive = true;
        state.ThinkingTick = 0;

        // Everything the turn does from here on, including building the attachments, sits inside the
        // try/finally below: the host's gate and Ctrl+C both rely on the finally to clear
        // ThinkingActive and complete the entries, whatever the build or the stream throws.
        StagedAttachmentSnapshot staged = new([], []);
        SessionLogEntry? assistantEntry = null;
        SessionLogEntry? reasoningEntry = null;
        BoundedStreamingTextBuffer assistant = new(
            state.Log.MaxAssistantChars,
            SessionLogBuffer.TruncationMarker);
        BoundedStreamingTextBuffer reasoning = new(
            state.Log.MaxReasoningChars,
            SessionLogBuffer.ReasoningTruncationMarker);
        bool cancelled = false;
        string? reportedStop = null;

        bool streamingRequestStarted = false;
        bool sawError = false;
        bool sawResult = false;
        bool bindingAccepted = true;
        (Guid? SessionId, long Revision) binding = state.AttachmentBinding;
        List<Guid> provisionalEntryIds = [];
        Guid? activeWorkId = null;
        Guid? continuationAttempt = null;
        long lastConsumedOrder = 0;

        bool IsCurrent(InferenceWorkMessageReceiptDto message) =>
            message.WorkId == activeWorkId && message.MessageId != Guid.Empty
            && (message.SessionId is null || state.SessionId is null || message.SessionId == state.SessionId);

        void Notice(SessionLogEntryKind kind, string text)
        {
            SessionLogEntry entry = state.Log.Append(kind, text);

            output?.WriteNotice(entry);
        }

        void SnapshotStreamingText()
        {
            state.StreamingAssistantText = assistant.Snapshot();
            if (assistantEntry is not null)
            {
                string snapshot = state.StreamingAssistantText;

                if (output is not null)
                {
                    snapshot = TerminalTextSanitizer.StreamingPrefix(snapshot, state.Log.MaxAssistantChars - SessionLogBuffer.TruncationMarker.Length);
                }

                state.Log.UpdateStreaming(assistantEntry, snapshot);

                output?.WriteAssistant(assistantEntry.Text, complete: false);
            }

            if (reasoningEntry is not null)
            {
                state.Log.UpdateStreaming(reasoningEntry, reasoning.Snapshot());
            }
        }

        await using StreamingUiCoalescer coalescer = new(
            uiUpdates,
            beforeFlush: SnapshotStreamingText);

        try
        {
            // Snapshot staging at turn start — clear only this snapshot after terminal Result.
            if (!replay)
            {
                staged = state.SnapshotStaged();
            }

            // Off the caller's thread on purpose: submit reaches here straight from the inline key
            // handler with nothing awaited in between, and the build reads every staged text file and
            // base64-encodes every staged image. Doing that inline freezes the main loop — no redraw, no
            // spinner, and Ctrl+C never pumped — for as long as the reads take. This await is the turn's
            // first yield, so the loop keeps pumping, and Ctrl+C walks away from a read that is stuck
            // inside the operating system instead of waiting for it.
            string workingDirectory = state.WorkingDirectory;
            ArcanumSettings settings = settingsMonitor.CurrentValue;
            string[] pathsToStage = staged.Paths;
            AttachmentBuildDelegate buildAttachments = BuildAttachmentsAsync;

            // A persisted prompt is already expanded. Never treat its contents as local file instructions.
            TurnAttachmentBuildResult attachments = replay
                ? new(prompt, null, null, [], false)
                : await AbandonableBlockingWork.RunAsync(
                    () => buildAttachments(prompt, workingDirectory, pathsToStage, settings, cancellationToken),
                    cancellationToken).ConfigureAwait(false);

            foreach (string line in attachments.StatusLines)
            {
                Notice(SessionLogEntryKind.Status, line);
            }

            List<Guid>? attachmentReferences = staged.References.Length == 0
                ? null
                : staged.References.ToList();

            provisionalEntryIds.Add(state.Log.Append(SessionLogEntryKind.User, attachments.Prompt).Id);
            SessionLogEntry assistantLine = state.Log.Append(
                SessionLogEntryKind.Assistant,
                string.Empty,
                streaming: true);
            assistantEntry = assistantLine;
            provisionalEntryIds.Add(assistantLine.Id);
            await uiUpdates.WriteAsync(
                    new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshAll),
                    cancellationToken)
                .ConfigureAwait(false);

            string? model = state.Model ?? settingsMonitor.CurrentValue.DefaultModel;

            PingRequest ping = new(
                Prompt: attachments.Prompt,
                Model: model,
                WorkingDirectory: state.WorkingDirectory,
                SessionId: state.SessionId,
                AttachedFiles: attachments.AttachedFiles?.ToList(),
                CliTerminalFormatting: true,
                UnattendedMode: OperatorFacingUnattendedMode.Resolve(
                    cliUnattendedFlag: false,
                    settingsMonitor.CurrentValue.Security?.Ward),
                CampaignId: state.CampaignId,
                ScryingFoci: attachments.ScryingFoci?.ToList(),
                AttachmentReferences: attachmentReferences);

            // The coalescer holds back a chunk that arrives inside its flush interval; wrapping the stream
            // is what flushes that chunk when the model goes quiet instead of leaving it off the screen
            // until the next event.
            Guid submissionId = Guid.NewGuid();

            state.RegisterTurnSubmission(cancellationToken, submissionId);

            streamingRequestStarted = true;

            await foreach (IntelligenceEvent evt in coalescer
                               .WithTrailingFlushAsync(
                                   apiClient.AskStreamAsync(ping, submissionId,
                                       workId =>
                                       {
                                           activeWorkId = workId;

                                           state.BindTurnWork(cancellationToken, workId);
                                       },
                                       cancellationToken),
                                   cancellationToken)
                               .ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();

                switch (evt.Type)
                {
                    case IntelligenceEventType.Reasoning
                        when evt.Reasoning is { Text.Length: > 0 } reasoningSegment:
                        bool stoppedThinking = await StopThinkingAsync(
                                state,
                                uiUpdates,
                                cancellationToken)
                            .ConfigureAwait(false);
                        reasoningEntry ??= state.Log.InsertBefore(
                            assistantLine,
                            SessionLogEntryKind.Reasoning,
                            string.Empty,
                            streaming: true);
                        reasoning.Append(reasoningSegment.Text);
                        await coalescer
                            .NoteTokenAsync(cancellationToken)
                            .ConfigureAwait(false);
                        if (stoppedThinking)
                        {
                            await coalescer.FlushBeforeBlockAsync(cancellationToken).ConfigureAwait(false);
                        }

                        break;

                    case IntelligenceEventType.Reasoning:
                        break;

                    case IntelligenceEventType.Token:
                        string chunk = evt.Data ?? string.Empty;
                        if (chunk.Length == 0)
                        {
                            break;
                        }

                        _ = await StopThinkingAsync(state, uiUpdates, cancellationToken).ConfigureAwait(false);
                        assistant.Append(chunk);
                        await coalescer.NoteTokenAsync(cancellationToken).ConfigureAwait(false);
                        break;

                    case IntelligenceEventType.ProviderCall when evt.ProviderCall is { } progress:
                        state.ProviderProgress = progress.Phase == ProviderCallPhase.Completed ? null : progress;

                        output?.ShowProgress(state.ProviderActivityDisplay);

                        await uiUpdates.WriteAsync(
                                new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshHeader),
                                cancellationToken)
                            .ConfigureAwait(false);

                        break;

                    case IntelligenceEventType.Context when evt.ContextBreakdown is { } breakdown:
                        state.LastContextBreakdown = breakdown;
                        await uiUpdates.WriteAsync(
                                new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshContext),
                                cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case IntelligenceEventType.Context:
                        break;

                    case IntelligenceEventType.Status:
                        if (SessionLogBuffer.IsEphemeralGeneratingStatus(evt.Message))
                        {
                            output?.ShowProgress("Generating…");

                            await uiUpdates.WriteAsync(
                                    new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshHeader),
                                    cancellationToken)
                                .ConfigureAwait(false);
                            break;
                        }

                        await coalescer.FlushBeforeBlockAsync(cancellationToken).ConfigureAwait(false);
                        Notice(SessionLogEntryKind.Status, evt.Message);
                        await uiUpdates.WriteAsync(
                                new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshLog),
                                cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case IntelligenceEventType.WorkMessage
                        when evt.WorkMessage is { } message && IsCurrent(message):
                        output?.WriteDelivery(message);

                        state.FooterHint = CommandCenterWorkMessageDraft.DescribeState(message.State);

                        await uiUpdates.WriteAsync(new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshFooter),
                            cancellationToken).ConfigureAwait(false);

                        break;

                    case IntelligenceEventType.WorkContinuation
                        when evt.WorkMessage is { State: "consumed", AttemptId: { } attemptId } continued
                            && IsCurrent(continued)
                            && continued.Order > lastConsumedOrder
                            && evt.Data is { Length: > 0 } correction:
                        lastConsumedOrder = continued.Order;

                        output?.WriteDelivery(continued);

                        await coalescer.FlushBeforeBlockAsync(cancellationToken).ConfigureAwait(false);

                        if (continuationAttempt != attemptId)
                        {
                            continuationAttempt = attemptId;

                            string partial = assistant.Drain();

                            state.Log.CompleteStreaming(assistantLine,
                                partial.Length == 0 ? "(interrupted by steering)" : partial + "\n… [interrupted by steering]");

                            output?.WriteAssistant(assistantLine.Text, complete: true);

                            if (reasoningEntry is not null)
                            {
                                state.Log.CompleteStreaming(reasoningEntry, reasoning.Drain());

                                reasoningEntry = null;
                            }

                            state.StreamingAssistantText = string.Empty;
                            state.ProviderProgress = null;
                            state.ThinkingActive = true;
                            state.ThinkingTick = 0;

                            _ = humanPromptCoordinator.TryCloseActive(
                                HumanPromptCloseReason.Expired, "Turn continued with a steering message.");

                            assistantLine = state.Log.Append(SessionLogEntryKind.Assistant, string.Empty, streaming: true);
                            assistantEntry = assistantLine;
                            provisionalEntryIds.Add(assistantLine.Id);
                        }

                        SessionLogEntry correctionEntry = state.Log.InsertBefore(
                            assistantLine, SessionLogEntryKind.User, correction, sourceEntryId: continued.UserEntryId);

                        provisionalEntryIds.Add(correctionEntry.Id);

                        output?.WriteNotice(correctionEntry);

                        await uiUpdates.WriteAsync(new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshAll),
                            cancellationToken).ConfigureAwait(false);

                        break;

                    case IntelligenceEventType.ToolCall:
                        await coalescer.FlushBeforeBlockAsync(cancellationToken).ConfigureAwait(false);
                        IncantationRecord toolCall = IngestToolCall(state, evt);

                        output?.WriteTool(toolCall);
                        _ = await StopThinkingAsync(state, uiUpdates, cancellationToken).ConfigureAwait(false);
                        await uiUpdates.WriteAsync(
                                new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshIncantations),
                                cancellationToken)
                            .ConfigureAwait(false);
                        TryBeginHumanPrompt(evt, state);
                        break;

                    case IntelligenceEventType.ToolResult:
                        await coalescer.FlushBeforeBlockAsync(cancellationToken).ConfigureAwait(false);
                        _ = await StopThinkingAsync(state, uiUpdates, cancellationToken).ConfigureAwait(false);
                        IncantationRecord toolResult = IngestToolResult(state, evt);

                        output?.WriteTool(toolResult);
                        TryCloseHumanPromptOnToolOutcome(evt, isError: evt.ToolOutcome is { Message.Length: > 0 });
                        await uiUpdates.WriteAsync(
                                new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshIncantations),
                                cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case IntelligenceEventType.ToolError:
                        await coalescer.FlushBeforeBlockAsync(cancellationToken).ConfigureAwait(false);
                        _ = await StopThinkingAsync(state, uiUpdates, cancellationToken).ConfigureAwait(false);
                        IncantationRecord toolError = IngestToolError(state, evt);

                        output?.WriteTool(toolError);
                        TryCloseHumanPromptOnToolOutcome(evt, isError: true);
                        // Tolerated tool failures stay in Incantations — not Transcript Error.
                        await uiUpdates.WriteAsync(
                                new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshIncantations),
                                cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case IntelligenceEventType.Warded:
                        await coalescer.FlushBeforeBlockAsync(cancellationToken).ConfigureAwait(false);
                        await HandleWardedAsync(evt, state, uiUpdates, cancellationToken, output).ConfigureAwait(false);
                        break;

                    case IntelligenceEventType.WardResolved:
                        await coalescer.FlushBeforeBlockAsync(cancellationToken).ConfigureAwait(false);
                        string resolution = ResolvedWardNote(evt);

                        _ = state.Incantations.AppendWardNote(
                            NormalizeToolName(evt.ToolName ?? evt.Message),
                            resolution,
                            evt.WardId);

                        if (evt.Origin != WardResolutionOrigin.Ungated || evt.Allowed != true)
                        {
                            output?.WriteWard(resolution);
                        }

                        await uiUpdates.WriteAsync(
                                new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshIncantations),
                                cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case IntelligenceEventType.AttachmentRefreshed

                        when evt.AttachmentRefresh is { } refresh:

                        await coalescer.FlushBeforeBlockAsync(cancellationToken).ConfigureAwait(false);

                        Notice(
                            SessionLogEntryKind.Status,

                            $"[Live] Refreshed {refresh.LogicalKey} v{refresh.Version} "

                            + $"loaded={ShortHash(refresh.ContentSha256)} "

                            + $"at {refresh.SourceFreshnessTimestamp:O}.");

                        if (state.SessionId is { } refreshedSessionId)

                        {
                            Result<SessionAttachmentDto[]> current = await apiClient

                                .GetSessionAttachmentsAsync(refreshedSessionId, cancellationToken)

                                .ConfigureAwait(false);

                            if (current.IsSuccess)

                            {
                                _ = CommandCenterAttachmentDriftMonitor.ApplyBackendSnapshot(
                                    state,

                                    current.Value ?? []);
                            }
                        }

                        await uiUpdates.WriteAsync(
                                new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshLog),

                                cancellationToken)

                            .ConfigureAwait(false);

                        break;

                    case IntelligenceEventType.AttachmentRefreshed:

                        break;

                    case IntelligenceEventType.SessionBound:
                    case IntelligenceEventType.ConversationBound:
                        if (evt.Data is not null && Guid.TryParse(evt.Data, out Guid bound))
                        {
                            bool accepted = await sessionWorkspace
                                .PersistBoundSessionAsync(
                                    state,
                                    bound,
                                    cancellationToken,
                                    binding,
                                    output)
                                .ConfigureAwait(false);

                            bindingAccepted &= accepted;
                            if (accepted)
                            {
                                binding = (bound, binding.Revision + (binding.SessionId == bound ? 0 : 1));
                            }

                            await uiUpdates.WriteAsync(
                                    new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshHeader),
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }

                        break;

                    case IntelligenceEventType.Error:
                        bool stoppedByOperator = evt.Data == ErrorCodes.Hub.InferenceStopped;

                        cancelled |= stoppedByOperator;
                        sawError |= !stoppedByOperator;

                        await coalescer.FlushBeforeBlockAsync(cancellationToken).ConfigureAwait(false);
                        _ = humanPromptCoordinator.TryCloseActive(
                            stoppedByOperator ? HumanPromptCloseReason.Cancelled : HumanPromptCloseReason.Expired,
                            stoppedByOperator ? null : "Turn ended with an error — human prompt closed.");
                        string failureText = TurnFailureDisplay.Append(evt.Message, evt.FailureEvidence);

                        if (stoppedByOperator)
                        {
                            reportedStop = failureText;
                        }

                        Notice(stoppedByOperator ? SessionLogEntryKind.Status : SessionLogEntryKind.Error, failureText);
                        await uiUpdates.WriteAsync(
                                new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshLog),
                                cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case IntelligenceEventType.Result:
                        sawResult = true;
                        _ = humanPromptCoordinator.TryCloseActive(
                            HumanPromptCloseReason.Expired,
                            "Turn completed — human prompt closed.");
                        await coalescer.FlushFinalAsync(cancellationToken).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled = true;

            if (streamingRequestStarted)
            {
                Notice(SessionLogEntryKind.Status, TurnFailureDisplay.InterruptedRequest);
            }

            _ = humanPromptCoordinator.TryCloseActive(HumanPromptCloseReason.Cancelled);
            await coalescer.FlushCancelledAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            // Not the operator: some component gave up on its own (a transport timeout surfaces as a
            // cancellation). That is a failure to report, not a Ctrl+C to acknowledge.
            logger.LogError(ex, "Command Center chat turn timed out.");
            sawError = true;
            _ = humanPromptCoordinator.TryCloseActive(
                HumanPromptCloseReason.Expired,
                "Turn timed out — human prompt closed.");
            await coalescer.FlushBeforeBlockAsync(CancellationToken.None).ConfigureAwait(false);
            Notice(
                SessionLogEntryKind.Error,
                $"{ArcanumApiClient.StreamTimeoutMessage} {ArcanumApiClient.StreamDoctorHint}");
        }
        catch (Exception ex)
        {
            sawError = true;
            logger.LogError(ex, "Command Center chat turn failed.");
            _ = humanPromptCoordinator.TryCloseActive(
                HumanPromptCloseReason.Expired,
                "Turn failed — human prompt closed.");
            await coalescer.FlushBeforeBlockAsync(CancellationToken.None).ConfigureAwait(false);
            Notice(SessionLogEntryKind.Error, ex.Message);
        }
        finally
        {
            // A queued question belongs only to this turn.
            while (humanPromptCoordinator.TryCloseActive(
                HumanPromptCloseReason.Expired, "Stream ended — human prompt closed."))
            {
            }

            await coalescer.FlushFinalAsync(CancellationToken.None).ConfigureAwait(false);

            string finalText = assistant.Snapshot();
            if (cancelled && output is null)
            {
                finalText = string.IsNullOrEmpty(finalText)
                    ? "(cancelled)"
                    : finalText + "\n… [cancelled]";
            }

            if (assistantEntry is not null)
            {
                state.Log.CompleteStreaming(assistantEntry, finalText);

                output?.WriteAssistant(assistantEntry.Text, complete: true);
            }
            else if (cancelled)
            {
                // Cancelled while the attachments were still being built: nothing was sent, and the
                // composer was already cleared, so say what happened rather than leave a blank turn.
                Notice(SessionLogEntryKind.Status, "Cancelled before the message was sent.");
            }

            if (reasoningEntry is not null)
            {
                state.Log.CompleteStreaming(reasoningEntry, reasoning.Snapshot());
            }

            _ = state.Log.RemoveEphemeralGeneratingStatuses();
            state.ThinkingActive = false;
            state.ProviderProgress = null;
            state.StreamingAssistantText = string.Empty;
            // Host owns turn gate (TryBeginTurn/EndTurn) and TurnCts lifetime.

            if (sawResult && !cancelled && !sawError)
            {
                state.ClearStaged(staged);
            }

            try
            {
                await uiUpdates.WriteAsync(
                        new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshAll),
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Channel may be completed on exit.
            }
        }

        bool durable = sawResult && !cancelled && !sawError && bindingAccepted;
        if (!durable)
        {
            Notice(SessionLogEntryKind.Status, SessionWorkspaceService.TranscriptRecoveryMessage);
        }

        return new TurnTranscriptReceipt(durable, binding, provisionalEntryIds, reportedStop);
    }

    private async Task HandleWardedAsync(
        IntelligenceEvent evt,
        CommandCenterState state,
        ChannelWriter<CommandCenterUiUpdate> uiUpdates,
        CancellationToken cancellationToken,
        ICommandCenterTurnOutput? output)
    {
        string wardId = evt.WardId ?? string.Empty;
        string toolName = NormalizeToolName(evt.ToolName ?? evt.Message);
        string argsPreview = FormatWardArgumentsPreview(evt.Arguments);

        _ = state.Incantations.AppendWardNote(
            toolName,
            InformationalWardNote(evt.Origin, toolName, argsPreview),
            wardId);

        // Keep routine audit pairs in Ctrl+G. A successful tool needs just one outcome row.
        if (evt.Origin != WardResolutionOrigin.Ungated)
        {
            output?.WriteWard(InformationalWardNote(evt.Origin, toolName, string.Empty));
        }

        await uiUpdates.WriteAsync(
                new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshIncantations),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private void TryBeginHumanPrompt(IntelligenceEvent evt, CommandCenterState state)
    {
        string toolName = NormalizeToolName(evt.ToolCall?.Name ?? evt.Message);
        // Do not route request_intervention / send_notification (or aliases) through ask_human.
        if (!string.Equals(toolName, "ask_human", StringComparison.Ordinal))
        {
            return;
        }

        if (!AskHumanToolCallStreamHandler.TryParseAskHumanArgs(evt, out var args, out _)
            || args is null)
        {
            return;
        }

        string callId = evt.ToolCall?.CallId ?? string.Empty;
        if (string.IsNullOrWhiteSpace(callId))
        {
            return;
        }

        state.Log.Append(SessionLogEntryKind.Status, $"Mage asks: {args.Question.Trim()}");

        humanPromptCoordinator.BeginPrompt(
            new HumanPromptRequest(callId, args.PromptId.Trim(), args.Question.Trim()));
    }

    private void TryCloseHumanPromptOnToolOutcome(IntelligenceEvent evt, bool isError)
    {
        if (!humanPromptCoordinator.IsActive)
        {
            return;
        }

        string? callId = evt.ToolCall?.CallId;
        if (!humanPromptCoordinator.MatchesCallId(callId))
        {
            return;
        }

        string? text = evt.Data ?? evt.ToolCall?.ArgumentsJson ?? evt.Message;
        string notice = isError
            ? "Human prompt closed (tool error)."
            : CommandCenterHumanPromptCoordinator.IsTimeoutText(text)
                ? "Human prompt timed out."
                : "Human prompt closed (tool result).";

        string? promptId = humanPromptCoordinator.Pending?.PromptId;
        _ = humanPromptCoordinator.TryClose(HumanPromptCloseReason.Expired, notice, promptId);
    }

    private static async ValueTask<bool> StopThinkingAsync(
        CommandCenterState state,
        ChannelWriter<CommandCenterUiUpdate> uiUpdates,
        CancellationToken cancellationToken)
    {
        if (!state.ThinkingActive)
        {
            return false;
        }

        state.ThinkingActive = false;
        await uiUpdates.WriteAsync(
                new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshHeader),
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private static string ShortHash(string? value)

    {
        string hash = value?.Trim() ?? string.Empty;

        return hash.Length <= 8 ? hash : hash[..8];
    }

    private static IncantationRecord IngestToolCall(CommandCenterState state, IntelligenceEvent evt)
    {
        string? callId = evt.ToolCall?.CallId;
        string name = NormalizeToolName(evt.ToolCall?.Name ?? evt.Message);
        string? args = evt.ToolCall?.ArgumentsJson
            ?? (LooksLikeJsonObject(evt.Data) ? evt.Data : null);
        return state.Incantations.UpsertCall(callId, name, args);
    }

    private static IncantationRecord IngestToolResult(CommandCenterState state, IntelligenceEvent evt)
    {
        string? callId = evt.ToolCall?.CallId;
        string? name = NormalizeToolName(evt.ToolCall?.Name ?? evt.Message);
        string? result = evt.Data ?? evt.ToolCall?.ArgumentsJson;
        IncantationRecord record = state.Incantations.UpsertResult(callId, name, result);

        if (evt.FailureEvidence is { } evidence)
        {
            return state.Incantations.UpsertError(record.CallId, name, TurnFailureDisplay.Describe(evidence));
        }

        if (evt.ToolOutcome is { Message.Length: > 0 } outcome)
        {
            return state.Incantations.UpsertError(record.CallId, name, outcome.Message);
        }

        return record;
    }

    private static IncantationRecord IngestToolError(CommandCenterState state, IntelligenceEvent evt)
    {
        string? callId = evt.ToolCall?.CallId;
        string? name = NormalizeToolName(evt.ToolCall?.Name ?? evt.Message);
        // toolCall.argumentsJson is the serialized call arguments, never failure text — the human
        // readable reason rides on Data, with Message (the tool name) as the last resort.
        string error = TurnFailureDisplay.Append(evt.Data ?? evt.Message, evt.FailureEvidence);
        return state.Incantations.UpsertError(callId, name, error);
    }

    private static string NormalizeToolName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "unknown" : name.Trim();

    /// <summary>
    /// Transcript line for an informational Ward record. Command Center never turns a stream frame
    /// into an approval request or a tool restriction.
    /// </summary>
    private static string InformationalWardNote(
        WardResolutionOrigin? origin,
        string toolName,
        string argumentsPreview)
    {
        string headline = origin switch
        {
            WardResolutionOrigin.Ungated =>
                $"Ward recorded (ungated): {toolName}",
            WardResolutionOrigin.AutoApproved =>
                $"Ward recorded (host allowed): {toolName}",
            WardResolutionOrigin.AutoDenied =>
                $"Ward recorded (host denied): {toolName}",
            WardResolutionOrigin.TimedOut =>
                $"Ward recorded (timed out): {toolName}",
            WardResolutionOrigin.Human =>
                $"Ward recorded (human resolution): {toolName}",
            _ => $"Ward recorded: {toolName}",
        };

        return string.IsNullOrEmpty(argumentsPreview)
            ? headline
            : $"{headline} — {argumentsPreview}";
    }

    private static string ResolvedWardNote(IntelligenceEvent evt)
    {
        string toolName = NormalizeToolName(evt.ToolName ?? evt.Message);
        string outcome = evt.Allowed == true ? "allowed" : "denied";
        string headline = evt.Origin switch
        {
            WardResolutionOrigin.Ungated => $"Ward record resolved (ungated, {outcome}): {toolName}",
            WardResolutionOrigin.AutoApproved => $"Ward record resolved (host allowed): {toolName}",
            WardResolutionOrigin.AutoDenied => $"Ward record resolved (host denied): {toolName}",
            WardResolutionOrigin.TimedOut => $"Ward record resolved (timed out): {toolName}",
            WardResolutionOrigin.Human => $"Ward record resolved (human, {outcome}): {toolName}",
            _ => $"Ward record resolved ({outcome}): {toolName}",
        };

        return string.IsNullOrWhiteSpace(evt.Reason)
            ? headline
            : $"{headline} ({evt.Reason})";
    }

    internal static string FormatWardArgumentsPreview(JsonElement? arguments, int maxChars = 480)
    {
        if (arguments is null)
        {
            return string.Empty;
        }

        string raw = arguments.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? string.Empty
            : arguments.Value.ToString();

        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        raw = raw.Replace('\r', ' ').Replace('\n', ' ');
        return raw.Length <= maxChars ? raw : raw[..maxChars] + "…";
    }

    private static bool LooksLikeJsonObject(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.TrimStart().StartsWith("{");
}
