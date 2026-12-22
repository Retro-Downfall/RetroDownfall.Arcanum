using System.Text;
using RetroDownfall.Arcanum.Core.Intelligence.Models;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

public sealed partial class CommandCenterInlineChatTests
{
    private static ConsoleKeyInfo Key(char c) => new(c, c switch
    {
        '\r' or '\n' => ConsoleKey.Enter,
        '\e' => ConsoleKey.Escape,
        '\b' => ConsoleKey.Backspace,
        _ => ConsoleKey.None,
    }, false, false, c == '\n');

    private static ConsoleKeyInfo Move(ConsoleKey key) => new('\0', key, false, false, false);

    [Fact]
    public async Task Narrow_monochrome_prompt_keeps_the_model_and_wraps_whole_bindings()
    {
        using HostApi api = new();

        Terminal terminal = new(12, "/exit\n") { ResizeOnLaunch = 32 };

        Assert.Equal(0, await LaunchAsync(api, terminal, model: "other-model"));

        string rule = new('─', 31);

        Assert.Contains($"{rule}\nYou › \n{rule}\nLocal · other-model\n", terminal.FirstScreen);

        Assert.EndsWith("/ commands  Ctrl+J newline\nEnter send", terminal.FirstScreen);

        Assert.DoesNotContain("\e[38;", terminal.Output.ToString());
    }

    [Fact]
    public async Task Launch_keeps_the_full_model_when_the_provider_and_model_cannot_share_a_row()
    {
        using HostApi api = new();

        Terminal terminal = new(12, "/quit\n");

        const string model = "organization/long-context-instruct-model-for-local-development:quantized-4bit";

        Assert.Equal(0, await LaunchAsync(api, terminal, model: model));

        Assert.Contains(model, terminal.FirstScreen);

        Assert.Contains("Enter send", terminal.FirstScreen);

        Assert.Contains(Logo, terminal.FirstScreen);
    }

    [Fact]
    public async Task Bracketed_paste_and_modified_enters_keep_one_editable_message()
    {
        using HostApi api = new();

        Queue<ConsoleKeyInfo> keys = new("\e[200~one\r\n\r\n  two\nthree\e[201~\bE\nfour\e[13;2ufive\e\rsix".Select(Key));

        keys.Enqueue(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, true));

        foreach (char c in "seven\r/quit\r")
        {
            keys.Enqueue(Key(c));
        }

        Terminal terminal = new(12, "") { Next = keys.Dequeue };

        Assert.Equal(0, await LaunchAsync(api, terminal));

        const string expected = "one\n\n  two\nthreE\nfour\nfive\nsix\nseven";

        Assert.Equal(expected, Assert.Single(api.Requests).Prompt);

