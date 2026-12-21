using RetroDownfall.Arcanum.Cli.CommandCenter;
using RetroDownfall.Arcanum.Cli.UX;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

public sealed class CommandCenterKeyDecodingTests
{
    [Theory]
    [InlineData("\n")]
    [InlineData("\e\r")]
    [InlineData("\e\n")]
    [InlineData("\e[13;2u")]
    [InlineData("\e[13;3u")]
    [InlineData("\e[13;5u")]
    [InlineData("\e[106;5u")]
    public void Modified_enter_and_ctrl_j_insert_at_the_caret_until_a_carriage_return_submits(string newline)
    {
        InlineComposer editor = new();

        foreach (char c in "ab\e[D" + newline + "!")
        {
            Assert.Null(Read(editor, Raw(c)));
        }

        Assert.Equal("a\n!b", editor.Text);

        Assert.Equal(3, editor.Caret);

        Assert.Equal(new CliLineReadResult(CliLineReadOutcome.Submitted, "a\n!b", false), Read(editor, Raw('\r')));
    }

    [Theory]
    [InlineData(ConsoleKey.Enter, ConsoleModifiers.Alt)]
    [InlineData(ConsoleKey.Enter, ConsoleModifiers.Shift)]
    [InlineData(ConsoleKey.Enter, ConsoleModifiers.Control)]
    [InlineData(ConsoleKey.J, ConsoleModifiers.Control)]
    public void Native_modified_enter_and_ctrl_j_insert_a_line_break(ConsoleKey key, ConsoleModifiers modifiers)
    {
        InlineComposer editor = new();

        ConsoleKeyInfo newline = new(
            key == ConsoleKey.Enter ? '\r' : '\n',
            key,
            modifiers.HasFlag(ConsoleModifiers.Shift),
            modifiers.HasFlag(ConsoleModifiers.Alt),
            modifiers.HasFlag(ConsoleModifiers.Control));

        Assert.Null(Read(editor, new ConsoleKeyInfo('j', ConsoleKey.J, false, false, false)));

        Assert.Null(Read(editor, newline));

        Assert.Equal("j\n", editor.Text);

        Assert.Equal(
            new CliLineReadResult(CliLineReadOutcome.Submitted, "j\n", false),
            Read(editor, new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false)));
    }

    [Fact]
    public void Unrecognized_escape_sequences_and_ctrl_m_do_not_insert_or_submit()
    {
        InlineComposer editor = new();

        editor.Restore("draft");

        foreach (char c in "\e[27;5;13~")
        {
            Assert.Null(Read(editor, Raw(c)));
        }

        Assert.Null(Read(editor, new ConsoleKeyInfo('\r', ConsoleKey.M, false, false, true)));

        Assert.Equal("draft", editor.Text);
    }

    [Theory]
    [InlineData("\eOP", ConsoleKey.F1, (ConsoleModifiers)0)]
    [InlineData("\e[15~", ConsoleKey.F5, (ConsoleModifiers)0)]
    [InlineData("\e[Z", ConsoleKey.Tab, ConsoleModifiers.Shift)]
    [InlineData("\e[5;5~", ConsoleKey.PageUp, ConsoleModifiers.Control)]
    [InlineData("\e[6;5~", ConsoleKey.PageDown, ConsoleModifiers.Control)]
    [InlineData("\x03", ConsoleKey.C, ConsoleModifiers.Control)]
    [InlineData("\x05", ConsoleKey.E, ConsoleModifiers.Control)]
    [InlineData("\x07", ConsoleKey.G, ConsoleModifiers.Control)]
    [InlineData("\x0b", ConsoleKey.K, ConsoleModifiers.Control)]
    [InlineData("\x0e", ConsoleKey.N, ConsoleModifiers.Control)]
    [InlineData("\x0f", ConsoleKey.O, ConsoleModifiers.Control)]
    [InlineData("\x11", ConsoleKey.Q, ConsoleModifiers.Control)]
    [InlineData("\x12", ConsoleKey.R, ConsoleModifiers.Control)]
    [InlineData("\x14", ConsoleKey.T, ConsoleModifiers.Control)]
    public void Virtual_terminal_shortcuts_decode_once_and_leave_the_draft_alone(
        string sequence,
        ConsoleKey key,
        ConsoleModifiers modifiers)
    {
        InlineComposer editor = new();

        editor.Restore("draft");

        foreach (char c in sequence[..^1])
        {
            Assert.Null(editor.Decode(Raw(c)));
        }

        ConsoleKeyInfo? decoded = editor.Decode(Raw(sequence[^1]));

        Assert.NotNull(decoded);

        Assert.Equal(key, decoded.Value.Key);

        Assert.Equal(modifiers, decoded.Value.Modifiers);

        Assert.Equal("draft", editor.Text);
    }

    [Fact]
    public void Bracketed_paste_normalizes_line_endings_and_never_submits_a_partial_message()
    {
        InlineComposer editor = new();

        foreach (char c in "\e[200~first\r\nsecond\rlast\n\e[201~")
        {
            Assert.Null(Read(editor, Raw(c)));
        }

        Assert.False(editor.Pasting);

        Assert.Equal("first\nsecond\nlast\n", editor.Text);
    }

    private static ConsoleKeyInfo Raw(char c) => new(c, ConsoleKey.None, false, false, false);

    private static CliLineReadResult? Read(InlineComposer editor, ConsoleKeyInfo key) =>
        editor.Decode(key) is { } decoded ? editor.Read(decoded, width: 40, idle: true, hasOlder: false) : null;
}
