using System.Globalization;
using System.Text;
using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core.Intelligence.Models;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

/// <summary>Ordered, synchronous presentation on the reader's thread, including trailing token flushes.</summary>
internal interface ICommandCenterTurnOutput
{
    void WriteAssistant(string snapshot, bool complete);

    void WriteNotice(SessionLogEntry entry);

    void WriteTool(IncantationRecord record);

    void WriteWard(string note);

    void ShowProgress(string? text);

    void WriteDelivery(InferenceWorkMessageReceiptDto receipt);
}

internal sealed partial class CommandCenterInlineChat
{
    private const string Assistant = "Arcanum › ";

    private readonly HashSet<string> _outcomes = new(StringComparer.Ordinal);

    private readonly StringBuilder _run = new();

    private string? _foreground;

    private string? _progress;

    private int _offset;

    private int _column;

    private int _spaces;

    private int _lastGlyphChars;

    private bool _started;

    private bool _inCode;

    private bool _inlineCode;

    private bool _commandContinues;

    // Only committed rows count. Redrawing the composer or replacing progress
    // must never add another blank line to scrollback.
    private enum TranscriptRow { Blank, Message, Activity }

    private TranscriptRow _lastRow = TranscriptRow.Activity;

    private void SeparateTranscript()
    {
        if (_lastRow != TranscriptRow.Blank)
        {
            terminal.WriteLine();

            _lastRow = TranscriptRow.Blank;
        }
    }

    private void WriteUser(string text)
    {
        EndBlock();

        SeparateTranscript();

        string message = TerminalTextSanitizer.SanitizeBlock(text);

        WriteLine(Paint(Prompt, _colors.Accent) + message);

        _lastRow = message.EndsWith('\n') ? TranscriptRow.Blank : TranscriptRow.Message;

        SeparateTranscript();
    }

    private void WriteActivity(string text, string? color = null)
    {
        EndBlock();

        if (_lastRow == TranscriptRow.Message)
        {
            SeparateTranscript();
        }

        WriteLine(color is null ? text : Paint(text, color));

        _lastRow = text.EndsWith('\n') ? TranscriptRow.Blank : TranscriptRow.Activity;
    }

    public void WriteNotice(SessionLogEntry entry)
    {
        switch (entry.Kind)
        {
            case SessionLogEntryKind.User:
                WriteUser(entry.Text);
                break;

            case SessionLogEntryKind.Error:
                WriteActivity("Error › " + entry.Text);
                break;

            default:
                WriteActivity(entry.Text, _colors.Muted);
                break;
        }
    }

    public void WriteWard(string note) =>
        WriteActivity("  " + TerminalTextSanitizer.SanitizeLine(note), _colors.Muted);

    public void ShowProgress(string? text)
    {
        if (_column != 0 || _progress == text)
        {
            return;
        }

        ClearProgress();

        if (text is null)
        {
            return;
        }

        _progress = text;

        terminal.Write(Paint(TerminalCellMetrics.TruncateToCells(text, terminal.Width - 1), _colors.Muted));
    }

    public void WriteTool(IncantationRecord record)
    {
        if (_outcomes.Contains(record.CallId))
        {
            return;
        }

        string label = IncantationFormatter.InlineLabel(record);

        if (record.State == IncantationState.Pending)
        {
            EndBlock();

            ShowProgress("  … " + label);

            return;
        }

        _outcomes.Add(record.CallId);

        bool success = record.State == IncantationState.Succeeded;

        string mark = success ? Paint("✓", _colors.Success) : "✗";

        string result = success ? label : label + " failed";

        WriteActivity("  " + mark + " " + Paint(TerminalCellMetrics.TruncateToCells(result, terminal.Width - 5), _colors.Muted));
    }

    private void ClearProgress()
    {
        if (_progress is null)
        {
            return;
        }

        terminal.Write("\r\e[2K");

        _progress = null;
    }

    private void EndBlock()
    {
        ClearProgress();

        if (_column > 0)
        {
            terminal.WriteLine();
        }

        _column = 0;

        _lastGlyphChars = 0;

        _started = false;

        _commandContinues = false;

        _spaces = 0;
    }

    public void WriteAssistant(string snapshot, bool complete)
    {
        // Only the as-yet uncommitted suffix is formatted. The log can still replace its
        // final few characters with the truncation marker until the last flush.
        int end = complete ? snapshot.Length
            : Math.Min(snapshot.Length, state.Log.MaxAssistantChars - SessionLogBuffer.TruncationMarker.Length);

        // A lone backtick or pair at the very end can still become a fenced code block.
        // Leave just those delimiters in the snapshot for the next flush.
        if (!complete && end > _offset && snapshot[end - 1] == '`')
        {
            int start = end - 1;

            while (start > _offset && snapshot[start - 1] == '`')
            {
                start--;
            }

            end -= (end - start) % 3;
        }

        if (!complete && !_inCode && !_inlineCode)
        {
            end -= IncompleteCommand(snapshot.AsSpan(_offset, end - _offset));
        }

        if (end > _offset)
        {
            ClearProgress();

            ExtendLastGlyph(snapshot.AsSpan(0, end));

            WriteFragment(snapshot.AsSpan(_offset, end - _offset));

            _offset = end;
        }

        if (complete)
        {
            EndBlock();

            _offset = 0;

            _inCode = false;

            _inlineCode = false;
        }
    }

