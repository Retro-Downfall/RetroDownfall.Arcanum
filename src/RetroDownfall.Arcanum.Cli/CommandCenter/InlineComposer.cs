using System.Globalization;
using System.Text;
using RetroDownfall.Arcanum.Cli.UX;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

/// <summary>Indices always refer to the draft. Physical rows are disposable projections of it.</summary>
internal sealed class InlineComposer
{
    private const string PasteEnd = "\e[201~";

    private const int HistoryLimit = 100;

    private readonly List<string> _history = [];

    private int _historyIndex;

    private (string Text, int Caret) _scratch;

    private string _escape = "";

    private StringBuilder? _paste;

    public long Revision { get; private set; }

    public string Text
    {
        get;
        private set
        {
            field = value;

            Revision++;
        }
    } = "";

    public int Caret { get; private set; }

    public bool Pasting => _paste is not null;

    public bool EscapePending => _escape == "\e";

    public void ClearEscape() => _escape = "";

    public void Restore(string text) => (Text, Caret) = (text, text.Length);

    public ConsoleKeyInfo? Decode(ConsoleKeyInfo key)
    {
        char c = key.KeyChar;

        if (_paste is not null)
        {
            _paste.Append(c);

            if (_paste.Length >= PasteEnd.Length && c == '~'
                && _paste.ToString(_paste.Length - PasteEnd.Length, PasteEnd.Length) == PasteEnd)
            {
                string value = _paste.ToString(0, _paste.Length - PasteEnd.Length).ReplaceLineEndings("\n");

                Insert(TerminalTextSanitizer.SanitizeDraft(value));

                _paste = null;
            }

            return null;
        }

        if ((c == '\e' || _escape.Length > 0) && DecodeEscape(c, ref key))
        {
            return null;
        }

        // ConPTY in VT input mode supplies characters without console key codes.
        if (key.Key == ConsoleKey.None)
        {
            key = c switch
            {
                '\r' => Native(ConsoleKey.Enter),
                '\b' or '\x7f' => Native(ConsoleKey.Backspace),
                '\x03' => Native(ConsoleKey.C, control: true),
                '\x04' => Native(ConsoleKey.D, control: true),
                '\t' => Native(ConsoleKey.Tab),
                '\x05' => Native(ConsoleKey.E, control: true),
                '\x07' => Native(ConsoleKey.G, control: true),
                '\x0b' => Native(ConsoleKey.K, control: true),
                '\x0e' => Native(ConsoleKey.N, control: true),
                '\x0f' => Native(ConsoleKey.O, control: true),
                '\x12' => Native(ConsoleKey.R, control: true),
                '\x14' => Native(ConsoleKey.T, control: true),
                '\x11' => Native(ConsoleKey.Q, control: true),
                '\x15' => Native(ConsoleKey.U, control: true),
                '\x17' => Native(ConsoleKey.W, control: true),
                _ => key,
            };
        }

        return key;
    }

    public CliLineReadResult? Read(ConsoleKeyInfo key, int width, bool idle, bool hasOlder)
    {
        char c = key.KeyChar;

        bool control = key.Modifiers.HasFlag(ConsoleModifiers.Control);

        if (c == '\n' || (control && key.Key == ConsoleKey.J)
            || (key.Key == ConsoleKey.Enter && key.Modifiers != 0))
        {
            Insert("\n");
        }
        else if (key.Key == ConsoleKey.Enter)
        {
            string line = Text;

            return new(CliLineReadOutcome.Submitted, line, false);
        }
        else if (control && key.Key == ConsoleKey.C)
        {
            return new(CliLineReadOutcome.Interrupted, null, Text.Length > 0);
        }
        else if (control && key.Key == ConsoleKey.D && Text.Length == 0 && idle)
        {
            return new(CliLineReadOutcome.EndOfInput, null, false);
        }
        else if (key.Modifiers == ConsoleModifiers.Control && key.Key == ConsoleKey.PageUp && idle && hasOlder && Text.Length == 0)
        {
            return new(CliLineReadOutcome.OlderPage, null, false);
        }
        else if (control && key.Key == ConsoleKey.U)
        {
            (Text, Caret) = ("", 0);
        }
        else if (key.Key == ConsoleKey.Backspace || (control && key.Key == ConsoleKey.W))
        {
            int start = Previous(control);

            Text = Text.Remove(start, Caret - start);

            Caret = start;
        }
        else if (key.Key == ConsoleKey.Delete)
        {
            Text = Text.Remove(Caret, Next(control) - Caret);
        }
        else if (key.Key == ConsoleKey.LeftArrow)
        {
            Caret = Previous(control);
        }
        else if (key.Key == ConsoleKey.RightArrow)
        {
            Caret = Next(control);
        }
        else if (key.Key == ConsoleKey.Home)
        {
            Caret = control ? 0 : Text.AsSpan(0, Caret).LastIndexOf('\n') + 1;
        }
        else if (key.Key == ConsoleKey.End)
        {
            int end = Text.IndexOf('\n', Caret);

            Caret = control || end < 0 ? Text.Length : end;
        }
        else if (key.Key is ConsoleKey.UpArrow or ConsoleKey.DownArrow)
        {
            MoveVertical(width, key.Key == ConsoleKey.UpArrow ? -1 : 1);
        }
        else if (!char.IsControl(c))
        {
            Insert(c.ToString());
        }

        return null;
    }

    public void Commit()
    {
        string line = Text;

        if (!string.IsNullOrWhiteSpace(line) && (_history.Count == 0 || _history[^1] != line))
        {
            if (_history.Count == HistoryLimit)
            {
                _history.RemoveAt(0);
            }

            _history.Add(line);
        }

        _historyIndex = _history.Count;

        _scratch = ("", 0);

        (Text, Caret) = ("", 0);
    }

