using RetroDownfall.Arcanum.Cli.CommandCenter;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

public sealed class CommandCenterTranscriptRenderingTests
{
    /// <summary>
    /// Model output is attacker-influenced (a fetched page can carry an OSC 52 clipboard write or a
    /// title change), and the transcript hands its lines to the terminal. Streamed text must be
    /// control-stripped where it enters the buffer.
    /// </summary>
    [Fact]
    public void Escape_sequences_in_streamed_assistant_text_never_reach_the_transcript_lines()
    {
        SessionLogBuffer log = new();

        SessionLogEntry entry = log.Append(SessionLogEntryKind.Assistant, "hello", streaming: true);

        log.UpdateStreaming(entry, "hello\u001b]52;c;AAAA\u0007\u001b[31m world");

        string text = log.RenderPlainText();

        Assert.DoesNotContain('\u001b', text);

        Assert.DoesNotContain('\u0007', text);

        Assert.Contains("hello world", text, StringComparison.Ordinal);
    }

    public static TheoryData<string> EveryTextIngressPath() =>
        ["append", "insert-before", "update-streaming", "complete-streaming", "history"];

    [Theory]
    [MemberData(nameof(EveryTextIngressPath))]
    public void Every_path_that_stores_text_strips_control_characters(string path)
    {
        const string hostile = "a\u001b]0;pwned\u0007b\rc\u007fd\u009be\u0085f";
        SessionLogBuffer log = new();
        SessionLogEntry anchor = log.Append(SessionLogEntryKind.Assistant, "anchor", streaming: true);

        switch (path)
        {
            case "append":
                _ = log.Append(SessionLogEntryKind.Status, hostile);
                break;
            case "insert-before":
                _ = log.InsertBefore(anchor, SessionLogEntryKind.Reasoning, hostile);
                break;
            case "update-streaming":
                log.UpdateStreaming(anchor, hostile);
                break;
            case "complete-streaming":
                log.CompleteStreaming(anchor, hostile);
                break;
            case "history":
                log.ReplaceWithApiHistory([(SessionLogEntryKind.Assistant, hostile, null)], showOlderMessagesMarker: false);
                break;
            default:
                throw new InvalidOperationException(path);
        }

        string stored = string.Concat(log.Snapshot().Select(static entry => entry.Text));
        Assert.DoesNotContain(stored, static c => c < ' ' && c != '\n' || c is '\u007f' or (>= '\u0080' and <= '\u009f'));
        Assert.Equal("abcdef", log.Snapshot().Select(static entry => entry.Text).First(static text => text.Contains("abcdef", StringComparison.Ordinal)));
    }

    [Fact]
    public void Newlines_survive_and_tabs_expand_to_the_next_tab_stop()
    {
        SessionLogBuffer log = new();
        SessionLogEntry entry = log.Append(SessionLogEntryKind.Assistant, "a\tb\nc\r\nd");

        Assert.Equal("a" + new string(' ', TerminalCellMetrics.TabStop - 1) + "b\nc\nd", entry.Text);
    }

    [Fact]
    public void Text_without_control_characters_keeps_its_instance()
    {
        SessionLogBuffer log = new();
        string clean = "plain streamed answer\nwith two lines and glyphs 你好 🜁";

        SessionLogEntry entry = log.Append(SessionLogEntryKind.Assistant, clean, streaming: true);
        Assert.Same(clean, entry.Text);

        string update = "plain streamed answer\nwith two lines and more";
        log.UpdateStreaming(entry, update);
        Assert.Same(update, entry.Text);
    }

    [Fact]
    public void TruncateToCells_clips_by_display_width_not_code_units()
    {
        // Header truncation: ten ideographs are 20 cells, so a 10-cell budget keeps five.
        string cjk = string.Concat(Enumerable.Repeat("章", 10));
        string clipped = TerminalCellMetrics.TruncateToCells(cjk, 10);

        Assert.Equal(5, clipped.Length);
        Assert.Equal(10, TerminalCellMetrics.MeasureWidth(clipped));

        string symbols = string.Concat(Enumerable.Repeat("🜁", 6));
        string clippedSymbols = TerminalCellMetrics.TruncateToCells(symbols, 5);

        Assert.Equal(1, TerminalCellMetrics.MeasureWidth("🜁"));
        Assert.Equal(10, clippedSymbols.Length);
        Assert.False(char.IsHighSurrogate(clippedSymbols[^1]));
    }

    [Fact]
    public void MeasureWidth_counts_cells_for_wide_and_combining_text()
    {
        Assert.Equal(8, TerminalCellMetrics.MeasureWidth("你好世界"));
        Assert.Equal(4, TerminalCellMetrics.MeasureWidth("你好世界".Substring(0, 2)));
        // A combining acute occupies no cell of its own.
        Assert.Equal(1, TerminalCellMetrics.MeasureWidth("é"));
        Assert.Equal(5, TerminalCellMetrics.MeasureWidth("plain"));
    }

    [Fact]
    public void Session_title_truncation_never_splits_a_surrogate_pair()
    {
        SessionListItem item = new(
            Guid.NewGuid(),
            new string('a', 20) + "\U0001F680 before ship",
            "Active",
            DateTimeOffset.UnixEpoch,
            EntryCount: 4);

        string line = item.DisplayLine;

        for (int i = 0; i < line.Length; i++)
        {
            if (char.IsHighSurrogate(line[i]))
            {
                Assert.True(
                    i + 1 < line.Length && char.IsLowSurrogate(line[i + 1]),
                    $"lone high surrogate at index {i} of `{line}`.");
                i++;
                continue;
            }

            Assert.False(char.IsLowSurrogate(line[i]), $"lone low surrogate at index {i}.");
        }

        Assert.Contains("…", line, StringComparison.Ordinal);
    }

    [Fact]
    public void A_short_session_title_is_left_intact()
    {
        SessionListItem item = new(
            Guid.NewGuid(),
            "Short title",
            "Active",
            DateTimeOffset.UnixEpoch,
            EntryCount: 1);

        Assert.StartsWith("Short title  ", item.DisplayLine, StringComparison.Ordinal);
        Assert.DoesNotContain("…", item.DisplayLine, StringComparison.Ordinal);
    }
}