        Assert.Contains($"You › {expected}\n\nArcanum › three", terminal.Transcript);
    }

    [Fact]
    public async Task History_recalls_a_message_and_restores_the_unsubmitted_draft()
    {
        using HostApi api = new();

        Queue<ConsoleKeyInfo> keys = new("first\rnext".Select(Key));

        keys.Enqueue(Move(ConsoleKey.UpArrow));

        keys.Enqueue(Move(ConsoleKey.DownArrow));

        keys.Enqueue(Key('\r'));

        keys.Enqueue(Move(ConsoleKey.UpArrow));

        keys.Enqueue(Move(ConsoleKey.Home));

        keys.Enqueue(Move(ConsoleKey.Delete));

        foreach (char c in "T\r/quit\r")
        {
            keys.Enqueue(Key(c));
        }

        Terminal terminal = new(12, "") { Next = keys.Dequeue };

        Assert.Equal(0, await LaunchAsync(api, terminal));

        Assert.Equal(["first", "next", "Text"], api.Requests.Select(r => r.Prompt));
    }

    [Fact]
    public async Task Staged_attachment_stays_visible_with_the_draft_and_is_sent_once()
    {
        using HostApi api = new();

        string path = Path.Combine(System.Environment.CurrentDirectory, $"inline-{Guid.NewGuid():N}.txt");

        await File.WriteAllTextAsync(path, "sample");

        try
        {
            string name = Path.GetFileName(path);

            Queue<ConsoleKeyInfo> keys = new($"/attach {name}\rlook".Select(Key));

            bool seen = false;

            Terminal terminal = new(12, "")
            {
                Next = keys.Dequeue,
                Available = screen =>
                {
                    if (screen.Busy || seen || keys.Count > 0)
                    {
                        return !screen.Busy;
                    }

                    if (screen.CaretRow != "You › look")
                    {
                        return false;
                    }

                    Assert.Contains(name, screen.Transcript.Split("You › look")[^1]);

                    seen = true;

                    foreach (char c in "\ragain\r/quit\r")
                    {
                        keys.Enqueue(Key(c));
                    }

                    return true;
                },
            };

            using CancellationTokenSource stop = new(TimeSpan.FromSeconds(10));

            Assert.Equal(0, await LaunchAsync(api, terminal, cancellationToken: stop.Token));

            Assert.True(seen);

            Assert.Single(api.Requests[0].AttachedFiles!);

            Assert.Null(api.Requests[1].AttachedFiles);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Streaming_and_resize_keep_one_live_draft_at_its_wide_grapheme_caret()
    {
        System.IO.Pipelines.Pipe pipe = new();

        using HostApi api = new()
        {
            Stream = prompt => prompt == "first" ? new StreamContent(pipe.Reader.AsStream())
                : new StringContent(Frame(Token("done")) + Frame(new(IntelligenceEventType.Result, "done"))),
        };

        const string prefix = "012345678901234567890123456789";

        Queue<ConsoleKeyInfo> keys = new("first\r".Select(Key));

        TaskCompletionSource edited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource resized = new(TaskCreationOptions.RunContinuationsAsynchronously);

        int phase = 0;

        bool Poll(Terminal screen)
        {
            if (keys.Count > 0)
            {
                return true;
            }

            if (phase == 0 && screen.Busy && screen.Transcript.Contains("Arcanum › partial", StringComparison.Ordinal))
            {
                foreach (char c in prefix + "界e\u0301x")
                {
                    keys.Enqueue(Key(c));
                }

                keys.Enqueue(Move(ConsoleKey.LeftArrow));

                keys.Enqueue(Key('\b'));

                phase++;
            }
            else if (phase == 1 && screen.CaretRow.EndsWith("界x", StringComparison.Ordinal))
            {
                Assert.Equal(38, screen.CursorLeft);

                screen.Width = 32;

                phase++;
            }
            else if (phase == 2 && screen.CaretRow == "      56789界x")
            {
                Assert.Equal(13, screen.CursorLeft);

                Assert.Equal(2, screen.Transcript.Split(new string('─', 31)).Length - 1);

                phase++;

                edited.SetResult();
            }
            else if (phase == 3 && screen.Transcript.Contains("Arcanum › partial answer", StringComparison.Ordinal))
            {
                Assert.Equal("      56789界x", screen.CaretRow);

                Assert.Equal(13, screen.CursorLeft);

                screen.Width = 80;

                phase++;
            }
            else if (phase == 4 && screen.CaretRow == "You › " + prefix + "界x")
            {
                Assert.Equal(38, screen.CursorLeft);

                phase++;

                resized.SetResult();
            }
            else if (phase == 5 && !screen.Busy)
            {
                foreach (char c in "!\r")
                {
                    keys.Enqueue(Key(c));
                }

                phase++;
            }
            else if (phase == 6 && !screen.Busy)
            {
                foreach (char c in "/quit\r")
                {
                    keys.Enqueue(Key(c));
                }

                phase++;
            }

            return keys.Count > 0;
        }

        Terminal terminal = new(12, "") { Available = Poll, Next = keys.Dequeue };

        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(10));

        Task<int> chat = LaunchAsync(api, terminal, cancellationToken: stop.Token);

        try
        {
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Frame(Token("partial"))));

            await Task.WhenAny(edited.Task, chat).WaitAsync(stop.Token);

            Assert.True(edited.Task.IsCompletedSuccessfully);

            Assert.Single(api.Requests);

            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Frame(Token(" answer"))));

            await Task.WhenAny(resized.Task, chat).WaitAsync(stop.Token);

            Assert.True(resized.Task.IsCompletedSuccessfully);

            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Frame(new(IntelligenceEventType.Result, "done"))));
        }
        finally
        {
            await pipe.Writer.CompleteAsync();

            Assert.Equal(0, await chat);
        }

        Assert.Equal(["first", prefix + "界!x"], api.Requests.Select(request => request.Prompt));

        Assert.Equal(1, terminal.Transcript.Split(prefix).Length - 1);

        Assert.DoesNotContain("────", terminal.Transcript);

        Assert.Contains("Arcanum › partial answer", terminal.Transcript);
    }

    [Fact]
    public async Task Reflowed_rule_and_draft_rows_are_removed_on_shrink()
    {
        using HostApi api = new();

        string draft = new('x', 90);

        Queue<ConsoleKeyInfo> keys = new(draft.Select(Key));

        bool resized = false;

        bool sent = false;

        bool Poll(Terminal screen)
        {
            if (screen.Busy || keys.Count > 0)
            {
                return !screen.Busy;
            }

            if (!resized && screen.CaretRow.EndsWith(draft, StringComparison.Ordinal))
            {
                screen.Shrink(80);

                resized = true;
            }
            else if (resized && !sent && screen.CaretRow == "      " + draft[73..])
            {
                keys.Enqueue(Key('\r'));

                sent = true;
            }
            else if (sent)
            {
                string prompt = screen.Transcript.Split("Arcanum › three")[^1];

                Assert.Equal(2, prompt.Split(new string('─', 79)).Length - 1);

                Assert.Equal(1, prompt.Split("Enter send").Length - 1);

                Assert.Equal(4, prompt.TrimStart('\n').Split('\n').Length);

                Assert.Equal(6, screen.CursorLeft);

                foreach (char c in "/exit\r")
                {
                    keys.Enqueue(Key(c));
                }
            }

            return keys.Count > 0;
        }

        Terminal terminal = new(24, "") { ReflowsOnResize = true, Width = 100, Available = Poll, Next = keys.Dequeue };

        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));

        Assert.Equal(0, await LaunchAsync(api, terminal, cancellationToken: stop.Token));

        Assert.True(sent);

        Assert.Equal(draft, Assert.Single(api.Requests).Prompt);

        // The two 99-cell welcome rules belong to scrollback. No editor rules may survive.
        Assert.Equal(2 * 99, terminal.Transcript.Count(c => c == '─'));

        Assert.Equal(1, terminal.Transcript.Split("You › x").Length - 1);
    }

    [Fact]
    public async Task Tall_paste_is_bounded_until_submit_and_preserves_payload_tabs()
    {
        using HostApi api = new();

        string lines = string.Join("\n", Enumerable.Range(1, 30).Select(n => $"line-{n:D2}\tcode"));

        Queue<ConsoleKeyInfo> keys = new(("\e[200~\e[2J" + lines + "\e[201~").Select(Key));

        string? preview = null;

        bool Poll(Terminal screen)
        {
            if (screen.Busy || keys.Count > 0)
            {
                return !screen.Busy;
            }

            if (preview is null && screen.CaretRow.Contains("line-30", StringComparison.Ordinal))
            {
                preview = screen.Transcript;

                keys.Enqueue(Key('\r'));
            }
            else if (preview is not null)
            {
                foreach (char c in "/quit\r")
                {
                    keys.Enqueue(Key(c));
                }
            }

            return keys.Count > 0;
        }

        Terminal terminal = new(12, "") { Available = Poll, Next = keys.Dequeue };

        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));

        Assert.Equal(0, await LaunchAsync(api, terminal, cancellationToken: stop.Token));

        Assert.NotNull(preview);

        Assert.DoesNotContain("line-01", preview);

        Assert.InRange(preview.Split("line-").Length - 1, 1, 8);

        Assert.Equal(lines, Assert.Single(api.Requests).Prompt);

        Assert.Equal(1, terminal.Transcript.Split("line-30").Length - 1);

        Assert.DoesNotContain("\e[2J", terminal.Output.ToString());
    }

    [Fact]
    public async Task Windows_virtual_terminal_keys_preserve_bracketed_paste_and_editing()
    {
        using HostApi api = new();

        // Windows virtual-terminal input delivers characters without virtual key codes.
        const string raw = "\e[200~one\r\n\r\n  two\r\nthree\e[201~\e[D\e[3~E\nend\r\e[A\e[1;5H!\e[F\r/quit\r";

        Queue<ConsoleKeyInfo> keys = new(raw.Select(c => new ConsoleKeyInfo(c, ConsoleKey.None, false, false, false)));

        Terminal terminal = new(12, "") { Next = keys.Dequeue };

        Assert.Equal(0, await LaunchAsync(api, terminal));

        Assert.Equal(["one\n\n  two\nthreE\nend", "!one\n\n  two\nthreE\nend"], api.Requests.Select(r => r.Prompt));
    }
}
