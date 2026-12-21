using RetroDownfall.Arcanum.Cli.CommandCenter;
using RetroDownfall.Arcanum.Core.Configuration;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

public sealed class InlineComposerLayoutTests
{
    [Theory]
    [InlineData("", 40, "", 0)]
    [InlineData("abcdef", 3, "abc|def", 3)]
    [InlineData("a\n\nb\n", 40, "a||b|", 0)]
    [InlineData("a\n\n", 40, "a||", 0)]
    [InlineData("你好世界", 4, "你好|世界", 4)]
    [InlineData("a👩‍💻b", 3, "a👩‍💻|b", 1)]
    [InlineData("e\u0301a", 1, "e\u0301|a", 1)]
    [InlineData("hi \u0301there", 5, "hi \u0301th|ere", 3)]
    [InlineData("界x", 1, "界|x", 1)]
    [InlineData("a\tX", 8, "a\t|X", 1)]
    public void Rows_and_caret_follow_newlines_and_display_cells(string draft, int width, string rows, int column)
    {
        InlineComposer editor = new();

        editor.Restore(draft);

        InlineComposer.Projection layout = editor.Layout(width);

        Assert.Equal(rows.Split('|'), layout.Rows.Select(row => draft.Substring(row.Start, row.Length)));

        Assert.Equal(layout.Rows.Count - 1, layout.Row);

        Assert.Equal(column, layout.Column);
    }

    [Fact]
    public void A_large_draft_reuses_its_layout_across_streamed_updates_until_resize()
    {
        InlineComposer editor = new();

        editor.Restore(new string('a', 200_000));

        InlineComposer.Projection first = editor.Layout(80);

        Assert.Equal(2500, first.Rows.Count);

        Assert.Same(first, editor.Layout(80));

        Assert.Equal(2000, editor.Layout(100).Rows.Count);

        Assert.Equal(200_000, editor.Caret);
    }
}

public sealed class CommandCenterSubmitTextTests
{
    [Fact]
    public void Chat_payload_preserves_embedded_blank_lines_exactly()
    {
        const string text = "hello\n\nworld\n\n";
        Assert.True(CommandCenterSubmitText.TryPrepare(text, out string payload, out bool isSlash));
        Assert.False(isSlash);
        Assert.Equal(text, payload);
    }

    [Fact]
    public void Whitespace_only_is_rejected()
    {
        Assert.False(CommandCenterSubmitText.TryPrepare("  \n  ", out _, out _));
        Assert.False(CommandCenterSubmitText.TryPrepare(null, out _, out _));
    }

    [Fact]
    public void Slash_payload_is_trimmed_for_parser()
    {
        Assert.True(CommandCenterSubmitText.TryPrepare("  /help  ", out string payload, out bool isSlash));
        Assert.True(isSlash);
        Assert.Equal("/help", payload);
    }

    [Fact]
    public async Task Turn_attachment_builder_preserves_embedded_blank_lines()
    {
        const string prompt = "line one\n\nline three";
        TurnAttachmentBuildResult result = await CommandCenterTurnAttachmentBuilder.BuildAsync(
            prompt,
            workingDirectory: Path.GetTempPath(),
            preStagedPaths: [],
            settings: new ArcanumSettings(),
            cancellationToken: CancellationToken.None);

        Assert.Equal(prompt, result.Prompt);
    }
}
