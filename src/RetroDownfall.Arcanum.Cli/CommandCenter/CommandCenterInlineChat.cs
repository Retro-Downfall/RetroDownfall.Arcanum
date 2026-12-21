using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Cli.Infrastructure;
using RetroDownfall.Arcanum.Cli.Services;
using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core.Configuration;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

/// <summary>
/// Owns only the current prompt. Previously emitted lines belong to the terminal.
/// The host owns startup, Session restore and shutdown.
/// </summary>
internal sealed partial class CommandCenterInlineChat(
    ICliLineTerminal terminal,
    CommandCenterChatRunner runner,
    ShellCommandDispatcher commands,
    IOptionsMonitor<ArcanumSettings> settings,
    CommandCenterState state,
    SessionWorkspaceService sessionWorkspace,
    CommandCenterWorkControl control,
    CommandCenterHumanPromptCoordinator human,
    ArcanumApiClient apiClient,
    CommandCenterAttachmentDriftMonitor attachmentDriftMonitor) : ICommandCenterTurnOutput
{
    // SGR 39 follows the terminal's configured foreground when it cannot report a
    // reliable background. Do not send a color query that could race the first keystroke.
    private sealed record Palette(string Text, string Muted, string Accent, string Rule, string Success)
    {
        public static Palette For(ConsoleColor? background) => background switch
        {
            ConsoleColor.White or ConsoleColor.Gray or ConsoleColor.Yellow or ConsoleColor.Cyan or ConsoleColor.Green =>
                new("38;2;31;41;55", "38;2;71;85;105", "38;2;30;64;175", "38;2;148;163;184", "38;2;12;105;70"),
            ConsoleColor.Black or ConsoleColor.DarkBlue or ConsoleColor.DarkGreen or ConsoleColor.DarkRed
                or ConsoleColor.DarkMagenta or ConsoleColor.Blue =>
                new("38;2;220;220;225", "38;2;173;177;189", "38;2;96;165;250", "38;2;72;74;83", "38;2;126;220;182"),
            _ => new("39", "39", "38;2;53;118;201", "38;2;120;120;125", "38;2;28;145;100"),
        };
    }

    private readonly Palette _colors = Palette.For(terminal.BackgroundColor);

    private readonly ConcurrentQueue<((Guid? SessionId, long Revision) Binding, string Text)> _attachmentNotices = new();

    private const string Prompt = "You › ";

    // State changes wake the editor. Only the wake-up can coalesce. The runner
    // delivers text directly and the monitor queues each attachment notice.
    private readonly Channel<CommandCenterUiUpdate> _updates =
        Channel.CreateBounded<CommandCenterUiUpdate>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });

    private Task<bool>? _nextUpdate;

    private async Task WaitForInputOrUpdateAsync(CancellationToken token)
    {
        // Keep a single read across keyboard polls, including a long idle prompt.
        _nextUpdate ??= _updates.Reader.WaitToReadAsync(_shutdown).AsTask();

        await Task.WhenAny(_nextUpdate, Task.Delay(16, token)).ConfigureAwait(false);

        if (_nextUpdate.IsCompletedSuccessfully)
        {
            _ = _updates.Reader.TryRead(out _);

            _nextUpdate = null;
        }
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Legacy Windows code pages silently map the role chevron to '>' and lose the
        // success mark. Keep the switch scoped to interactive output, even on detach.
        Encoding previous = terminal.OutputEncoding;

        if (previous.CodePage == Encoding.UTF8.CodePage)
        {
            return await RunLoopAsync(cancellationToken).ConfigureAwait(false);
        }

        terminal.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        try
        {
            return await RunLoopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            terminal.OutputEncoding = previous;
        }
    }

    private async Task<int> RunLoopAsync(CancellationToken cancellationToken)
    {
        using IDisposable? inputMode = terminal.BeginVirtualTerminalInput();

        foreach (string row in CommandCenterBrandBanner.Lines)
        {
            WriteLine(Paint(row, _colors.Text));
        }

        WriteLine(Paint(CommandCenterBrandBanner.RightsBlurb, _colors.Muted));

        if (state.SessionId is not null)
        {
            WriteDestination();
        }

        WriteEntries();

        if (state.FooterHint is { } hint)
        {
            WriteLine(TerminalTextSanitizer.SanitizeLine(hint));
        }

        // On Unix the first Console.KeyAvailable poll puts the TTY into intercepted
        // input mode. Do that before advertising readiness or an immediate paste can
        // echo once in the line discipline and once in the editor. No key is consumed.
        _ = terminal.KeyAvailable;

        _shutdown = cancellationToken;

        try
        {
            terminal.Write("\e[?2004h");

            attachmentDriftMonitor.Start(state, _updates.Writer, cancellationToken,
                (binding, text) => _attachmentNotices.Enqueue((binding, text)));

            human.SetUiCallbacks(null, (_, notice) =>
            {
                if (notice is not null)
                {
                    Present(() => Notice(notice));
                }
            }, null);

            return await ReadTurnsAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            human.SetUiCallbacks(null, null, null);

            terminal.Write("\e[?2004l");
        }
    }

    private async Task<int> ReadTurnsAsync(CancellationToken cancellationToken)
    {
        while (!state.RequestExit)
        {
            cancellationToken.ThrowIfCancellationRequested();

            terminal.WriteLine();

            CliLineReadResult input = await ReadPromptAsync(cancellationToken).ConfigureAwait(false);

            if (input.Outcome == CliLineReadOutcome.EndOfInput)
            {
                break;
            }

            if (input.Outcome is CliLineReadOutcome.Cancelled or CliLineReadOutcome.Interrupted)
            {
                return (int)CliExitCode.Cancelled;
            }

            if (input.Outcome == CliLineReadOutcome.OlderPage)
            {
                await ShowPageAsync(older: true, cancellationToken).ConfigureAwait(false);

                continue;
            }

            _draft.Commit();

            if (!CommandCenterSubmitText.TryPrepare(input.Line, out string payload, out bool slash))
            {
                continue;
            }

            if (slash)
            {
                await DispatchInlineAsync(payload, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                WriteLine(Paint(Prompt, _colors.Accent) + TerminalTextSanitizer.SanitizeBlock(input.Line));

                await RunTurnAsync(payload, cancellationToken).ConfigureAwait(false);
            }
        }

        return state.ExitCode;
    }

    private async Task RunTurnAsync(string prompt, CancellationToken cancellationToken, bool replay = false)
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

            await StreamWithComposerAsync(prompt, turn, replay).ConfigureAwait(false);
        }
        finally
        {
            EndBlock();

            _outcomes.Clear();

            state.EndTurn(turn);

            _pending.Clear();

            _overlay = Overlay.None;
        }
    }

    private async Task FinishTranscriptAsync(TurnTranscriptReceipt receipt, CancellationToken token)
    {
        await CheckPendingAsync(token).ConfigureAwait(false);

        // Refresh saved IDs and paging without replaying committed entries.
        state.Log.Clear();

        await sessionWorkspace.ReconcileCompletedTurnAsync(state, receipt, static () => false, token).ConfigureAwait(false);

        lock (_writer)
        {
            foreach (SessionLogEntry entry in state.Log.Snapshot())
            {
                if (entry.SourceEntryId is null && entry.Text == SessionWorkspaceService.TranscriptRecoveryMessage)
                {
                    Notice(entry.Text);
                }
            }
        }

        state.Log.Clear();
    }

    private void WriteEntries()
    {
        foreach (SessionLogEntry entry in state.Log.Snapshot())
        {
            if (entry.Kind == SessionLogEntryKind.Reasoning || string.IsNullOrEmpty(entry.Text))
            {
                continue;
            }

            if (entry.Kind == SessionLogEntryKind.Status && entry.Text == SessionLogBuffer.OlderMessagesMarker)
            {
                Notice("Ctrl+PgUp loads older entries. Ctrl+E selects a saved entry.");
            }
            else if (entry.Kind == SessionLogEntryKind.Status && entry.Text == SessionLogBuffer.NewerMessagesMarker)
            {
                Notice("Ctrl+PgDn returns to the newest entries. Ctrl+E selects a saved entry.");
            }
            else if (entry.Kind == SessionLogEntryKind.Assistant)
            {
                WriteAssistant(entry.Text, complete: true);
            }
            else
            {
                WriteNotice(entry);
            }
        }

        state.Log.Clear();
    }

    private string Paint(string text, string foreground) =>
        state.MonochromeTheme ? text : $"\e[{foreground}m{text}\e[0m";

    private void WriteLine(string text)
    {
        terminal.Write(text);

        terminal.WriteLine();
    }
}
