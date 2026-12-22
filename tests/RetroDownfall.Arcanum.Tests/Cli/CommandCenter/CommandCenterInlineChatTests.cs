using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Cli.CommandCenter;
using RetroDownfall.Arcanum.Cli.Infrastructure;
using RetroDownfall.Arcanum.Cli.Services;
using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Infrastructure.Coordination;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

public sealed partial class CommandCenterInlineChatTests
{
    private const string Artwork =
        "▄▀█ █▀█ █▀▀ ▄▀█ █▄ █ █ █ █▀▄▀█\n" +
        "█▀█ █▀▄ █   █▀█ █ ▀█ █ █ █ ▀ █\n" +
        "▀ █ ▀ ▀ ▀▀▀ ▀ █ ▀  ▀ ▀▀▀ ▀   ▀";

    private static readonly string Logo = CenteredArtwork(25);

    private static string CenteredArtwork(int padding) =>
        string.Join('\n', Artwork.Split('\n').Select(row => new string(' ', padding) + row));

    [Theory]
    [InlineData(12, false)]
    [InlineData(24, true)]
    [InlineData(48, true)]
    public async Task Launch_matches_the_art_and_prompt_without_taking_over_the_screen(int rows, bool color)
    {
        using HostApi api = new();

        Terminal terminal = new(rows, "/exit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal, color));

        string output = terminal.Output.ToString();

        string plain = TerminalTextSanitizer.SanitizeBlock(output);

        Assert.StartsWith("shell\n", plain);

        Assert.Contains($"\n{new string(' ', 18)}All rights reserved by Retro Downfall, {DateTime.UtcNow.Year}.\n", plain);

        Assert.Contains($"v{ArcanumBuildInfo.InformationalVersion}", terminal.FirstScreen);

        if (color)
        {
            Assert.Contains("\e[3;38;2;229;192;102mTip", output);

            Assert.Contains("\e[1;38;2;46;198;243m What's New", output);
        }

        Assert.Equal(1, plain.Split(Logo).Length - 1);

        Assert.Contains(Logo, terminal.FirstScreen);

        string rule = new('─', 79);

        Assert.Contains($"\n\n{rule}\nYou › \n{rule}\nLocal · fixture-model", terminal.FirstScreen);

        Assert.EndsWith("/ commands  Ctrl+J newline  Enter send", terminal.FirstScreen);

        Assert.Equal(rows == 12 ? 0 : 2, terminal.Transcript.Split(rule).Length - 1);

        Assert.DoesNotContain("Enter send", terminal.Transcript);

        Assert.Contains("You › ", plain);

        Assert.Contains("Local · fixture-model", plain);

        Assert.Contains("/ commands", plain);

        Assert.Contains("Enter send", plain);

        Assert.Equal(color, output.Contains("\e[38;2;96;165;250mYou ›", StringComparison.Ordinal));

        Assert.Equal(color, output.Contains("\e[38;2;220;220;225m", StringComparison.Ordinal));

        Assert.Contains("\e[?2004h", output);

        Assert.EndsWith("\e[?2004l", output);

        Assert.DoesNotContain("\e[?", output.Replace("\e[?2004h", "").Replace("\e[?2004l", ""));

        Assert.DoesNotContain("\e[2J", output);

        Assert.DoesNotContain("\e[3J", output);

        Assert.Empty(api.Requests);
    }

    [Theory]
    [InlineData(80, 12, 25, 18, false, false)]
    [InlineData(81, 16, 25, 18, true, false)]
    [InlineData(120, 24, 45, 38, true, true)]
    [InlineData(197, 32, 83, 76, true, true)]
    public async Task Startup_centers_the_brand_and_fits_the_welcome_above_the_model(
        int columns, int rows, int artPadding, int rightsPadding, bool tip, bool news)
    {
        using HostApi api = new();

        Terminal terminal = new(rows, "first\n/quit\n") { Width = columns };

        Assert.Equal(0, await LaunchAsync(api, terminal));

        string screen = Assert.IsType<string>(terminal.FirstScreen);

        Assert.Contains(CenteredArtwork(artPadding), screen);

        Assert.Contains("\n" + new string(' ', rightsPadding) + CommandCenterBrandBanner.RightsBlurb, screen);

        string version = "v" + ArcanumBuildInfo.InformationalVersion;

        Assert.Contains("\n" + new string(' ', (columns - version.Length) / 2) + version + "\n", screen);

        Assert.Contains("Local · fixture-model", screen);

        Assert.Contains("Enter send", screen);

        Assert.All(screen.Split('\n'), row => Assert.True(row.Length < columns, row));

        Assert.Equal(tip, screen.Contains("Tip", StringComparison.Ordinal));

        if (tip)
        {
            string hint = Assert.Single(screen.Split('\n'), row => row.Contains("Shift+Tab", StringComparison.Ordinal));

            Assert.Equal((columns - hint.Trim().Length) / 2, hint.Length - hint.TrimStart().Length);
        }

        Assert.Equal(news, screen.Contains("What's New", StringComparison.Ordinal));

        if (news)
        {
            string rule = new('─', columns - 1);

            Assert.Contains(rule + "\n What's New\n\n", screen);

            Assert.Contains("Esc", screen);

            Assert.Equal(1, terminal.Transcript.Split("What's New").Length - 1);
        }

        Assert.Contains("\nYou › first\n\nArcanum › one", terminal.Transcript);

        Assert.DoesNotContain("\e[38;", terminal.Output.ToString());
    }

    [Fact]
    public async Task Resume_keeps_the_centered_header_and_skips_the_fresh_chat_welcome()
    {
        using HostApi api = new();

        Terminal terminal = new(24, "/quit\n") { Width = 120 };

        Assert.Equal(0, await LaunchAsync(api, terminal, color: true, resume: true));

        string screen = Assert.IsType<string>(terminal.FirstScreen);

        Assert.Contains(CenteredArtwork(45), screen);

        Assert.DoesNotContain("What's New", screen);

        Assert.DoesNotContain("Tip", screen);

        Assert.Contains(CommandCenterBrandBanner.RightsBlurb + "\n\nSession › ", screen);

        Assert.Contains("━━━━━━  v" + ArcanumBuildInfo.InformationalVersion + "  ━━━━━━", screen);

        Assert.Matches(@"Session › .+\n\nYou › earlier\n\nArcanum › saved", screen);

        Assert.Contains("Local · fixture-model", screen);
    }

    [Theory]
    [InlineData(ConsoleColor.White, "38;2;31;41;55", "38;2;71;85;105")]
    [InlineData(ConsoleColor.Gray, "38;2;31;41;55", "38;2;71;85;105")]
    [InlineData(ConsoleColor.Black, "38;2;220;220;225", "38;2;173;177;189")]
    [InlineData(null, "39", "39")]
    public async Task Banner_follows_the_terminal_background_without_painting_over_it(
        ConsoleColor? background, string foreground, string muted)
    {
        using HostApi api = new();

        Terminal terminal = new(12, "/quit\n") { BackgroundColor = background };

        Assert.Equal(0, await LaunchAsync(api, terminal, color: true));

        string output = terminal.Output.ToString();

        foreach (string row in Artwork.Split('\n'))
        {
            Assert.Contains($"\e[{foreground}m{row}\e[0m", output);
        }

        Assert.Contains($"\e[{muted}mAll rights reserved by Retro Downfall", output);

        Assert.DoesNotContain("\e[48;", output);

        Assert.DoesNotContain("\e]", output);
    }

    private static IntelligenceEvent Token(string text) => new(IntelligenceEventType.Token, "", text);

    private static string Frame(IntelligenceEvent value) =>
        JsonSerializer.Serialize(value, ArcanumJsonContext.Default.IntelligenceEvent) + "\n";

    [Fact]
    public async Task First_fragment_is_visible_while_the_provider_is_still_waiting()
    {
        Terminal terminal = await AcrossFlushesAsync("partial answer", "partial", " continues");

        Assert.Equal(1, terminal.Transcript.Split("Arcanum › partial answer continues").Length - 1);
    }

    [Theory]
    [InlineData("👩", "\u200d💻")]
    [InlineData("界", "\u0301")]
    public async Task Extending_a_wide_glyph_at_the_right_margin_does_not_split_it(string first, string rest)
    {
        Terminal terminal = await AcrossFlushesAsync("12345678901" + first, "123", rest + "x", width: 24);

        Assert.Contains("Arcanum › 12345678901" + first + rest + "\n          x", terminal.Transcript);
    }

    private static async Task<Terminal> AcrossFlushesAsync(string first, string visibleText, string second, int width = 80, bool color = false)
    {
        System.IO.Pipelines.Pipe pipe = new();

        using HostApi api = new() { Stream = _ => new StreamContent(pipe.Reader.AsStream()) };

        TaskCompletionSource visible = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Terminal terminal = new(12, "question\n/quit\n")
        {
            ResizeOnLaunch = width,
            OnWrite = text =>
            {
                if (text.Contains(visibleText, StringComparison.Ordinal))
                {
                    visible.TrySetResult();
                }
            },
        };

        Task<int> chat = LaunchAsync(api, terminal, color);

        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Frame(Token(first))));

