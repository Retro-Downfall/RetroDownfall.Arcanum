using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Cli.Services;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

/// <summary>Coordinates host Stop and steering against the exact work and draft captured at submission.</summary>
internal sealed class CommandCenterWorkControl(
    ArcanumApiClient apiClient,
    IOptionsMonitor<ArcanumSettings> settingsMonitor,
    TimeProvider clock,
    ILogger logger)
{
    private static readonly TimeSpan StopStatusPollInterval = TimeSpan.FromMilliseconds(250);

    internal async Task StopTurnAsync(
        CommandCenterState state,
        CommandCenterState.TurnStopTarget stop,
        ChannelWriter<CommandCenterUiUpdate> ui,
        CancellationToken shutdown,
        bool keepObserving = false)
    {
        if (stop.SubmissionId is { } submissionId)
        {
            string? status = null;

            _ = ui.TryWrite(new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshHeader));

            try
            {
                Guid? workId = stop.WorkId ?? await DiscoverStopWorkAsync(state, stop, submissionId).ConfigureAwait(false);

                if (workId is { } exactId)
                {
                    // Detaching the original stream must not retract the exact host Stop request.
                    Result<InferenceWorkStatusDto> stopped = await apiClient.StopInferenceWorkAsync(exactId, shutdown)
                        .ConfigureAwait(false);

                    if (stopped.IsSuccess && stopped.Value.WorkId == exactId)
                    {
                        status = await ObserveStopSettlementAsync(state, stop, ui, stopped.Value, keepObserving).ConfigureAwait(false);

                        return;
                    }
                }

                status = "Host Stop could not be confirmed.";
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested || stop.Token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning("Could not confirm the inference Stop status ({ExceptionType}).",
                    exception.GetType().Name);

                status = "Host Stop could not be confirmed.";
            }
            finally
            {
                state.CompleteStopObservation(stop.Owner, status);

                _ = ui.TryWrite(new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshAll));
            }
        }

        try
        {
            await stop.Owner.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The submit path already settled and disposed this exact turn.
        }
        catch (Exception exception)
        {
            logger.LogWarning("A local turn cancellation callback failed ({ExceptionType}).",
                exception.GetType().Name);
        }
    }

    private async Task<Guid?> DiscoverStopWorkAsync(
        CommandCenterState state, CommandCenterState.TurnStopTarget stop, Guid submissionId)
    {
        while (true)
        {
            stop.Token.ThrowIfCancellationRequested();

            (Guid? workId, bool responseFinished) = state.ReadStopTarget(stop.Owner);

            if (workId is not null || responseFinished) return workId;

            Result<InferenceWorkStatusDto[]> work = await apiClient.ListInferenceWorkAsync(stop.Token).ConfigureAwait(false);

            if (work.IsFailure) return null;

            Guid[] matches = work.Value
                .Where(item => item.SubmissionId == submissionId && item.WorkId != Guid.Empty)
                .Select(item => item.WorkId)
                .Take(2)
                .ToArray();

            if (matches is [Guid exactId]) return exactId;

            if (matches.Length > 1) return null;

            // Stop can race ahead of registration. Keep looking only while this request is live.
            await Task.Delay(StopStatusPollInterval, clock, stop.Token).ConfigureAwait(false);
        }
    }

    internal static string DescribeSettlement(InferenceWorkStatusDto current) =>
        current.State switch
        {
            "completed" => "Work already completed.",
            "failed" => "Work failed.",
            "stopped" when current.StopDetail is { Length: > 0 } detail => $"Work stopped. {detail}",
            "stopped" => "Work stopped locally.",
            "pending" => $"Stop pending. {current.StopDetail ?? "Remote termination is unconfirmed."}",
            "interrupted" when current.StopDetail is { Length: > 0 } detail => $"Work was interrupted. {detail}",
            "interrupted" => "Work was interrupted. Inspect the Session for its last saved state.",
            _ => "Stop settlement could not be confirmed.",
        };

    private async Task<string> ObserveStopSettlementAsync(
        CommandCenterState state, CommandCenterState.TurnStopTarget stop,
        ChannelWriter<CommandCenterUiUpdate> ui, InferenceWorkStatusDto current, bool keepObserving)
    {
        Guid workId = current.WorkId;

        while (true)
        {
            stop.Token.ThrowIfCancellationRequested();

            if (current.State is not ("stopRequested" or "settling"))
            {
                return DescribeSettlement(current);
            }

            state.ShowStopStatus(stop.Owner, current.State == "stopRequested" ? "Stop requested…" : "Work settling…");

            _ = ui.TryWrite(new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshHeader));

            Result<InferenceWorkStatusDto> status = await apiClient.GetInferenceWorkAsync(workId, stop.Token)
                .ConfigureAwait(false);

            if (status.IsFailure || status.Value.WorkId != workId)
            {
                if (!keepObserving) return "Stop settlement could not be confirmed.";

                state.ShowStopStatus(stop.Owner, "Host settlement unconfirmed. Retrying…");

                await Task.Delay(TimeSpan.FromSeconds(1), clock, stop.Token).ConfigureAwait(false);

                continue;
            }

            current = status.Value;

            if (current.State is "stopRequested" or "settling")
                await Task.Delay(StopStatusPollInterval, clock, stop.Token).ConfigureAwait(false);
        }
    }

    internal async Task SubmitWorkMessageAsync(
        string composerText,
        string prompt,
        CommandCenterState state,
        ChannelWriter<CommandCenterUiUpdate> ui,
        Action<string> show,
        Action<CommandCenterWorkMessageDraft, InferenceWorkMessageReceiptDto> acknowledge,
        CancellationToken cancellationToken,
        Action<string>? attachmentNotice = null)
    {
        if (!state.TryBeginWorkMessageSend())
        {
            return;
        }

        try
        {
            StagedAttachmentSnapshot staged = state.SnapshotStaged();

            CommandCenterWorkMessageDraft? draft = state.WorkMessageDraft;

            if (draft is { Acknowledged: true })
            {
                return;
            }

            if (draft is not null && !draft.Matches(composerText, staged))
            {
                Result<InferenceWorkMessageReceiptDto> lookup = await apiClient.GetInferenceWorkMessageAsync(
                    draft.WorkId, draft.Request.MessageId, cancellationToken).ConfigureAwait(false);

                if (lookup.IsSuccess && IsReceiptFor(lookup.Value, draft))
                {
                    _ = state.TryClearWorkMessageDraft(draft);

                    show($"{CommandCenterWorkMessageDraft.DescribeState(lookup.Value.State)} Your edited draft is ready to send.");
                }
                else
                {
                    show("The earlier send is unconfirmed. Restore its draft and attachments to retry it.");
                }

                return;
            }

            if (draft is null)
            {
                if (state.GetSteeringWorkId() is not { } workId)
                {
                    show("No active host turn is ready for another message. Your draft is still here.");

                    return;
                }

                string workingDirectory = state.WorkingDirectory;

                ArcanumSettings settings = settingsMonitor.CurrentValue;

                TurnAttachmentBuildResult attachments = await AbandonableBlockingWork.RunAsync(
                    () => CommandCenterTurnAttachmentBuilder.BuildAsync(
                        prompt, workingDirectory, staged.Paths, settings, cancellationToken),
                    cancellationToken).ConfigureAwait(false);

                foreach (string line in attachments.StatusLines)
                {
                    state.Log.Append(SessionLogEntryKind.Status, line);

                    attachmentNotice?.Invoke(line);
                }

                if (attachments.StatusLines.Count > 0)
                {
                    _ = ui.TryWrite(new CommandCenterUiUpdate(CommandCenterUiUpdateKind.RefreshLog));
                }

                PingRequest input = new(
                    Prompt: attachments.Prompt,
                    AttachedFiles: attachments.AttachedFiles?.ToList(),
                    ScryingFoci: attachments.ScryingFoci?.ToList(),
                    AttachmentReferences: staged.References.Length == 0 ? null : staged.References.ToList());

                draft = new CommandCenterWorkMessageDraft(
                    workId, composerText, staged, new InferenceWorkMessageRequest(Guid.NewGuid(), input));

                state.WorkMessageDraft = draft;
            }

            show("Sending message to the active turn…");

            // Serializing retained attachment bytes on a retry must not block the terminal thread.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

            Result<InferenceWorkMessageReceiptDto> result = await apiClient.SendInferenceWorkMessageAsync(
                draft.WorkId, draft.Request, cancellationToken).ConfigureAwait(false);

            if (result.IsFailure)
            {
                if (result.Error.Code.StartsWith("Connection.", StringComparison.Ordinal)
                    || result.Error.Code.StartsWith("Api.", StringComparison.Ordinal))
                {
                    show("Send is unconfirmed. Press Send again to retry the same message.");
                }
                else
                {
                    _ = state.TryClearWorkMessageDraft(draft);

                    show(result.Error.Message);
                }

                return;
            }

            InferenceWorkMessageReceiptDto receipt = result.Value;

            if (!IsReceiptFor(receipt, draft)
                || (receipt.SessionId is { } session && state.SessionId is { } current && current != session))
            {
                show("Send is unconfirmed. Press Send again to retry the same message.");

                return;
            }

            CommandCenterWorkMessageDraft acknowledged = draft with { Acknowledged = true };

            state.WorkMessageDraft = acknowledged;

            show(CommandCenterWorkMessageDraft.DescribeState(receipt.State));

            acknowledge(acknowledged, receipt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning("Preparing or sending work input failed ({ExceptionType}).", exception.GetType().Name);

            show("The message could not be confirmed. Your draft and attachments are still here.");
        }
        finally
        {
            state.EndWorkMessageSend();
        }
    }

    private static bool IsReceiptFor(InferenceWorkMessageReceiptDto? receipt, CommandCenterWorkMessageDraft draft) =>
        receipt is not null
        && receipt.WorkId == draft.WorkId
        && receipt.MessageId == draft.Request.MessageId
        && receipt.Order > 0
        && receipt.State is "pending" or "consumed" or "held" or "failed" or "interrupted";
}
