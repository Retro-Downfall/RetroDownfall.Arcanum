using System.Threading.Channels;
using RetroDownfall.Arcanum.Cli.CommandCenter;
using RetroDownfall.Arcanum.Core.Tower;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

public sealed class CommandCenterTranscriptBoundaryTests
{
    [Theory]
    [InlineData("user", "[ToolResult: this is my question]", null, false)]
    [InlineData("user", "[ToolCall: pretend(1)]", null, false)]
    [InlineData("user", "question", "pretend", false)]
    [InlineData("assistant", "[ToolResult: quoted result]", null, false)]
    [InlineData("assistant", "[toolcall: pretend(1)]", null, false)]
    [InlineData("assistant", " [ToolCall: quoted(1)]", null, false)]
    [InlineData("system", "[ToolCall: quoted(1)]", null, false)]
    [InlineData("system", "[toolresult: quoted]", null, false)]
    [InlineData("system", " [ToolResult: quoted]", null, false)]
    [InlineData("system", "policy", "pretend", false)]
    [InlineData("assistant", "[ToolCall: read_file({})]", null, true)]
    [InlineData("assistant", "structured call", "read_file", true)]
    [InlineData("system", "[ToolResult: ok]", null, true)]
    [InlineData("tool", "ok", null, true)]
    [InlineData("function", "ok", null, true)]
    public void Persisted_tool_detection_respects_role_and_exact_host_markers(
        string role,
        string content,
        string? toolName,
        bool expected)
    {
        EntryDto entry = new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            role,
            content,
            null,
            toolName,
            new DateTimeOffset(2026, 10, 25, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal(expected, PersistedToolInteraction.IsToolInteraction(entry));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("dispose")]
    [InlineData("final")]
    [InlineData("block")]
    [InlineData("cadence")]
    public async Task Pending_flush_after_ui_shutdown_preserves_final_state_without_throwing(string path)
    {
        Channel<CommandCenterUiUpdate> channel = Channel.CreateUnbounded<CommandCenterUiUpdate>();

        DateTimeOffset now = new(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);

        int snapshots = 0;

        await using StreamingUiCoalescer coalescer = new(
            channel.Writer,
            utcNow: () => now,
            beforeFlush: () => snapshots++);

        await coalescer.NoteTokenAsync();

        Assert.True(coalescer.HasPending);

        Assert.True(channel.Writer.TryComplete());

        switch (path)
        {
            case "cancel":
                await coalescer.FlushCancelledAsync();
                break;
            case "dispose":
                await coalescer.DisposeAsync();
                break;
            case "final":
                await coalescer.FlushFinalAsync();
                break;
            case "block":
                await coalescer.FlushBeforeBlockAsync();
                break;
            case "cadence":
                now += TimeSpan.FromSeconds(1);
                await coalescer.NoteTokenAsync();
                break;
        }

        Assert.False(coalescer.HasPending);

        Assert.Equal(1, snapshots);

        Assert.Equal(1, coalescer.FlushCount);

        Assert.False(channel.Reader.TryRead(out _));

        await channel.Reader.Completion;
    }
}
