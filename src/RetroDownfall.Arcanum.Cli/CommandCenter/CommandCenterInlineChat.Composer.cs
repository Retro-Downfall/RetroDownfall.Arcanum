using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence.Models;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

internal sealed partial class CommandCenterInlineChat
{
    private const int MaxContentRows = 10;

    private Guid? _lastWork;

    private readonly Lock _writer = new();

    private (int Width, int Height) _size;

    private readonly List<int> _rowCells = [];

    private int _caretColumn;

    private bool _visible;

    private bool _belowPartial;

    private (int Width, int Height) Size => (Math.Max(10, terminal.Width - 1), Math.Max(1, terminal.Height));

    private async Task<CliLineReadResult> ReadPromptAsync(CancellationToken cancellationToken)
    {
        try
        {
            DrawComposer(idle: true);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (PollComposer(idle: true) is { } result)
                {
                    return result;
                }

                if (_idleAction is { } action)
                {
                    _idleAction = null;

                    EraseComposer();

                    await action(cancellationToken).ConfigureAwait(false);

                    if (state.RequestExit)
                    {
                        return new(CliLineReadOutcome.EndOfInput, null, false);
                    }

                    DrawComposer(idle: true);

                    continue;
                }

                await WaitForInputOrUpdateAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            CancelRefresh();

            EraseComposer();
        }
    }

