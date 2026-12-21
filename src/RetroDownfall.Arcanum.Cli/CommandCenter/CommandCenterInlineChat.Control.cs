using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core.Intelligence.Models;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

internal sealed partial class CommandCenterInlineChat
{
    private enum Overlay { None, Help, Quit }

    private InlineComposer _draft = new();

    private InlineComposer? _answer;

    private InlineComposer Editor => _answer ?? _filter ?? _draft;

    private HumanPromptRequest? _question;

    private Task<HumanPromptSubmitOutcome>? _answering;

    private Overlay _overlay;

    private int _interrupt;

    private long _escapeAt;

    private CancellationToken _shutdown;

    private bool _settling;

    private string? _hint;

    private string? _lastStatus;

    private Task<Submission>? _sending;

    private readonly Dictionary<Guid, (CommandCenterWorkMessageDraft Draft, long Order)> _pending = [];

    private readonly Dictionary<Guid, InferenceWorkMessageReceiptDto> _earlyReceipts = [];

    internal void Interrupt() => Interlocked.Exchange(ref _interrupt, 1);

    private void Notice(string text)
    {
        EraseComposer();

        EndBlock();

        WriteLine(Paint(TerminalTextSanitizer.SanitizeBlock(text), _colors.Muted));
    }

    private void SyncQuestion()
    {
        HumanPromptRequest? current = human.Pending;

        if (ReferenceEquals(_question, current) || Editor.Pasting)
        {
            return;
        }

        _overlay = Overlay.None;

        _question = current;

        _answer = current is null ? null : new InlineComposer();

        // A queued question cannot own Enter until the coordinator promotes it.
        if (current is not null)
        {
            Notice($"Mage asks: {current.Question}");
        }

        _hint = null;
    }

    private string? Hint => _overlay switch
    {
        Overlay.Quit => "Quit while work is active?",
        Overlay.Help when state.Generating => "Esc closes help first. Esc or Ctrl+C stops work. Ctrl+Q asks to quit.",
        Overlay.Help => "Esc closes help. /keys lists shortcuts. Ctrl+K opens the palette.",
        _ when _question is not null => human.IsSubmitInFlight ? "Sending answer…" : human.StatusMessage,
        _ when state.StopStatus is { } stop => stop,
        _ when _sending is not null => "Sending message to the active turn…",
        _ when _settling => "Waiting for host settlement…",
        _ when _attachment is not null => "Staging attachment…",
        _ => _hint ?? state.AttachmentIndexingStatusText,
    };

    private string[] Bindings(bool idle)
    {
        if (_overlay == Overlay.Quit)
        {
            return ["Enter quit", "Esc back", "Ctrl+C stop"];
        }

        if (_overlay == Overlay.Help)
        {
            return idle
                ? ["Esc back", "Enter send", "Ctrl+J newline", "Ctrl+Q quit"]
                : ["Esc back", "Enter steer", "Ctrl+J newline", "Mage: Enter answer", "Esc keeps question", "Ctrl+C stop"];
        }

        if (_question is not null)
        {
            return ["Enter answer", "Esc keeps question", "Ctrl+C stop"];
        }

        if (_settling || state.StopStatus is not null)
        {
            return ["Ctrl+C detach", "Ctrl+Q quit"];
        }

        if (_sending is not null)
        {
            return idle ? ["Ctrl+J newline"] : ["Esc/Ctrl+C stop", "Ctrl+Q quit"];
        }

        if (state.WorkMessageDraft is not null)
        {
            return idle ? ["Enter retry", "Ctrl+Q quit"] : ["Enter retry", "Esc/Ctrl+C stop", "Ctrl+Q quit"];
        }

        if (idle)
        {
            return ["/ commands", "Ctrl+J newline", "Enter send"];
        }

        return state.GetSteeringWorkId() is null
            ? ["Working", "Esc/Ctrl+C stop", "Ctrl+Q quit", "F1 help"]
            : ["Enter steer", "Esc/Ctrl+C stop", "Ctrl+Q quit", "F1 help"];
    }

    private void HandleControl(ConsoleKey key, bool idle)
    {
        if (_menu is not null)
        {
            DismissMenu();

            return;
        }

        if (_question is not null && key != ConsoleKey.C)
        {
            return;
        }

        if (key == ConsoleKey.Escape && _overlay != Overlay.None)
        {
            _overlay = Overlay.None;

            return;
        }

        if (key == ConsoleKey.F1)
        {
            _overlay = Overlay.Help;

            return;
        }

        if (key == ConsoleKey.Q)
        {
            if (idle)
            {
                state.RequestExit = true;
            }
            else
            {
                _overlay = Overlay.Quit;
            }

            return;
        }

        _overlay = Overlay.None;

        if (idle)
        {
            if (key == ConsoleKey.Escape)
            {
                return;
            }

            _hint = _draft.Text.Length == 0 ? "Ctrl+Q to quit." : null;

            _draft.Restore("");

            return;
        }

        if (key == ConsoleKey.Escape && (_settling || state.StopStatus is not null))
        {
            return;
        }

        _ = human.TryCloseActive(HumanPromptCloseReason.Cancelled);

        if (state.CaptureTurnStop() is { } target)
        {
            // First press targets the host. A second press detaches this stream
            // without withdrawing the already dispatched request.
            _ = control.StopTurnAsync(state, target, _updates.Writer, _shutdown, keepObserving: true);
        }
    }