    private static ConsoleKeyInfo Native(ConsoleKey key, bool control = false) =>
        new('\0', key, shift: false, alt: false, control);

    private bool DecodeEscape(char c, ref ConsoleKeyInfo key)
    {
        if (c == '\e')
        {
            _escape = "\e";

            return true;
        }

        string sequence = _escape + c;

        _escape = "";

        switch (sequence)
        {
            case "\e[200~":
                _paste = new StringBuilder();

                return true;
            case "\e\r" or "\e\n" or "\e[13;2u" or "\e[13;3u" or "\e[13;5u" or "\e[106;5u":
                Insert("\n");

                return true;
        }

        if (sequence is "\e[" or "\eO" || (sequence.Length is > 2 and < 20 && c is >= '0' and <= '9' or ';'))
        {
            _escape = sequence;

            return true;
        }

        if (sequence.Length == 2)
        {
            return false;
        }

        ConsoleKey decoded = sequence switch
        {
            "\e[A" or "\eOA" => ConsoleKey.UpArrow,
            "\e[B" or "\eOB" => ConsoleKey.DownArrow,
            "\e[C" or "\eOC" or "\e[1;5C" => ConsoleKey.RightArrow,
            "\e[D" or "\eOD" or "\e[1;5D" => ConsoleKey.LeftArrow,
            "\e[H" or "\eOH" or "\e[1~" or "\e[1;5H" => ConsoleKey.Home,
            "\e[F" or "\eOF" or "\e[4~" or "\e[1;5F" => ConsoleKey.End,
            "\e[3~" or "\e[3;5~" => ConsoleKey.Delete,
            "\e[Z" => ConsoleKey.Tab,
            "\e[5~" or "\e[5;5~" => ConsoleKey.PageUp,
            "\e[6~" or "\e[6;5~" => ConsoleKey.PageDown,
            "\e[15~" => ConsoleKey.F5,
            "\eOP" or "\e[11~" => ConsoleKey.F1,
            _ => ConsoleKey.None,
        };

        key = decoded == ConsoleKey.Tab
            ? new ConsoleKeyInfo('\0', decoded, shift: true, alt: false, control: false)
            : Native(decoded, control: sequence.Contains(";5", StringComparison.Ordinal));

        return decoded == ConsoleKey.None;
    }

    private void Insert(string value)
    {
        Text = Text.Insert(Caret, value);

        Caret += value.Length;
    }

    private int Previous(bool word)
    {
        if (Caret == 0)
        {
            return 0;
        }

        if (!word)
        {
            return StringInfo.ParseCombiningCharacters(Text[..Caret])[^1];
        }

        int i = Caret;

        while (i > 0 && char.IsWhiteSpace(Text[i - 1]))
        {
            i--;
        }

        while (i > 0 && !char.IsWhiteSpace(Text[i - 1]))
        {
            i--;
        }

        return i;
    }

    private int Next(bool word)
    {
        if (!word)
        {
            return Caret + StringInfo.GetNextTextElementLength(Text.AsSpan(Caret));
        }

        int i = Caret;

        while (i < Text.Length && !char.IsWhiteSpace(Text[i]))
        {
            i++;
        }

        while (i < Text.Length && char.IsWhiteSpace(Text[i]))
        {
            i++;
        }

        return i;
    }

    private void MoveVertical(int width, int direction)
    {
        var (rows, row, column) = Layout(width);

        int target = row + direction;

        if (target >= 0 && target < rows.Count)
        {
            var (start, length) = rows[target];

            Caret = column == 0 ? start : start + TerminalCellMetrics.TakeCells(
                Text.Substring(start, length), 0, column, forceProgress: false).EndIndex;

            return;
        }

        int index = _historyIndex + direction;

        if (index < 0 || index > _history.Count)
        {
            return;
        }

        if (_historyIndex == _history.Count)
        {
            _scratch = (Text, Caret);
        }

        _historyIndex = index;

        (Text, Caret) = index == _history.Count ? _scratch : (_history[index], _history[index].Length);
    }

    public sealed record Projection(List<(int Start, int Length)> Rows, int Row, int Column);

    private (string Text, int Caret, int Width, Projection? View) _last;

    public Projection Layout(int width)
    {
        // A provider flush usually changes only the transcript above the draft.
        if (_last.View is { } view && ReferenceEquals(Text, _last.Text) && Caret == _last.Caret && width == _last.Width)
        {
            return view;
        }

        List<(int Start, int Length)> rows = [];

        int row = 0;

        int start = 0;

        int cells = 0;

        for (int i = 0; i < Text.Length;)
        {
            int size = StringInfo.GetNextTextElementLength(Text.AsSpan(i));

            int glyph = TerminalCellMetrics.MeasureGraphemeWidth(Text.AsSpan(i, size), cells);

            if (Text[i] == '\n' || (cells > 0 && cells + glyph > width))
            {
                rows.Add((start, i - start));

                if (Text[i] == '\n')
                {
                    i += size;
                }

                start = i;

                if (start <= Caret)
                {
                    row = rows.Count;
                }

                cells = 0;

                continue;
            }

            cells += glyph;

            i += size;
        }

        rows.Add((start, Text.Length - start));

        int from = rows[row].Start;

        Projection result = new(rows, row, TerminalCellMetrics.MeasureWidth(Text.AsSpan(from, Caret - from)));

        _last = (Text, Caret, width, result);

        return result;
    }
}