        try
        {
            await visible.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(chat.IsCompleted);
        }
        finally
        {
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Frame(Token(second)) + Frame(new(IntelligenceEventType.Result, "done"))));

            await pipe.Writer.CompleteAsync();

            Assert.Equal(0, await chat);
        }

        return terminal;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Approved_two_exchanges_stream_one_confirmed_read_and_hanging_answers(bool color)
    {
        const string first = "How do I get back to this chat tomorrow?";

        const string second = "What if I’ve started another chat since then?";

        IntelligenceToolCallEvent read = new("r1", "read_file", """{"relativePath":"docs/Arcanum.Command.Reference.md","startLine":1,"endLine":1}""");

        using HostApi api = new()
        {
            Frames = prompt => prompt == first
                ? [
                    new(IntelligenceEventType.Warded, "read_file", ToolName: "read_file", Origin: WardResolutionOrigin.Ungated),
                    new(IntelligenceEventType.WardResolved, "read_file", ToolName: "read_file", Allowed: true, Origin: WardResolutionOrigin.Ungated),
                    new(IntelligenceEventType.ToolCall, "read_file", ToolCall: read),
                    new(IntelligenceEventType.ToolResult, "read_file", "private file body", ToolCall: read),
                    Token("Run `arca"),
                    Token("num --continue` in your terminal. It reopens your most recent Session."),
                ]
                : [
                    Token("Run arcanum --resume and pick this Session from the list. "),
                    Token("If you’re already in Arcanum, press Ctrl+O to open Sessions."),
                ],
        };

        Terminal terminal = new(12, $"{first}\n{second}\n/quit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal, color));

        string history = terminal.Transcript;

        Assert.Contains($"You › {first}\n\n  ✓ Read Arcanum.Command.Reference.md\n\n" +
            "Arcanum › Run arcanum --continue in your terminal. It reopens your most recent\n" +
            "          Session.", history);

        Assert.Contains($"Session.\n\nYou › {second}\n\nArcanum › Run arcanum --resume and pick this Session from the list. If you’re\n" +
            "          already in Arcanum, press Ctrl+O to open Sessions.", history);

        Assert.Equal(1, history.Split("✓").Length - 1);

        Assert.Equal(2, history.Split("Arcanum ›").Length - 1);

        Assert.Equal(1, history.Split(Logo).Length - 1);

        Assert.DoesNotContain("private file body", history);

        Assert.DoesNotContain("Ward recorded", history);

        Assert.DoesNotContain("saved", history);

        Assert.DoesNotContain("────", history);

        Assert.DoesNotContain("Enter send", history);

        Assert.Equal(2, api.EntryReads);

        string raw = terminal.Output.ToString();

        Assert.Equal(color, raw.Contains("\e[38;2;126;220;182m✓", StringComparison.Ordinal));

        // A command may arrive in more than one flush. Check its painted characters,
        // independent of resets between adjacent runs of the same color.
        string blue = BlueText(raw);

        foreach (string command in new[] { "arcanum --continue", "arcanum --resume", "Ctrl+O" })
        {
            Assert.Equal(color, blue.Contains(command, StringComparison.Ordinal));
        }

        Assert.Equal(color, raw.Contains("\e[38;2;", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Trailing_newlines_do_not_double_the_gap_around_a_status_and_reply(bool color)
    {
        using HostApi api = new()
        {
            Frames = _ => [new(IntelligenceEventType.Status, "Reading files\n"), Token("Done.\n\n")],
        };

        Terminal terminal = new(12, "\e[200~first\n\e[201~\n/quit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal, color));

        Assert.Equal("first\n", Assert.Single(api.Requests).Prompt);

        Assert.Contains("You › first\n\nReading files\n\nArcanum › Done.\n\nYou › /quit", terminal.Transcript);
    }

    [Fact]
    public async Task Progress_is_replaced_and_tool_failure_stays_in_order_without_leaking_payloads()
    {
        IntelligenceToolCallEvent call = new("bad", "write_file", """{"content":"secret body","password":"do not print"}""");

        using HostApi api = new()
        {
            Frames = _ =>
            [
                new(IntelligenceEventType.Status, "generating..."),
                new(IntelligenceEventType.Status, "generating..."),
                Token("before"),
                new(IntelligenceEventType.ToolCall, "write_file", ToolCall: call),
                new(IntelligenceEventType.ToolError, "write_file", "sensitive error", ToolCall: call),
                new(IntelligenceEventType.ToolResult, "write_file", "sensitive result", ToolCall: call),
                new(IntelligenceEventType.Status, "Retrying safely"),
                Token("after"),
                new(IntelligenceEventType.Error, "upstream failed"),
            ],
        };

        Terminal terminal = new(12, "attempt\n/exit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal));

        string raw = terminal.Output.ToString();

        Assert.Equal(1, raw.Split("Generating…").Length - 1);

        Assert.DoesNotContain("Generating", terminal.Transcript);

        Assert.DoesNotContain("✓", raw);

        Assert.DoesNotContain("secret body", raw);

        Assert.DoesNotContain("sensitive", raw);

        Assert.DoesNotContain("do not print", raw);

        Assert.Contains("Arcanum › before\n\n  ✗ write_file failed\nRetrying safely\n\nArcanum › after\n\nError › upstream failed", terminal.Transcript);

        Assert.Equal(1, terminal.Transcript.Split("write_file").Length - 1);
    }

    [Fact]
    public async Task Multiple_screens_of_code_survive_a_resize_and_split_controls_without_repainting()
    {
        string block = string.Join('\n', Enumerable.Range(1, 40).Select(i => $"    line {i:D2} = 界e\u0301;"));

        using HostApi api = new()
        {
            Frames = _ =>
            [
                Token("Here\e["),
                Token("2J\e]0;untrusted"),
                Token("\a\n```cs\n" + block[..17]),
                Token(block[17..] + "\n```\n"),
                new(IntelligenceEventType.Status, "Resized"),
                Token("123456789012界"),
                Token("e"),
                Token("\u0301 end"),
            ],
        };

        Terminal? terminal = null;

        terminal = new(12, "code\n/quit\n")
        {
            OnWrite = text =>
            {
                if (text.Contains("Resized", StringComparison.Ordinal))
                {
                    terminal!.Width = 24;
                }
            },
        };

        Assert.Equal(0, await LaunchAsync(api, terminal));

        string raw = terminal.Output.ToString();

        Assert.DoesNotContain("\e[2J", raw);

        Assert.DoesNotContain("untrusted", raw);

        Assert.Equal(1, raw.Split("line 01").Length - 1);

        Assert.Equal(1, terminal.Transcript.Split(Logo).Length - 1);

        Assert.Contains("Arcanum › Here\n          ```cs\n          " + block.Replace("\n", "\n          ") +
            "\n          ```\n\nResized\n\nArcanum › 123456789012\n          界e\u0301 end", terminal.Transcript);

        Assert.DoesNotContain("saved", terminal.Transcript);

        Assert.DoesNotContain("────", terminal.Transcript);
    }

    [Fact]
    public async Task Older_entries_are_read_only_on_request_without_reprinting_the_latest_page()
    {
        using HostApi api = new() { Paged = true };

        Terminal terminal = new(12, "\u0001/quit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal, resume: true));

        Assert.Equal(2, api.EntryReads);

        Assert.Equal(1, terminal.Transcript.Split("latest-0!").Length - 1);

        Assert.Equal(1, terminal.Transcript.Split("oldest!").Length - 1);

        Assert.Equal(1, terminal.Transcript.Split(Logo).Length - 1);

        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Many_turns_emit_each_delta_once_with_one_prompt_pair_and_no_history_replay()
    {
        string[] prompts = Enumerable.Range(0, 40).Select(i => $"ask-{i:D2}").ToArray();

        using HostApi api = new() { Frames = question => [Token("answer-"), Token(question[4..])] };

        Terminal terminal = new(12, string.Join('\n', prompts) + "\n/exit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal));

        string raw = terminal.Output.ToString();

        Assert.Equal(40, raw.Split("Arcanum ›").Length - 1);

        foreach (string prompt in prompts)
        {
            Assert.Equal(1, raw.Split("answer-" + prompt[4..]).Length - 1);

            Assert.Equal(1, terminal.Transcript.Split(prompt).Length - 1);
        }

        Assert.Equal(40, api.EntryReads);

        Assert.DoesNotContain("saved", raw);
    }

    [Fact]
    public async Task Provider_progress_and_a_denied_read_never_leave_a_success_or_pending_row()
    {
        IntelligenceToolCallEvent call = new("read", "read_file", """{"path":"docs/secret.txt","token":"secret"}""");

        IntelligenceEvent waiting = new(IntelligenceEventType.ProviderCall, "")
        {
            ProviderCall = new("provider", ProviderCallPhase.Started, 0),
        };

        using HostApi api = new()
        {
            Frames = _ =>
            [
                waiting,
                waiting,
                new(IntelligenceEventType.Warded, "read_file", ToolName: "read_file"),
                new(IntelligenceEventType.WardResolved, "read_file", ToolName: "read_file", Allowed: false),
                new(IntelligenceEventType.ToolCall, "read_file", ToolCall: call),
                new(IntelligenceEventType.ToolResult, "read_file", "denied", ToolCall: call)
                {
                    FailureEvidence = new(TurnFailurePhase.ToolPrecondition, TurnEffectState.NotDispatched, TurnRecoveryAction.InspectWorkspace),
                },
                Token("I could not read it."),
            ],
        };

        Terminal terminal = new(12, "read\n/quit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal));

        Assert.Equal(1, terminal.Output.ToString().Split("Waiting for provider").Length - 1);

        Assert.DoesNotContain("Waiting for provider", terminal.Transcript);

        Assert.DoesNotContain("secret", terminal.Output.ToString());

        Assert.DoesNotContain("✓", terminal.Transcript);

        Assert.Contains("Ward recorded: read_file\n  Ward record resolved (denied): read_file\n  ✗ read_file failed\n\nArcanum › I could not read it.", terminal.Transcript);
    }

    [Fact]
    public async Task Split_fence_and_unterminated_OSC_across_separate_flushes_preserve_only_visible_code()
    {
        Terminal terminal = await AcrossFlushesAsync("ready\n``\e]0;hidden", "ready", "\a`sh\n  echo `pwd`\n```\n");

        Assert.DoesNotContain("hidden", terminal.Output.ToString());

        Assert.Contains("Arcanum › ready\n          ```sh\n            echo `pwd`\n          ```\n", terminal.Transcript);
    }

    [Fact]
    public async Task A_truncated_stream_does_not_commit_the_content_replaced_by_the_marker()
    {
        const int budget = SessionLogBuffer.DefaultMaxAssistantChars;

        string prefix = new('a', budget - SessionLogBuffer.TruncationMarker.Length);

        using HostApi api = new()
        {
            Frames = _ => [Token(prefix + "DROP"), Token("EXCESS-SHOULD-NEVER-APPEAR")],
        };

        Terminal terminal = new(12, "cap\n/exit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal));

        string transcript = terminal.Transcript;

        Assert.DoesNotContain("DROP", transcript);

        Assert.DoesNotContain("EXCESS", transcript);

        Assert.Equal(1, transcript.Split("… [truncated]").Length - 1);

        Assert.Equal(prefix.Length, transcript.Split("Arcanum › ")[1].Split('…')[0].Count(c => c == 'a'));
    }

    private static string BlueText(string raw) =>
        string.Concat(System.Text.RegularExpressions.Regex.Matches(raw, @"\x1b\[38;2;96;165;250m([^\x1b]*)")
            .Select(match => match.Groups[1].Value));

    [Fact]
    public async Task A_wrapped_submission_leaves_neither_rule_in_history()
    {
        string question = new('q', 120);

        using HostApi api = new();

        Terminal terminal = new(12, question + "\n/quit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal));

        Assert.Equal(question, Assert.Single(api.Requests).Prompt);

        Assert.DoesNotContain("────", terminal.Transcript);

        Assert.DoesNotContain("Enter send", terminal.Transcript);

        Assert.Contains("You › " + question, terminal.Transcript);

        Assert.Contains("Arcanum › three", terminal.Transcript);
    }

    [Fact]
    public async Task Plain_commands_split_between_flushes_keep_their_accent()
    {
        Terminal terminal = await AcrossFlushesAsync("Run arcanum ", "Run", "--resume to pick.", color: true);

        Assert.Contains("Arcanum › Run arcanum --resume to pick.", terminal.Transcript);

        Assert.Contains("arcanum --resume", BlueText(terminal.Output.ToString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_legacy_console_preserves_the_chat_glyphs_and_recovers_its_encoding_even_on_failure(bool detach)
    {
        IntelligenceToolCallEvent call = new("read", "read_file", """{"path":"guide.md"}""");

        using HostApi api = new()
        {
            Frames = _ =>
            [
                new(IntelligenceEventType.ToolCall, "read_file", ToolCall: call),
                new(IntelligenceEventType.ToolResult, "read_file", "ok", ToolCall: call),
                Token("café 界"),
            ],
        };

        Terminal terminal = new(12, "help\n/quit\n")
        {
            OutputEncoding = Encoding.ASCII,
            OnPoll = detach ? () => throw new IOException("Input detached.") : null,
        };

        Assert.Equal(detach ? 1 : 0, await LaunchAsync(api, terminal));

        Assert.Same(Encoding.ASCII, terminal.OutputEncoding);

        Assert.Contains(Logo, terminal.Transcript);

        if (!detach)
        {
            Assert.Contains("You › help\n\n  ✓ Read guide.md\n\nArcanum › café 界", terminal.Transcript);
        }
    }

    [Fact]
    public async Task Input_ready_at_the_first_prompt_is_echoed_only_once()
    {
        using HostApi api = new();

        Terminal terminal = new(12, "first\n/quit\n") { ImmediateInput = true };

        Assert.Equal(0, await LaunchAsync(api, terminal));

        Assert.Equal(1, terminal.Transcript.Split("first").Length - 1);

        Assert.Equal("first", Assert.Single(api.Requests).Prompt);
    }

    [Fact]
    public async Task Follow_ups_keep_the_first_binding_and_recover_from_a_rejected_prompt()
    {
        using HostApi api = new();

        Terminal terminal = new(24, "  \nfirst\nsecond\nreject\nthird\n/quit\nunexpected\n");

        Assert.Equal(0, await LaunchAsync(api, terminal));

        Assert.Equal(["first", "second", "reject", "third"], api.Requests.Select(request => request.Prompt));

        Assert.Null(api.Requests[0].SessionId);

        Assert.All(api.Requests.Skip(1), request => Assert.Equal(api.SessionId, request.SessionId));

        Assert.Equal(1, api.Peak);

        string transcript = terminal.Transcript;

        Assert.Equal(1, transcript.Split(Logo).Length - 1);

        int cursor = 0;

        foreach (string part in new[] { "You › first", "Arcanum › one", "You › second", "Arcanum › two",
            "You › reject", "try again", "You › third", "Arcanum › three", "You › /quit" })
        {
            int found = transcript.IndexOf(part, StringComparison.Ordinal);

            Assert.True(found >= cursor, $"Missing or out of order: {part} in {transcript}");

            Assert.Equal(found, transcript.LastIndexOf(part, StringComparison.Ordinal));

            cursor = found + part.Length;
        }
    }

    [Fact]
    public async Task Idle_status_does_not_cut_a_long_session_title_between_model_and_shortcuts()
    {
        using HostApi api = new() { SessionTitle = "Which folder contains the command reference?" };

        Terminal terminal = new(12, "/quit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal, resume: true));

        Assert.Contains("Session › Which folder contains the command reference?", terminal.FirstScreen);

        Assert.Contains("Local · fixture-model", terminal.FirstScreen);

        Assert.DoesNotContain("fixture-model  Which", terminal.FirstScreen);
    }

    [Fact]
    public async Task Inline_session_binding_failure_reports_why_the_visit_could_not_be_saved()
    {
        const string reason = "An installation maintenance operation is active.";

        using HostApi api = new() { SessionSaveError = new Error(ErrorCodes.Data.ResetInProgress, reason) };

        Terminal terminal = new(12, "first\n/quit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal));

        Assert.Equal(1, terminal.Transcript.Split(reason).Length - 1);

        Assert.Equal(1, terminal.Transcript.Split("Arcanum › one").Length - 1);

        Assert.Equal(0, api.EntryReads);
    }

    [Fact]
    public async Task Bare_launch_leaves_the_saved_session_for_explicit_resume_and_sends_a_fresh_first_turn()
    {
        using HostApi api = new();

        SavedContext context = new(api.SessionId);

        Terminal unopened = new(24, "/quit\n");

        Assert.Equal(0, await LaunchAsync(api, unopened, context: context));

        Assert.Equal(0, api.EntryReads);

        Assert.Equal(0, context.Writes);

        Assert.Contains("What's New", unopened.Transcript);

        Terminal terminal = new(24, "first\n/quit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal, context: context));

        Assert.Null(Assert.Single(api.Requests).SessionId);

        Assert.DoesNotContain("You › earlier", terminal.Transcript);

        Assert.Equal(1, context.Writes);
    }

    [Fact]
    public async Task Resume_prints_the_banner_before_saved_history_and_binds_the_next_request()
    {
        using HostApi api = new();

        Terminal terminal = new(12, "third\n/exit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal, resume: true));

        string transcript = terminal.Transcript;

        Assert.Matches(@"(?s)^shell\n {25}▄▀█.*You › earlier\n\nArcanum › saved\n\nYou › third\n\nArcanum › three", transcript);

        Assert.Equal(api.SessionId, Assert.Single(api.Requests).SessionId);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 130)]
    public async Task Terminal_failure_or_cancellation_unwinds_the_prompt_and_owned_host(bool cancel, int expected)
    {
        using HostApi api = new() { OwnsHost = true };

        using CancellationTokenSource stop = new();

        int polls = 0;

        Terminal terminal = new(12, "")
        {
            OnPoll = () =>
            {
                if (++polls == 1)
                {
                    return false;
                }

                if (!cancel)
                {
                    throw new IOException("Input detached.");
                }

                stop.Cancel();

                return false;
            },
        };

        Assert.Equal(expected, await LaunchAsync(api, terminal, cancellationToken: stop.Token));

        Assert.Equal(1, api.QuitCount);

        Assert.Empty(api.Requests);

        Assert.StartsWith("shell\n" + Logo, terminal.Transcript);

        Assert.DoesNotContain("Enter send", terminal.Transcript);

        Assert.DoesNotContain("─────", terminal.Transcript);
    }

    [Fact]
    public async Task Failed_startup_leaves_the_shell_untouched()
    {
        using HostApi api = new() { FailLaunch = true };

        Terminal terminal = new(12, "unexpected\n");

        Assert.Equal((int)CliExitCode.NetworkError, await LaunchAsync(api, terminal));

        Assert.Equal("shell\n", terminal.Output.ToString());

        Assert.Equal(0, api.QuitCount);
    }

    [Theory]
    [InlineData(80, 12, true, 0)]
    [InlineData(79, 24, true, 1)]
    [InlineData(80, 11, true, 1)]
    [InlineData(80, 24, false, 1)]
    public async Task Public_launch_checks_capabilities_before_starting_and_uses_the_interactive_terminal(
        int columns, int rows, bool ansi, int expected)
    {
        Terminal terminal = new(rows, "/quit\n") { Width = columns, SupportsAnsi = ansi };

        using HostApi api = new()
        {
            OwnsHost = true,
        };

        Assert.Equal(expected, await LaunchAsync(api, terminal));

        Assert.Equal(expected == 0 ? 1 : 0, api.StartCount);

        Assert.Equal(api.StartCount, api.QuitCount);

        if (expected == 0)
        {
            Assert.Contains(Logo, terminal.Transcript);

            Assert.Contains("Enter send", terminal.FirstScreen);

            Assert.EndsWith("\e[?2004l", terminal.Output.ToString());

            Assert.DoesNotContain("\e[?1049", terminal.Output.ToString());
        }
        else
        {
            Assert.Equal("shell\n", terminal.Output.ToString());
        }
    }

    [Fact]
    public async Task Paste_enable_failure_restores_input_and_output_and_stops_the_owned_host()
    {
        using HostApi api = new() { OwnsHost = true };

        Terminal terminal = new(12, "")
        {
            OutputEncoding = Encoding.ASCII,
            OnWrite = text =>
            {
                if (text.Contains("\e[?2004h", StringComparison.Ordinal))
                {
                    throw new IOException("paste enable failed after write");
                }
            },
        };

        Assert.Equal(1, await LaunchAsync(api, terminal));

        Assert.EndsWith("\e[?2004l", terminal.Output.ToString());

        Assert.False(terminal.InputActive);

        Assert.Equal(Encoding.ASCII, terminal.OutputEncoding);

        Assert.Equal(1, api.QuitCount);
    }

    private static async Task<int> LaunchAsync(HostApi api, Terminal terminal, bool color = false,
        bool resume = false, CancellationToken cancellationToken = default, string model = "fixture-model",
        ICliContextStore? context = null)
    {
        ServiceCollection services = new();

        CliApplicationFactory.ConfigureCliServices(services, new ConfigurationManager());

        services.AddSingleton<ICliLineTerminal>(terminal);

        services.AddSingleton<IArcanumServeLauncher>(api);

        if (context is null)
        {
            services.AddSingleton<ILastSessionStore>(api);
        }
        else
        {
            services.AddSingleton(context);

            services.AddSingleton<IArcanumClientMutationBoundary>(new RecordingArcanumClientMutationBoundary());
        }

        services.AddSingleton<ICliEnvironment>(new EnvironmentStub(color));

        services.AddSingleton(new ArcanumApiClient(api, ArcanumApiCredentialLeaseTestFactory.Create("test-key")));

        services.PostConfigure<ArcanumSettings>(settings =>
        {
            settings.DefaultModel = model;

            settings.Providers = [new ProviderSettings { Name = "Local", Models = [new ModelEntry(model)] }];
        });

        await using ServiceProvider provider = services.BuildServiceProvider();

        CommandCenterHost host = Assert.IsType<CommandCenterHost>(provider.GetRequiredService<ICommandCenterHost>());

        return resume
            ? await host.RunAsync(api.SessionId, cancellationToken)
            : await host.RunAsync(cancellationToken);
    }

    private sealed class SavedContext(Guid sessionId) : ICliContextStore, ICliContextExclusiveWriter
    {
        private CliContextDocument _context = CliContextDocument.Empty with { SessionId = sessionId };

        public string FilePath => string.Empty;

        public int Writes { get; private set; }

        public CliContextDocument Load() => _context;

        public void SaveUnderExclusive(CliContextDocument document)
        {
            Writes++;

            _context = document;
        }
    }

    private sealed record EnvironmentStub(bool ColorEnabled) : ICliEnvironment
    {
        public bool IsInteractive => true;

        public bool ShouldShowManaBar => false;
    }

    internal sealed class Terminal(int rows, string keys) : ICliLineTerminal
    {
        private int _position;

        public StringBuilder Output { get; } = new("shell\n");

        public string? FirstScreen { get; private set; }

        public ConsoleColor? BackgroundColor { get; init; } = ConsoleColor.Black;

        public Encoding OutputEncoding { get; set; } = Encoding.UTF8;

        public int Width { get; set; } = 80;

        public Action<string>? OnWrite { get; init; }

        public int Height => rows;

        public int CursorLeft { get; private set; }

        public string CaretRow => _lines[_row];

        public bool ReflowsOnResize { get; init; }

        public void Shrink(int width)
        {
            Width = width;

            for (int i = 0; i <= _row; i++)
            {
                string line = _lines[i];

                if (line.Length <= width)
                {
                    continue;
                }

                _lines[i] = line[..width];

                _lines.Insert(i + 1, line[width..]);

                if (i < _row || CursorLeft >= width)
                {
                    if (i == _row)
                    {
                        CursorLeft -= width;
                    }

                    _row++;
                }
            }
        }

        public bool Busy { get; private set; }

        public Func<Terminal, bool>? Available { get; init; }

        public Func<ConsoleKeyInfo>? Next { get; init; }

        public int? ResizeOnLaunch { get; init; }

        public bool SupportsAnsi { get; init; } = true;

        public bool InputActive { get; private set; }

        public IDisposable BeginVirtualTerminalInput()
        {
            InputActive = true;

            return new InputMode(this);
        }

        private sealed class InputMode(Terminal terminal) : IDisposable
        {
            public void Dispose() => terminal.InputActive = false;
        }

        public Func<bool>? OnPoll { get; init; }

        public bool ImmediateInput { get; init; }

        private bool _intercepting;

        public bool KeyAvailable
        {
            get
            {
                _intercepting = true;

                return OnPoll?.Invoke() ?? Available?.Invoke(this) ?? !Busy;
            }
        }

        public string Transcript => string.Join('\n', _lines);

        private readonly List<string> _lines = ["shell", ""];

        private int _row = 1;

        public ConsoleKeyInfo ReadKey()
        {
            FirstScreen ??= string.Join('\n', _lines.TakeLast(rows));

            if (Next is not null)
            {
                return Next();
            }

            char c = keys[_position++];

            if (c == '\u0001')
            {
                return new ConsoleKeyInfo('\0', ConsoleKey.PageUp, false, false, true);
            }

            return c == '\n' ? Key('\r') : Key(c);
        }

        // Model the prompt's vertical motion and erasure independently of the raw output.
        // A stale hint or a rule left in scrollback is visible even if the text was sent only once.
        public void Write(string text)
        {
            if (Output.Length == "shell\n".Length && ResizeOnLaunch is { } columns)
            {
                Width = columns;
            }

            // A terminal in canonical echo mode can receive the first line as soon as
            // the prompt becomes visible. The first key poll switches to intercepted input.
            if (ImmediateInput && !_intercepting && text.Contains("You ›", StringComparison.Ordinal))
            {
                text += keys.Split('\n')[0];
            }

            text = OutputEncoding.GetString(OutputEncoding.GetBytes(text));

            Output.Append(text);

            OnWrite?.Invoke(text);

            if (text.Contains("Working", StringComparison.Ordinal))
            {
                Busy = true;
            }
            else if (text.Contains("Enter send", StringComparison.Ordinal) || text.Contains("Enter retry  Ctrl+Q quit", StringComparison.Ordinal))
            {
                Busy = false;
            }

            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\e')
                {
                    int start = i += 2;

                    while (text[i] is < '@' or > '~')
                    {
                        i++;
                    }

                    _ = int.TryParse(text.AsSpan(start, i - start), out int n);

                    switch (text[i])
                    {
                        case 'A': _row -= n; break;
                        case 'B': _row += n; break;
                        case 'C': CursorLeft += n; break;
                        case 'K': _lines[_row] = ""; break;
                        case 'J':
                            _lines.RemoveRange(_row, _lines.Count - _row);

                            _lines.Add("");

                            break;
                    }
                }
                else if (text[i] == '\r')
                {
                    CursorLeft = 0;
                }
                else if (text[i] == '\n')
                {
                    Advance();
                }
                else
                {
                    _lines[_row] += text[i];

                    CursorLeft++;
                }
            }
        }

        public void WriteLine()
        {
            Output.Append('\n');

            Advance();
        }

        private void Advance()
        {
            CursorLeft = 0;

            if (++_row == _lines.Count)
            {
                _lines.Add("");
            }
        }
    }

    private sealed class HostApi : HttpMessageHandler, IHttpClientFactory, IArcanumServeLauncher, ILastSessionStore
    {
        private int _active;

        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? Intercept { get; init; }

        public bool OwnsHost { get; init; }

        public bool FailLaunch { get; init; }

        public Error? SessionSaveError { get; init; }

        public int QuitCount { get; private set; }

        public bool Paged { get; init; }

        public string SessionTitle { get; init; } = "Session";

        public int EntryReads { get; private set; }

        public Func<string, IntelligenceEvent[]>? Frames { get; init; }

        public Func<string, HttpContent>? Stream { get; init; }

        public int Peak { get; private set; }

        public Guid SessionId { get; init; } = Guid.NewGuid();

        public List<PingRequest> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("http://localhost:5001/") };

        public int StartCount { get; private set; }

        public Task<ServeLaunchResult> EnsureRunningAsync(CancellationToken cancellationToken)
        {
            StartCount++;

            return Task.FromResult(new ServeLaunchResult(FailLaunch
                ? ServeLaunchStatus.Failed
                : OwnsHost ? ServeLaunchStatus.Started : ServeLaunchStatus.AlreadyRunning, HealthProbeState.Healthy, TimeSpan.Zero, null, null));
        }

        public Task<ArcanumClientMutationResult<CliContextDocument>> SaveSessionIdAsync(
            Guid id, Func<Guid, CancellationToken, Task<Result<bool>>> revalidateAsync, CancellationToken cancellationToken) =>
            Task.FromResult(SessionSaveError is { } error
                ? ArcanumClientMutationResult<CliContextDocument>.Blocked(error)
                : ArcanumClientMutationResult<CliContextDocument>.Completed(CliContextDocument.Empty with { SessionId = id }));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;

            if (Intercept is not null && await Intercept(request, cancellationToken) is { } intercepted)
            {
                return intercepted;
            }

            if (path == "/api/server/quit")
            {
                QuitCount++;

                return Json(JsonSerializer.Serialize(new ApiResponse<bool>(true, true, null), ArcanumJsonContext.Default.ApiResponseBoolean));
            }

            if (path == $"/api/sessions/{SessionId:D}")
            {
                SessionDetailDto detail = new(SessionId, null, SessionTitle, "Active", 2, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, 0);

                return Json(JsonSerializer.Serialize(ApiResponse<SessionDetailDto>.FromResult(Result<SessionDetailDto>.Success(detail)),
                    ArcanumJsonContext.Default.ApiResponseSessionDetailDto));
            }

            if (path.EndsWith("/entries", StringComparison.Ordinal))
            {
                EntryReads++;

                EntryDto[] entries =
                [
                    new(Guid.NewGuid(), SessionId, "assistant", "saved", null, null, DateTimeOffset.UtcNow),
                    new(Guid.NewGuid(), SessionId, "user", "earlier", null, null, DateTimeOffset.UtcNow),
                ];

                if (Paged)
                {
                    entries = request.RequestUri.Query.Contains("beforeId=", StringComparison.OrdinalIgnoreCase)
                        ? [entries[0] with { Content = "oldest!" }]
                        : Enumerable.Range(0, 201).Select(i => entries[0] with { Id = Guid.NewGuid(), Content = $"latest-{i}!" }).ToArray();
                }

                return Json(JsonSerializer.Serialize(ApiResponse<EntryDto[]>.FromResult(Result<EntryDto[]>.Success(entries)),
                    ArcanumJsonContext.Default.ApiResponseEntryDtoArray));
            }

            if (path != "/api/intelligence/ping-stream")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            int active = Interlocked.Increment(ref _active);

            try
            {
                Peak = Math.Max(active, Peak);

                PingRequest ping = JsonSerializer.Deserialize(await request.Content!.ReadAsStringAsync(cancellationToken),
                    ArcanumJsonContext.Default.PingRequest)!;

                Requests.Add(ping);

                if (Stream is not null)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = Stream(ping.Prompt) };
                }

                await Task.Yield();

                string answer = ping.Prompt switch { "first" => "one", "second" => "two", _ => "three" };

                List<IntelligenceEvent> events = [];

                if (ping.Prompt == "reject")
                {
                    events.Add(new(IntelligenceEventType.Error, "try again"));
                }
                else
                {
                    if (ping.SessionId is null)
                    {
                        events.Add(new(IntelligenceEventType.SessionBound, "bound", SessionId.ToString("D")));
                    }

                    events.AddRange(Frames?.Invoke(ping.Prompt) ?? [Token(answer)]);

                    events.Add(new(IntelligenceEventType.Result, "done", answer));
                }

                string body = string.Join('\n', events.Select(evt => JsonSerializer.Serialize(evt, ArcanumJsonContext.Default.IntelligenceEvent)));

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body + "\n", Encoding.UTF8, "application/x-ndjson") };
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