    private void SubmitActive(string text)
    {
        if (_question is not null)
        {
            if (!human.IsSubmitInFlight)
            {
                _answering = human.SubmitAnswerAsync(text, state.TurnTokenOr(_shutdown), _question);
            }

            return;
        }

        if (!CommandCenterSubmitText.TryPrepare(text, out string prompt, out bool slash))
        {
            return;
        }

        if (slash && _attachment is null)
        {
            ParsedShellCommand command = new ShellCommandParser().Parse(prompt);

            switch (command.Kind)
            {
                case ShellCommandKind.Exit or ShellCommandKind.Quit:
                    _overlay = Overlay.Quit;

                    break;
                case ShellCommandKind.Help or ShellCommandKind.Keys:
                    _draft.Commit();

                    _overlay = Overlay.Help;

                    break;
                case ShellCommandKind.Attach or ShellCommandKind.AttachmentsAdd:
                    _attachment = StageAsync(prompt, state.TurnTokenOr(_shutdown));

                    _draft.Commit();

                    break;
                default:
                    _hint = "Finish this turn before running that command.";

                    break;
            }

            return;
        }

        if (_settling || state.StopStatus is not null || _sending is not null || _attachment is not null)
        {
            return;
        }

        _sending = SendAsync(text, prompt, state.TurnTokenOr(_shutdown));
    }

    private Task<string>? _attachment;

    private async Task<string> StageAsync(string prompt, CancellationToken token)
    {
        // Isolate the command log from concurrent stream notices.
        CommandCenterState staging = new(new SessionLogBuffer())
        {
            SessionId = state.SessionId,
            WorkingDirectory = state.WorkingDirectory,
        };

        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        await commands.DispatchAsync(prompt, staging, token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();

        foreach (string path in staging.StagedAttachmentPaths)
        {
            state.StageAttachmentPath(path);
        }

        foreach (Guid id in staging.StagedAttachmentReferences)
        {
            state.StageAttachmentReference(id);
        }

        return staging.Log.Snapshot().Last().Text;
    }

    private sealed record Submission(
        string Status,
        long Revision,
        CommandCenterWorkMessageDraft? Draft,
        InferenceWorkMessageReceiptDto? Receipt,
        List<string> Notices);

    private async Task<Submission> SendAsync(string text, string prompt, CancellationToken token)
    {
        long revision = _draft.Revision;

        string status = "Send is unconfirmed. Your draft is still here.";

        CommandCenterWorkMessageDraft? draft = null;

        InferenceWorkMessageReceiptDto? receipt = null;

        List<string> notices = [];

        await control.SubmitWorkMessageAsync(text, prompt, state, _updates.Writer,
            message => status = message,
            (acknowledged, result) => (draft, receipt) = (acknowledged, result),
            token, notices.Add).ConfigureAwait(false);

        return new(status, revision, draft, receipt, notices);
    }

    private void Apply(Submission sent)
    {
        foreach (string notice in sent.Notices)
        {
            Notice(notice);
        }

        if (sent is not { Draft: { } draft, Receipt: { } receipt } || !state.TryClearWorkMessageDraft(draft))
        {
            Notice(sent.Status);

            return;
        }

        if (_earlyReceipts.Remove(receipt.MessageId, out var update) && receipt.State == "pending" && update.Order == receipt.Order)
        {
            receipt = update;
        }

        if (receipt.State is "pending" or "consumed" && _draft.Revision == sent.Revision
            && state.TryClearStagedIfUnchanged(draft.Staged))
        {
            _draft.Commit();
        }

        if (receipt.State == "pending")
        {
            _pending[receipt.MessageId] = (draft, receipt.Order);
        }

        Notice(CommandCenterWorkMessageDraft.DescribeState(receipt.State));
    }

    // The last inbox update may be committed after the stream closes. Query
    // only our acknowledged, still-pending message IDs on the original work.
    private async Task CheckPendingAsync(CancellationToken token)
    {
        foreach (var (draft, order) in _pending.Values.ToArray())
        {
            var result = await apiClient.GetInferenceWorkMessageAsync(
                draft.WorkId, draft.Request.MessageId, token).ConfigureAwait(false);

            if (result.IsSuccess && result.Value is { } receipt && receipt.WorkId == draft.WorkId
                && receipt.MessageId == draft.Request.MessageId && receipt.Order == order)
            {
                lock (_writer)
                {
                    Delivery(receipt);
                }
            }
        }
    }

    private void Delivery(InferenceWorkMessageReceiptDto message)
    {
        if (message.Order <= 0 || message.State is not ("held" or "consumed" or "interrupted" or "failed")
            || (message.SessionId is { } session && state.SessionId is { } current && current != session))
        {
            return;
        }

        if (!_pending.TryGetValue(message.MessageId, out var pending))
        {
            if (state.WorkMessageDraft?.Request.MessageId == message.MessageId)
            {
                _earlyReceipts[message.MessageId] = message;
            }

            return;
        }

        var (draft, order) = pending;

        if (message.WorkId != draft.WorkId || message.Order != order)
        {
            return;
        }

        _pending.Remove(message.MessageId);

        if (message.State != "consumed" && _draft.Text.Length == 0 && !_draft.Pasting
            && state.SnapshotStaged() is { Paths.Length: 0, References.Length: 0 })
        {
            _draft.Restore(draft.ComposerText);

            foreach (string path in draft.Staged.Paths)
            {
                state.StageAttachmentPath(path);
            }

            foreach (Guid id in draft.Staged.References)
            {
                state.StageAttachmentReference(id);
            }
        }

        Notice(CommandCenterWorkMessageDraft.DescribeState(message.State));
    }
}
