using RetroDownfall.Arcanum.Cli.UX;
using Spectre.Console;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

internal sealed partial class CommandCenterInlineChat
{
    private async Task DispatchInlineAsync(string command, CancellationToken token)
    {
        _hint = null;

        ParsedShellCommand parsed = new ShellCommandParser().Parse(command);

        if (parsed.Kind == ShellCommandKind.Model)
        {
            await LoadModelsAsync(token).ConfigureAwait(false);

            return;
        }

        WriteLine(Paint(Prompt, _colors.Accent) + TerminalTextSanitizer.SanitizeBlock(command));

        if (parsed.Kind is ShellCommandKind.Keys or ShellCommandKind.Help)
        {
            WriteHelp(parsed.Kind == ShellCommandKind.Keys);

            return;
        }

        if (parsed.Kind == ShellCommandKind.BranchChild)
        {
            await sessionWorkspace.RefreshSessionsAsync(state, token).ConfigureAwait(false);

            if (state.LastError is { } error)
            {
                Notice(error);

                return;
            }
        }

        Guid? previous = state.SessionId;

        await commands.DispatchAsync(command, state, token).ConfigureAwait(false);

        if (previous != state.SessionId || parsed.Kind == ShellCommandKind.Clear)
        {
            // Only the committed destination owns subsequent input. The editor's
            // scratch buffer, history and any retry bytes belong to the old visit.
            _draft = new InlineComposer();

            state.ClearStaged(state.SnapshotStaged());

            state.WorkMessageDraft = null;

            state.SelectedTranscriptEntryId = null;

            state.LastContextBreakdown = null;

            state.ManaUsed = null;

            state.ManaLimit = null;

            WriteDestination();
        }

        if (previous != state.SessionId || parsed.Kind is ShellCommandKind.AttachmentsList or ShellCommandKind.AttachmentsRefresh)
        {
            attachmentDriftMonitor.RequestRefresh();
        }

        WriteEntries();

        if (state.PendingAlternativePrompt is { } prompt)
        {
            state.PendingAlternativePrompt = null;

            WriteLine(Paint(Prompt, _colors.Accent) + TerminalTextSanitizer.SanitizeBlock(prompt));

            await RunTurnAsync(prompt, token, replay: true).ConfigureAwait(false);
        }
    }

    private void WriteDestination() =>
        Notice(state.SessionId is { } id
            ? $"Session › {state.SessionTitle} · {id:D}"
            : "New Session › The next message starts a fresh conversation. Earlier text can remain in terminal scrollback.");

    private async Task ShowPageAsync(bool older, CancellationToken token)
    {
        bool loaded = older
            ? await sessionWorkspace.LoadOlderTranscriptPageAsync(state, token).ConfigureAwait(false)
            : await sessionWorkspace.LoadNewerTranscriptPageAsync(state, token).ConfigureAwait(false);

        if (loaded)
        {
            state.SelectedTranscriptEntryId = null;

            Notice(older ? "Older saved entries" : "Newest saved entries");

            WriteEntries();
        }
        else if (state.LastError is { } error)
        {
            Notice(error);
        }
    }

    internal static readonly (string Key, string Action)[] Shortcuts =
    [
        ("Enter", "Send a message or command. Steer active work or answer the Mage."),
        ("Ctrl+J", "Insert a newline."),
        ("/", "Browse commands in an empty prompt. Tab completes a choice."),
        ("Ctrl+K", "Open the command palette."),
        ("Shift+Tab", "Choose a model."),
        ("Ctrl+O", "Open Sessions. Ctrl+PgDn loads older Sessions, Ctrl+PgUp newer."),
        ("Ctrl+R / F5", "Refresh Sessions."),
        ("Ctrl+N", "Start a fresh Session. Earlier text can remain in scrollback."),
        ("Ctrl+E", "Inspect a saved entry for /fork at or /fork alternative."),
        ("Ctrl+PgUp", "Load older saved entries from an empty prompt."),
        ("Ctrl+PgDn", "Return to the newest saved entries."),
        ("Ctrl+G", "Inspect tool calls and Ward notes."),
        ("Ctrl+T", "Show context telemetry."),
        ("F1", "Show prompt help."),
        ("Esc", "Dismiss a menu or stop work. Keep a pending Mage question open."),
        ("Ctrl+C", "Stop work, press again to detach. Clear an idle draft."),
        ("Ctrl+Q", "Quit. Confirm during work. Answer or stop a Mage question first."),
    ];

    private void WriteHelp(bool keys)
    {
        // Let Spectre measure and wrap cells. Only the inline writer owns the real terminal.
        using StringWriter writer = new();

        var console = CliConsoleFactory.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(writer),
            Ansi = AnsiSupport.No,
        });

        console.Profile.Width = Size.Width;

        Table table = new Table().Border(TableBorder.None).AddColumn(keys ? "Key" : "Command").AddColumn("Action");

        if (keys)
        {
            foreach (var (key, action) in Shortcuts)
            {
                table.AddRow(new Text(key), new Text(action));
            }
        }
        else
        {
            foreach (var item in SlashCommandRegistry.All)
            {
                table.AddRow(new Text(item.Usage), new Text(item.Description));
            }

            table.AddRow(new Text("@path"), new Text("Stage a file or image with a message."));
        }

        console.Write(table);

        Notice(writer.ToString().TrimEnd());
    }
}
