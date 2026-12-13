using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;

namespace RetroDownfall.Arcanum.Api.Intelligence.TurnEngine.Projections;

/// <summary>
/// Projects semantic <see cref="TurnEvent"/>s into NDJSON <see cref="IntelligenceEvent"/> frames.
/// Writes typed output into a transport-facing channel — does not serialize HTTP.
/// </summary>
internal sealed class IntelligenceEventProjection
{
    private readonly ChannelWriter<IntelligenceEvent> _writer;

    private bool _reasoningEmitted;

    public IntelligenceEventProjection(ChannelWriter<IntelligenceEvent> writer)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
    }

    public async ValueTask ApplyAsync(TurnEvent evt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evt);

        IEnumerable<IntelligenceEvent> frames = evt is RunCompleted completed && _reasoningEmitted
            ? MapCompleted(completed, includeReasoning: false)
            : Map(evt);

        foreach (IntelligenceEvent frame in frames)
        {
            await _writer.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        if (evt is ReasoningDelta
            || evt is RunCompleted { Reasoning.Count: > 0 } && !_reasoningEmitted)
        {
            _reasoningEmitted = true;
        }

        if (evt.IsTerminal)
        {
            _ = _writer.TryComplete();
        }
    }

    internal static IEnumerable<IntelligenceEvent> Map(TurnEvent evt) =>
        evt switch
        {
            TurnStatusChanged status =>
            [
                new IntelligenceEvent(IntelligenceEventType.Status, status.Message)
                {
                    DeliveryAcknowledgement = status.DeliveryAcknowledgement,
                    Notices = status.Notices,
                },
            ],

            SessionBound bound =>
            [
                new IntelligenceEvent(
                    IntelligenceEventType.SessionBound,
                    "Session started",
                    bound.SessionId.ToString("D")),
                new IntelligenceEvent(
                    IntelligenceEventType.ConversationBound,
                    "Conversation started",
                    bound.SessionId.ToString("D")),
            ],

            ContextCompressed compressed =>
            [
                new IntelligenceEvent(IntelligenceEventType.Status, compressed.Message),
            ],

            ContextAccounted accounted =>
            [
                new IntelligenceEvent(
                    IntelligenceEventType.Context,
                    "Context token accounting",
                    ContextBreakdown: accounted.Breakdown),
            ],

            ProviderCallObserved observed =>
            [
                new IntelligenceEvent(IntelligenceEventType.ProviderCall, string.Empty) { ProviderCall = observed.Progress },
            ],

            TextDelta delta =>
            [
                new IntelligenceEvent(IntelligenceEventType.Token, delta.Text, delta.Text),
            ],

            ReasoningDelta delta =>
            [
                new IntelligenceEvent(
                    IntelligenceEventType.Reasoning,
                    delta.Reasoning.Text,
                    Reasoning: delta.Reasoning),
            ],

            ToolCallProposed proposed =>
            [
                new IntelligenceEvent(
                    IntelligenceEventType.ToolCall,
                    proposed.ToolName,
                    proposed.ArgumentsJson,
                    ToolCall: new IntelligenceToolCallEvent(
                        proposed.CallId,
                        proposed.ToolName,
                        proposed.ArgumentsJson,
                        PreserveProviderCallId: proposed.PreserveProviderCallId)),
            ],

            ApprovalRequested approval =>
            [
                new IntelligenceEvent(
                    IntelligenceEventType.Warded,
                    approval.ToolName,
                    WardId: approval.WardId,
                    ToolName: approval.ToolName,
                    Arguments: TryReadWardArguments(approval.ArgumentsJson),
                    Timestamp: approval.Correlation.Timestamp,
                    Origin: approval.Origin),
            ],

            ApprovalResolved resolved =>
            [
                new IntelligenceEvent(
                    IntelligenceEventType.WardResolved,
                    resolved.ToolName,
                    WardId: resolved.WardId,
                    ToolName: resolved.ToolName,
                    Allowed: resolved.Allowed,
                    Reason: resolved.Reason,
                    Timestamp: resolved.Correlation.Timestamp,
                    Origin: resolved.Origin),
            ],

            HumanInputRequested human =>
            [
                new IntelligenceEvent(
                    IntelligenceEventType.ToolCall,
                    "ask_human",
                    human.Prompt,
                    ToolCall: new IntelligenceToolCallEvent(human.CallId, "ask_human", human.Prompt)),
            ],

            ToolInvocationCompleted completed when completed.Failed && completed.ToolOutcome is null =>
            [
                new IntelligenceEvent(
                    IntelligenceEventType.ToolError,
                    completed.ToolName,
                    completed.PublicErrorText
                        ?? "Tool invocation failed and was tolerated; a synthetic error result was returned to the model.",
                    ToolCall: new IntelligenceToolCallEvent(
                        completed.CallId,
                        completed.ToolName,
                    completed.ArgumentsJson)),
                new IntelligenceEvent(
                    IntelligenceEventType.ToolResult,
                    completed.ToolName,
                    completed.ResultText,
                    ToolCall: new IntelligenceToolCallEvent(
                        completed.CallId,
                        completed.ToolName,
                        completed.ArgumentsJson),
                    ToolDenied: completed.Denied) { ToolOutcome = completed.ToolOutcome, FailureEvidence = completed.FailureEvidence },
            ],

            ToolInvocationCompleted completed =>
            [
                new IntelligenceEvent(
                    IntelligenceEventType.ToolResult,
                    completed.ToolName,
                    completed.ResultText,
                    ToolCall: new IntelligenceToolCallEvent(
                        completed.CallId,
                        completed.ToolName,
                        completed.ArgumentsJson),
                    ToolDenied: completed.Denied) { ToolOutcome = completed.ToolOutcome, FailureEvidence = completed.FailureEvidence },
            ],

            AttachmentRefreshed refreshed =>
            [
                new IntelligenceEvent(
                    IntelligenceEventType.AttachmentRefreshed,
                    "Session attachment source refreshed",
                    AttachmentRefresh: refreshed.Detail),
            ],

            RunCompleted completed => MapCompleted(completed, includeReasoning: true),

            RunFailed failed =>
            [
                new IntelligenceEvent(
                    IntelligenceEventType.Error,
                    failed.Error.Message,
                    failed.Error.Code) { ContextOverflow = failed.Error.ContextOverflow, FailureEvidence = failed.Error.FailureEvidence },
            ],

            RunAbandoned abandoned =>
            [
                new IntelligenceEvent(
                    IntelligenceEventType.Error,
                    abandoned.Error?.Message ?? "Turn abandoned.",
                    abandoned.Error?.Code ?? ErrorCodes.Hub.Error) { ContextOverflow = abandoned.Error?.ContextOverflow, FailureEvidence = abandoned.Error?.FailureEvidence },
            ],

            _ => [],
        };

    /// <summary>
    /// Re-materializes the arguments carried by an informational Ward record.
    /// <see cref="ApprovalRequested"/> is the retained internal TurnEvent name and flattens them to
    /// text on the way through the streaming mapper. Empty or unparsable text is omitted rather than
    /// fatal so malformed observability data cannot take down the turn.
    /// </summary>
    private static JsonElement? TryReadWardArguments(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(argumentsJson);

            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<IntelligenceEvent> MapCompleted(
        RunCompleted completed,
        bool includeReasoning)
    {
        if (includeReasoning)
        {
            foreach (Core.Intelligence.ReasoningContentSegment reasoning in completed.Reasoning)
            {
                yield return new IntelligenceEvent(
                    IntelligenceEventType.Reasoning,
                    reasoning.Text,
                    Reasoning: reasoning);
            }
        }

        yield return new IntelligenceEvent(
            IntelligenceEventType.Result,
            completed.FinalText,
            completed.Usage?.TotalTokens.ToString(CultureInfo.InvariantCulture) ?? "0",
            completed.Usage,
            FinishReason: completed.FinishReason)
        {
            Warnings = completed.Warnings,
            Notices = completed.Notices,
        };
    }
}
