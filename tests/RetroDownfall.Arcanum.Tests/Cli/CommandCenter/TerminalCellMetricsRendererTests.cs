using System.Globalization;
using RetroDownfall.Arcanum.Cli.CommandCenter;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

public sealed class TerminalCellMetricsRendererTests
{
    [Theory]
    [InlineData("👩‍💻", 2)]
    [InlineData("👨‍👩‍👧‍👦", 2)]
    [InlineData("👍🏽", 2)]
    [InlineData("👩🏽‍💻", 2)]
    [InlineData("🇺🇳", 2)]
    [InlineData("🏴\U000E0067\U000E0062\U000E0073\U000E0063\U000E0074\U000E007F", 2)]
    [InlineData("1️⃣", 1)]
    [InlineData("❤", 1)]
    [InlineData("❤\uFE0E", 1)]
    [InlineData("❤️", 1)]
    [InlineData("a\uFE0E", 1)]
    [InlineData("a\uFE0F", 1)]
    [InlineData(" \uFE0F", 1)]
    [InlineData("🜁", 1)]
    [InlineData("😀", 2)]
    [InlineData("界", 2)]
    [InlineData("e\u0301", 1)]
    [InlineData("한", 2)]
    public void Visible_graphemes_advance_the_inline_caret_by_their_cell_width(string grapheme, int columns)
    {
        Assert.Single(StringInfo.ParseCombiningCharacters(grapheme));

        InlineComposer editor = new();

        editor.Restore(grapheme + "X");

        Assert.Equal(columns + 1, editor.Layout(40).Column);

        Assert.Equal(columns, TerminalCellMetrics.MeasureWidth(grapheme));
        Assert.Equal(columns, TerminalCellMetrics.MeasureGraphemeWidth(grapheme, 0));
    }

    [Theory]
    [InlineData("\u200D")]
    [InlineData("\u200C")]
    [InlineData("\uFE00")]
    [InlineData("\uFE0E")]
    [InlineData("\uFE0F")]
    [InlineData("\u0301")]
    public void Standalone_format_and_variation_marks_do_not_manufacture_measurement_columns(string grapheme)
    {
        InlineComposer editor = new();

        editor.Restore(grapheme);

        Assert.Equal(0, editor.Layout(40).Column);

        Assert.Equal(0, TerminalCellMetrics.MeasureWidth(grapheme));
        Assert.Equal(0, TerminalCellMetrics.MeasureGraphemeWidth(grapheme, 3));
    }

    [Theory]
    [InlineData("👩‍💻")]
    [InlineData("👨‍👩‍👧‍👦")]
    [InlineData("👍🏽")]
    public void Slicing_and_wrapping_consume_whole_compound_graphemes(string grapheme)
    {
        string text = grapheme + "X";

        Assert.Equal(string.Empty, TerminalCellMetrics.TruncateToCells(text, 1));
        Assert.Equal(grapheme, TerminalCellMetrics.TruncateToCells(text, 2));
        Assert.Equal(text, TerminalCellMetrics.TruncateToCells(text, 3));
        Assert.Equal(new CellSlice(0, 0, ReachedEnd: false), TerminalCellMetrics.TakeCells(text, 0, 1, forceProgress: false));
        Assert.Equal(new CellSlice(grapheme.Length, 2, ReachedEnd: false), TerminalCellMetrics.TakeCells(text, 0, 1));

        string repeated = string.Concat(Enumerable.Repeat(grapheme, 3));

        InlineComposer editor = new();

        editor.Restore(repeated);

        Assert.Equal(
            [grapheme, grapheme, grapheme],
            editor.Layout(2).Rows.Select(row => repeated.Substring(row.Start, row.Length)));
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(2, 6)]
    [InlineData(7, 1)]
    [InlineData(8, 8)]
    public void Tabs_keep_the_explicit_column_dependent_stop_outside_the_grapheme_cap(int column, int expected) =>
        Assert.Equal(expected, TerminalCellMetrics.MeasureGraphemeWidth("\t", column));

    [Fact]
    public void Mixed_text_and_zero_width_controls_count_display_cells()
    {
        const string text = "A👩‍💻界e\u0301🜁";

        Assert.Equal(7, TerminalCellMetrics.MeasureWidth(text));
        Assert.Equal(0, TerminalCellMetrics.MeasureWidth("\0\u0007"));
        Assert.Equal(0, TerminalCellMetrics.MeasureWidth(null));
        Assert.Equal(5, TerminalCellMetrics.MeasureWidth("plain"));
    }
}