    private async Task StreamWithComposerAsync(string prompt, CancellationTokenSource turn, bool replay)
    {
        _settling = false;

        _hint = null;

        DrawComposer(idle: false);

        Task<TurnTranscriptReceipt> running = runner.RunTurnAsync(prompt, state, _updates.Writer, turn.Token, this, replay);

        Task? refresh = null;

        try
        {
            while (!running.IsCompleted && !turn.IsCancellationRequested)
            {
                lock (_writer)
                {
                    PollComposer(idle: false);
                }

                await WaitForInputOrUpdateAsync(turn.Token).ConfigureAwait(false);
            }

            TurnTranscriptReceipt receipt = await running.ConfigureAwait(false);

            _settling = true;

            Task settlement = state.FinishTurnResponse(turn);

            if (!turn.IsCancellationRequested && state.StopStatus is null && !receipt.DurableResult
                && state.ReadStopTarget(turn).WorkId is { } workId)
            {
                settlement = ObserveDisconnectedAsync(turn, workId);
            }

            while (!turn.IsCancellationRequested)
            {
                lock (_writer)
                {
                    PollComposer(idle: false);
                }

                if (settlement.IsCompleted && _sending is null && _attachment is null && _answering is null)
                {
                    await settlement.ConfigureAwait(false);

                    refresh ??= FinishTranscriptAsync(receipt, turn.Token);

                    if (refresh.IsCompleted)
                    {
                        await refresh.ConfigureAwait(false);

                        attachmentDriftMonitor.RequestRefresh();

                        break;
                    }
                }

                await WaitForInputOrUpdateAsync(turn.Token).ConfigureAwait(false);
            }

            if (turn.IsCancellationRequested)
            {
                Notice("Client detached. Host settlement is unconfirmed.");
            }
            else if (state.StopStatus is { } outcome && outcome != receipt.ReportedStop)
            {
                Notice(outcome);
            }
        }
        catch (OperationCanceledException) when (turn.IsCancellationRequested && !_shutdown.IsCancellationRequested)
        {
            Notice("Client detached. Host settlement is unconfirmed.");
        }
        finally
        {
            if (!running.IsCompleted || refresh is { IsCompleted: false }
                || _answering is not null || _attachment is not null || _sending is not null)
            {
                await turn.CancelAsync().ConfigureAwait(false);

                await ((Task)running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

                foreach (Task? pending in new Task?[] { _sending, _answering, _attachment, refresh })
                {
                    if (pending is not null)
                    {
                        await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }
                }
            }

            if (_sending is { IsCompletedSuccessfully: true } finished)
            {
                Apply(finished.Result);
            }

            _sending = null;

            _answering = null;

            _attachment = null;

            _settling = false;

            _earlyReceipts.Clear();

            _hint = null;

            SyncQuestion();

            EraseComposer();
        }
    }

    private async Task ObserveDisconnectedAsync(CancellationTokenSource turn, Guid workId)
    {
        CancellationToken token = turn.Token;

        while (!token.IsCancellationRequested)
        {
            var status = await apiClient.GetInferenceWorkAsync(workId, token).ConfigureAwait(false);

            if (status.IsFailure || status.Value.WorkId != workId)
            {
                state.ShowStopStatus(turn, "Host settlement unconfirmed. Retrying…");

                await Task.Delay(500, token).ConfigureAwait(false);

                continue;
            }

            if (status.Value.State is not ("running" or "preparing" or "settling" or "stopRequested"))
            {
                state.ShowStopStatus(turn, CommandCenterWorkControl.DescribeSettlement(status.Value));

                return;
            }

            await Task.Delay(250, token).ConfigureAwait(false);
        }
    }

    // Serialize the stream and keyboard at the terminal boundary. No writer holds
    // this lock while awaiting a provider, the next keystroke or a timer.
    private void Present(Action write)
    {
        lock (_writer)
        {
            EraseComposer();

            write();

            DrawComposer(idle: false);
        }
    }

    void ICommandCenterTurnOutput.WriteAssistant(string snapshot, bool complete) =>
        Present(() => WriteAssistant(snapshot, complete));

    void ICommandCenterTurnOutput.WriteTool(IncantationRecord record) => Present(() => WriteTool(record));

    void ICommandCenterTurnOutput.WriteNotice(SessionLogEntry entry) => Present(() => WriteNotice(entry));

    void ICommandCenterTurnOutput.WriteWard(string note) => Present(() => WriteWard(note));

    void ICommandCenterTurnOutput.WriteDelivery(InferenceWorkMessageReceiptDto receipt) =>
        Present(() => Delivery(receipt));

    void ICommandCenterTurnOutput.ShowProgress(string? text) => Present(() => ShowProgress(text));

    private CliLineReadResult? PollComposer(bool idle)
    {
        while (_attachmentNotices.TryDequeue(out var notice))
        {
            if (notice.Binding == state.AttachmentBinding)
            {
                Notice(notice.Text);
            }
        }

        (int width, int height) = Size;

        MenuKind? previousMenu = _menu;

        int selected = _selected;

        InlineComposer original = Editor;

        string before = original.Text;

        int caret = original.Caret;

        SyncQuestion();

        if (_sending is { IsCompleted: true } send)
        {
            _sending = null;

            Apply(send.GetAwaiter().GetResult());
        }

        if (_attachment is { IsCompleted: true } stage)
        {
            _attachment = null;

            Notice(stage.GetAwaiter().GetResult());
        }

        if (_answering is { IsCompleted: true } answer)
        {
            _answering = null;

            if (answer.GetAwaiter().GetResult() == HumanPromptSubmitOutcome.Accepted)
            {
                Notice("Answer submitted.");
            }
        }

        if (Interlocked.Exchange(ref _interrupt, 0) != 0)
        {
            HandleControl(ConsoleKey.C, idle);
        }

        // A lone Esc is an action. Allow the remainder of a split CSI sequence,
        // bracketed paste or Option+Enter to arrive before treating it as Stop.
        if (Editor.EscapePending && Environment.TickCount64 - _escapeAt >= 50)
        {
            Editor.ClearEscape();

            HandleControl(ConsoleKey.Escape, idle);
        }

        for (int i = 0; i < 512 && !state.RequestExit && terminal.KeyAvailable; i++)
        {
            ConsoleKeyInfo raw = terminal.ReadKey();

            if (Editor.EscapePending && raw.KeyChar is not ('[' or 'O' or '\r' or '\n'))
            {
                Editor.ClearEscape();

                HandleControl(ConsoleKey.Escape, idle);
            }

            if (Editor.Decode(raw) is not { } key)
            {
                if (_menu is not null && !ReferenceEquals(before, Editor.Text))
                {
                    // A bracketed paste changes the text inside Decode. Paint its
                    // matches before consuming a queued Enter against a stale row.
                    FilterEdited();

                    break;
                }

                if (Editor.EscapePending)
                {
                    _escapeAt = Environment.TickCount64;
                }

                continue;
            }

            if (idle && _sending is null && _overlay == Overlay.None && HandleMenuKey(key))
            {
                break;
            }

            if (key.Key == ConsoleKey.F1 || (key.Modifiers.HasFlag(ConsoleModifiers.Control)
                && key.Key is ConsoleKey.Q or ConsoleKey.C))
            {
                HandleControl(key.Key, idle);

                break;
            }

            if (_overlay != Overlay.None)
            {
                if (_overlay == Overlay.Quit && key.Key == ConsoleKey.Enter && key.Modifiers == 0)
                {
                    state.RequestExit = true;

                    state.TryCancelTurn();
                }

                break;
            }

            if (human.IsSubmitInFlight || !ReferenceEquals(_question, human.Pending))
            {
                break;
            }

            _hint = null;

            if (Editor.Read(key, width - Prompt.Length, idle, state.HasOlderTranscriptEntries) is not { } result)
            {
                continue;
            }

            if (idle && _sending is null && (result.Outcome != CliLineReadOutcome.Submitted
                || state.WorkMessageDraft is null || ShellCommandParser.IsSlash(result.Line ?? "")))
            {
                return result;
            }

            if (result.Outcome == CliLineReadOutcome.Submitted)
            {
                SubmitActive(result.Line!);
            }

            break;
        }

        if (state.RequestExit && idle)
        {
            return new(CliLineReadOutcome.EndOfInput, null, false);
        }

        if (_idleAction is not null)
        {
            return null;
        }

        FinishRefresh();

        if (!_visible || previousMenu != _menu || selected != _selected || _size != (width, height) || caret != Editor.Caret || !ReferenceEquals(before, Editor.Text)
            || !ReferenceEquals(original, Editor) || _lastStatus != Hint || _lastWork != state.GetSteeringWorkId())
        {
            EraseComposer();

            DrawComposer(idle);
        }

        return null;
    }

    private void EraseComposer()
    {
        if (!_visible)
        {
            return;
        }

        _visible = false;

        int above = _rowCells.Count;

        int columns = terminal.Width;

        if (columns > 0 && columns <= _size.Width && terminal.ReflowsOnResize)
        {
            // Only rows above the insertion point and the prefix of its own row
            // can push the cursor down during a terminal reflow.
            foreach (int cells in _rowCells)
            {
                above += (cells - 1) / columns;
            }

            above += _caretColumn / columns;
        }

        // Some terminals move the screen into scrollback for ED at (0,0).
        // Erase the top rule separately and start ED one cell to the right.
        terminal.Write($"\r\e[{above}A\e[2K\e[1C\e[0J\r");

        if (_belowPartial)
        {
            terminal.Write("\e[1A\r");

            if (_column > 0)
            {
                terminal.Write($"\e[{Math.Min(_column, Size.Width)}C");
            }
        }
    }

    private void DrawComposer(bool idle)
    {
        SyncQuestion();

        if (idle)
        {
            SeparateTranscript();
        }

        _lastWork = state.GetSteeringWorkId();

        _lastStatus = Hint;

        _size = Size;

        int width = _size.Width;

        var (rows, caret, column) = Editor.Layout(width - Prompt.Length);

        string Row(int i) => TerminalTextSanitizer.SanitizeBlock(Editor.Text.Substring(rows[i].Start, rows[i].Length));

        _belowPartial = _column > 0 || _progress is not null;

        if (_belowPartial)
        {
            terminal.WriteLine();
        }

        List<string> footer = Footer(width, idle);

        // Reserve the unfinished stream row and keep every live row addressable.
        int capacity = Math.Clamp(_size.Height - footer.Count - 3, 1, MaxContentRows);

        int first = Math.Max(0, caret - capacity + 1);

        int end = Math.Min(rows.Count, first + capacity);

        string rule = Paint(new string('─', width), _colors.Rule);

        _rowCells.Clear();

        _rowCells.Add(width);

        WriteLine(rule);

        for (int i = first; i < end; i++)
        {
            string row = Row(i);

            if (i < caret)
            {
                _rowCells.Add(Prompt.Length + TerminalCellMetrics.MeasureWidth(row));
            }

            WriteLine((i == first ? Paint(Prompt, _colors.Accent) : new string(' ', Prompt.Length)) + row);
        }

        WriteLine(rule);

        terminal.Write(string.Join(Environment.NewLine, footer));

        _caretColumn = Prompt.Length + column;

        terminal.Write($"\r\e[{end - caret + footer.Count}A\e[{_caretColumn}C");

        _visible = true;
    }

    private List<string> Footer(int width, bool idle)
    {
        if (_menu is { } kind)
        {
            return MenuRows(kind, width);
        }

        List<string> rows = [];

        StagedAttachmentSnapshot staged = state.SnapshotStaged();

        int count = staged.Paths.Length + staged.References.Length;

        if (_lastStatus is { } message)
        {
            rows.Add(Paint(TerminalCellMetrics.TruncateToCells(TerminalTextSanitizer.SanitizeLine(message), width), _colors.Muted));
        }

        if (count > 0 && _question is null)
        {
            string name = staged.Paths.Length == 0 ? "" : " · " + Path.GetFileName(staged.Paths[0]);

            rows.Add(Paint(TerminalCellMetrics.TruncateToCells(TerminalTextSanitizer.SanitizeLine($"Attached {count}{name}"), width), _colors.Muted));
        }

        string model = state.Model ?? "(default)";

        string provider = TerminalTextSanitizer.SanitizeLine(state.ModelListing);

        if (ProviderResolver.TryResolveProviderForModel(settings.CurrentValue, state.Model, out ProviderSettings? selected, out string resolved))
        {
            provider = TerminalTextSanitizer.SanitizeLine(selected!.Name);

            model = resolved;
        }

        model = TerminalTextSanitizer.SanitizeLine(model);

        string suffix = (provider.Length > 0 ? " · " : "") + model;

        string[] bindings = Bindings(idle);

        string hints = string.Join("  ", bindings);

        int identityWidth = TerminalCellMetrics.MeasureWidth(provider + suffix);

        int gap = width - identityWidth - hints.Length;

        if (gap >= 2)
        {
            if (gap >= 8 && state.SessionTitle is { Length: > 0 } title && title != "Untitled")
            {
                string session = TerminalTextSanitizer.SanitizeLine(title);

                int cells = TerminalCellMetrics.MeasureWidth(session);

                if (cells <= gap - 4)
                {
                    suffix += "  " + session;

                    gap -= 2 + cells;
                }
            }

            rows.Add(Paint(provider, _colors.Accent) + Paint(suffix + new string(' ', gap) + hints, _colors.Muted));

            return rows;
        }

        // Keep the model visible even when a long provider would crowd it out.
        string identity = identityWidth <= width ? provider + suffix : model;

        rows.Add(Paint(TerminalCellMetrics.TruncateToCells(identity, width), _colors.Muted));

        string line = "";

        foreach (string binding in bindings)
        {
            if (line.Length > 0 && line.Length + 2 + binding.Length > width)
            {
                rows.Add(Paint(line, _colors.Muted));

                line = "";
            }

            line += (line.Length > 0 ? "  " : "") + binding;
        }

        rows.Add(Paint(line, _colors.Muted));

        return rows;
    }
}
