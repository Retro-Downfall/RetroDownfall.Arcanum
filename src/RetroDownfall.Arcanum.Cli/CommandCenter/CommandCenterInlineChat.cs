using System.Threading.Channels;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Cli.Infrastructure;
using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core.Configuration;
using Spectre.Console;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

/// <summary>
/// Owns only the current prompt. Previously emitted lines belong to the terminal.
/// The host owns startup, Session restore and shutdown for both presentation paths.
/// </summary>
internal sealed class CommandCenterInlineChat(
    ICliLineTerminal terminal,
    CommandCenterChatRunner runner,
    ShellCommandDispatcher commands,
    IOptionsMonitor<ArcanumSettings> settings,
    CommandCenterState state)
{
    // SGR 39 follows the terminal's configured foreground when it cannot report a
    // reliable background. Do not send a color query that could race the first keystroke.
    private sealed record Palette(string Text, string Muted, string Accent, string Rule)
    {
        public static Palette For(ConsoleColor? background) => background switch
        {
            ConsoleColor.White or ConsoleColor.Gray or ConsoleColor.Yellow or ConsoleColor.Cyan or ConsoleColor.Green =>
                new("38;2;31;41;55", "38;2;71;85;105", "38;2;30;64;175", "38;2;148;163;184"),
            ConsoleColor.Black or ConsoleColor.DarkBlue or ConsoleColor.DarkGreen or ConsoleColor.DarkRed
                or ConsoleColor.DarkMagenta or ConsoleColor.Blue =>
                new("38;2;220;220;225", "38;2;173;177;189", "38;2;96;165;250", "38;2;72;74;83"),
            _ => new("39", "39", "38;2;53;118;201", "38;2;120;120;125"),
        };
    }

    private readonly Palette _colors = Palette.For(terminal.BackgroundColor);

    private const string Prompt = "You › ";

    // This reader publishes completed turns. Intermediate refresh notifications must
    // never block the producer or accumulate over the lifetime of the conversation.
    private readonly ChannelWriter<CommandCenterUiUpdate> _updates =
        Channel.CreateBounded<CommandCenterUiUpdate>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
        }).Writer;

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        foreach (string row in CommandCenterBrandBanner.Lines)
        {
            WriteLine(Paint(row, _colors.Text));
        }

        WriteLine(Paint(CommandCenterBrandBanner.RightsBlurb, _colors.Muted));

        WriteEntries();

        if (state.FooterHint is { } hint)
        {
            WriteLine(TerminalTextSanitizer.SanitizeLine(hint));
        }

        // On Unix the first Console.KeyAvailable poll puts the TTY into intercepted
        // input mode. Do that before advertising readiness or an immediate paste can
        // echo once in the line discipline and once in the editor. No key is consumed.
        _ = terminal.KeyAvailable;

        while (!state.RequestExit)
        {
            cancellationToken.ThrowIfCancellationRequested();

            terminal.WriteLine();

            CliLineReadResult input = ReadPrompt(cancellationToken);

            if (input.Outcome == CliLineReadOutcome.EndOfInput)
            {
                break;
            }

            if (input.Outcome is CliLineReadOutcome.Cancelled or CliLineReadOutcome.Interrupted)
            {
                return (int)CliExitCode.Cancelled;
            }

            if (!CommandCenterSubmitText.TryPrepare(input.Line, out string payload, out bool slash))
            {
                continue;
            }

            if (slash)
            {
                await commands.DispatchAsync(payload, state, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await RunTurnAsync(payload, cancellationToken).ConfigureAwait(false);
            }

            WriteEntries(skipEcho: !slash);
        }

        return state.ExitCode;
    }

    private async Task RunTurnAsync(string prompt, CancellationToken cancellationToken)
    {
        if (!state.TryBeginTurn())
        {
            throw new InvalidOperationException("A turn is already active.");
        }

        CancellationTokenSource? turn = null;

        try
        {
            turn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            state.TurnCts = turn;

            await runner.RunTurnAsync(prompt, state, _updates, turn.Token).ConfigureAwait(false);

            await state.FinishTurnResponse(turn).WaitAsync(turn.Token).ConfigureAwait(false);
        }
        finally
        {
            state.EndTurn(turn);
        }
    }

    private void WriteEntries(bool skipEcho = false)
    {
        foreach (SessionLogEntry entry in state.Log.Snapshot())
        {
            if (entry.Kind == SessionLogEntryKind.User && skipEcho)
            {
                // The terminal has already committed the line the operator typed.
                skipEcho = false;

                continue;
            }

            if (entry.Kind == SessionLogEntryKind.Reasoning || string.IsNullOrEmpty(entry.Text)
                || (entry.Kind == SessionLogEntryKind.Status && entry.Text == string.Join('\n', CommandCenterWelcome.Lines)))
            {
                continue;
            }

            WriteLine(entry.Kind switch
            {
                SessionLogEntryKind.User => Paint(Prompt, _colors.Accent) + entry.Text,
                SessionLogEntryKind.Assistant => Paint("Arcanum › " + entry.Text, _colors.Text),
                SessionLogEntryKind.Error => "Error › " + entry.Text,
                _ => Paint(entry.Text, _colors.Muted),
            });
        }

        state.Log.Clear();
    }

    private CliLineReadResult ReadPrompt(CancellationToken cancellationToken)
    {
        int width = terminal.Width;

        bool ansi = terminal.SupportsAnsi && width >= 80;

        if (ansi)
        {
            string rule = Paint(new string('─', width - 1), _colors.Rule);

            WriteLine(rule);

            terminal.WriteLine();

            WriteLine(rule);

            terminal.Write(Status(width - 1));

            terminal.Write("\r\e[2A");
        }

        terminal.Write(Paint(Prompt, _colors.Accent));

        CliLineReadResult? result = null;

        try
        {
            result = CliLineReader.ReadInteractive(terminal, allowEmpty: true, Prompt.Length, cancellationToken);

            return result.Value;
        }
        finally
        {
            // A failed read leaves the cursor on the prompt, unlike a normal submission.
            if (result is null)
            {
                terminal.WriteLine();
            }

            if (ansi)
            {
                ClearPromptDecorations(width, result?.Line ?? string.Empty);
            }
        }
    }

    private void ClearPromptDecorations(int width, string line)
    {
        // The caret is one line below the echo. Erase only the live tail, then remove
        // the upper rule when it is still safe to address it relative to the cursor.
        terminal.Write("\r\e[0J");

        if (width == terminal.Width && line.GetCellWidth() + Prompt.Length < width)
        {
            terminal.Write("\e[2A\e[2K\e[2B");
        }
    }

    private string Status(int width)
    {
        const string hints = "/ commands  Ctrl+J newline  Enter send";

        string model = state.Model ?? "(default)";

        string provider = string.Empty;

        if (ProviderResolver.TryResolveProviderForModel(settings.CurrentValue, state.Model, out ProviderSettings? selected, out string resolved))
        {
            provider = TerminalTextSanitizer.SanitizeLine(selected!.Name);

            model = resolved;
        }

        string suffix = (provider.Length > 0 ? " · " : "") + TerminalTextSanitizer.SanitizeLine(model);

        int gap = width - provider.GetCellWidth() - suffix.GetCellWidth() - hints.Length;

        return gap < 1 ? Paint(hints, _colors.Muted)
            : Paint(provider, _colors.Accent) + Paint(suffix + new string(' ', gap) + hints, _colors.Muted);
    }

    private string Paint(string text, string foreground) =>
        state.MonochromeTheme || !terminal.SupportsAnsi ? text : $"\e[{foreground}m{text}\e[0m";

    private void WriteLine(string text)
    {
        terminal.Write(text);

        terminal.WriteLine();
    }
}