    // The next flush can extend a glyph already at the margin (for example 👩 + ZWJ + 💻).
    // Append its continuation in place and charge only the difference in display cells.
    private void ExtendLastGlyph(ReadOnlySpan<char> snapshot)
    {
        if (_lastGlyphChars == 0 || _spaces != 0)
        {
            return;
        }

        ReadOnlySpan<char> tail = snapshot[(_offset - _lastGlyphChars)..];

        int size = StringInfo.GetNextTextElementLength(tail);

        if (size > _lastGlyphChars)
        {
            _column += TerminalCellMetrics.MeasureGraphemeWidth(tail[..size], 0)
                - TerminalCellMetrics.MeasureGraphemeWidth(tail[.._lastGlyphChars], 0);

            _run.Append(tail[_lastGlyphChars..size]);

            _offset += size - _lastGlyphChars;

            _lastGlyphChars = size;
        }
    }

    private static int IncompleteCommand(ReadOnlySpan<char> text)
    {
        // Hold only a possible command prefix across flushes. The rest of the line can
        // enter scrollback immediately, including the first words of a long response.
        for (int size = Math.Min(text.Length, 9); size >= 2; size--)
        {
            if (size != text.Length && !char.IsWhiteSpace(text[^(size + 1)]))
            {
                continue;
            }

            if ("arcanum --".AsSpan().StartsWith(text[^size..], StringComparison.Ordinal)
                || "Ctrl+".AsSpan().StartsWith(text[^size..], StringComparison.Ordinal))
            {
                return size;
            }
        }

        return 0;
    }

    private void WriteFragment(ReadOnlySpan<char> text)
    {
        int width = terminal.Width > 0 ? terminal.Width - 1 : 79;

        int indent = width >= Assistant.Length * 2 ? Assistant.Length : 0;

        while (!text.IsEmpty)
        {
            if (text[0] == '\n')
            {
                FlushRun();

                terminal.WriteLine();

                if (_column == 0)
                {
                    _lastRow = TranscriptRow.Blank;
                }

                _column = 0;

                _lastGlyphChars = 0;

                _spaces = 0;

                _inlineCode = false;

                _commandContinues = false;

                text = text[1..];

                continue;
            }

            if (_column == 0)
            {
                if (!_started)
                {
                    SeparateTranscript();
                }

                _lastRow = TranscriptRow.Message;

                string prefix = !_started ? Assistant : new string(' ', indent);

                _started = true;

                Add(prefix, _colors.Text);

                _column = prefix.Length;
            }

            if (text[0] == ' ')
            {
                _spaces++;

                text = text[1..];

                continue;
            }

            bool fence = text.StartsWith("```", StringComparison.Ordinal);

            if (fence)
            {
                _inCode = !_inCode;
            }
            else if (!_inCode && text[0] == '`')
            {
                _lastGlyphChars = 0;

                _inlineCode = !_inlineCode;

                text = text[1..];

                continue;
            }

            int length = fence ? 3 : WordLength(text);

            ReadOnlySpan<char> word = text[..length];

            bool command = !_inCode && (_inlineCode || (_commandContinues && _spaces == 0) || word.StartsWith("arcanum --", StringComparison.Ordinal)
                || word.StartsWith("Ctrl+", StringComparison.Ordinal));

            _commandContinues = command && !_inlineCode && length == text.Length;

            string style = command ? _colors.Accent : _colors.Text;

            if (!_inCode && _spaces > 0 && _column > indent && _column + _spaces + TerminalCellMetrics.MeasureWidth(word) > width)
            {
                Wrap(indent);

                _spaces = 0;
            }

            if (_spaces > 0)
            {
                WriteCells(new string(' ', _spaces), _inlineCode ? style : _colors.Text, width, indent);

                _spaces = 0;
            }

            WriteCells(word, style, width, indent);

            text = text[length..];
        }

        FlushRun();
    }

    private static int WordLength(ReadOnlySpan<char> text)
    {
        int start = text.StartsWith("arcanum --", StringComparison.Ordinal) ? 8 : 1;

        int end = text[start..].IndexOfAny(' ', '\n', '`');

        return end < 0 ? text.Length : start + end;
    }

    private void WriteCells(ReadOnlySpan<char> word, string style, int width, int indent)
    {
        while (!word.IsEmpty)
        {
            int size = StringInfo.GetNextTextElementLength(word);

            int cells = TerminalCellMetrics.MeasureGraphemeWidth(word[..size], _column);

            if (_column > indent && _column + cells > width)
            {
                Wrap(indent);
            }

            Add(word[..size], style);

            _lastGlyphChars = size;

            _column += cells;

            word = word[size..];
        }
    }

    private void Wrap(int indent)
    {
        FlushRun();

        terminal.WriteLine();

        Add(new string(' ', indent), _colors.Text);

        _column = indent;
    }

    private void Add(ReadOnlySpan<char> text, string style)
    {
        if (style != _foreground)
        {
            FlushRun();

            _foreground = style;
        }

        _run.Append(text);
    }

    private void FlushRun()
    {
        if (_run.Length > 0)
        {
            terminal.Write(Paint(_run.ToString(), _foreground!));

            _run.Clear();
        }
    }
}
