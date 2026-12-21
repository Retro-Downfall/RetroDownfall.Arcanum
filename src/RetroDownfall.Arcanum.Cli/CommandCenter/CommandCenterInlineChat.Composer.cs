using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core.Configuration;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

internal sealed partial class CommandCenterInlineChat
{
    private readonly InlineComposer _composer = new();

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

                await Task.Delay(16, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            EraseComposer();
        }
    }

    private async Task<TurnTranscriptReceipt> StreamWithComposerAsync(string prompt, CancellationTokenSource turn)
    {
        DrawComposer(idle: false);

        Task<TurnTranscriptReceipt> running = runner.RunTurnAsync(prompt, state, _updates, turn.Token, this);

        try
        {
            while (!running.IsCompleted)
            {
                turn.Token.ThrowIfCancellationRequested();

                bool interrupted;

                lock (_writer)
                {
                    interrupted = !running.IsCompleted && PollComposer(idle: false) is { Outcome: CliLineReadOutcome.Interrupted };
                }

                if (interrupted)
                {
                    await turn.CancelAsync().ConfigureAwait(false);
                }

                await Task.WhenAny(running, Task.Delay(16, turn.Token)).ConfigureAwait(false);
            }

            return await running.ConfigureAwait(false);
        }
        finally
        {
            if (!running.IsCompleted)
            {
                await turn.CancelAsync().ConfigureAwait(false);

                await ((Task)running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            EraseComposer();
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

    void ICommandCenterTurnOutput.ShowProgress(string? text) => Present(() => ShowProgress(text));

    private CliLineReadResult? PollComposer(bool idle)
    {
        (int width, int height) = Size;

        string original = _composer.Text;

        int caret = _composer.Caret;

        // Drain a bounded burst so a large paste cannot starve streamed output.
        for (int i = 0; i < 512 && terminal.KeyAvailable; i++)
        {
            ConsoleKeyInfo key = terminal.ReadKey();

            if (_composer.Read(key, width - Prompt.Length, idle, state.HasOlderTranscriptEntries) is { } result)
            {
                return result;
            }
        }

        if (_size != (width, height) || caret != _composer.Caret || !ReferenceEquals(original, _composer.Text))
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

        if (!terminal.SupportsAnsi)
        {
            terminal.Write("\r" + new string(' ', _size.Width) + "\r");

            return;
        }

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
        _size = Size;

        int width = _size.Width;

        var (rows, caret, column) = _composer.Layout(width - Prompt.Length);

        string Row(int i) => TerminalTextSanitizer.SanitizeBlock(_composer.Text.Substring(rows[i].Start, rows[i].Length));

        if (!terminal.SupportsAnsi)
        {
            if (idle)
            {
                terminal.Write(Prompt + Row(caret));

                _visible = true;
            }

            return;
        }

        _belowPartial = _column > 0 || _progress is not null;

        if (_belowPartial)
        {
            terminal.WriteLine();
        }

        List<string> footer = Footer(width, idle);

        // Reserve the unfinished stream row and keep every live row addressable.
        int capacity = Math.Clamp(_size.Height - footer.Count - 3, 1, ComposerLayout.MaxContentRows);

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
        List<string> rows = [];

        StagedAttachmentSnapshot staged = state.SnapshotStaged();

        int count = staged.Paths.Length + staged.References.Length;

        if (count > 0)
        {
            string name = staged.Paths.Length == 0 ? "" : " · " + Path.GetFileName(staged.Paths[0]);

            rows.Add(Paint(TerminalCellMetrics.TruncateToCells(TerminalTextSanitizer.SanitizeLine($"Attached {count}{name}"), width), _colors.Muted));
        }

        string model = state.Model ?? "(default)";

        string provider = "";

        if (ProviderResolver.TryResolveProviderForModel(settings.CurrentValue, state.Model, out ProviderSettings? selected, out string resolved))
        {
            provider = TerminalTextSanitizer.SanitizeLine(selected!.Name);

            model = resolved;
        }

        string suffix = (provider.Length > 0 ? " · " : "") + TerminalTextSanitizer.SanitizeLine(model);

        string[] bindings = idle ? ["/ commands", "Ctrl+J newline", "Enter send"] : ["Working", "Ctrl+J newline"];

        string hints = string.Join("  ", bindings);

        int gap = width - TerminalCellMetrics.MeasureWidth(provider + suffix) - hints.Length;

        if (gap >= 2)
        {
            if (gap >= 8 && state.SessionTitle is { Length: > 0 } title && title != "Untitled")
            {
                string session = TerminalCellMetrics.TruncateToCells(TerminalTextSanitizer.SanitizeLine(title), gap - 4);

                suffix += "  " + session;

                gap -= 2 + TerminalCellMetrics.MeasureWidth(session);
            }

            rows.Add(Paint(provider, _colors.Accent) + Paint(suffix + new string(' ', gap) + hints, _colors.Muted));

            return rows;
        }

        rows.Add(Paint(TerminalCellMetrics.TruncateToCells(provider + suffix, width), _colors.Muted));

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
