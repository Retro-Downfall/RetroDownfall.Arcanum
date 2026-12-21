using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core.Tower;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

internal sealed partial class CommandCenterInlineChat
{
    private enum MenuKind { Slash, Actions, Models, Sessions, Entries, Tools, Confirm }

    // The Enter handler consumes the object that produced the visible row. It never
    // indexes a refreshed Session list using an older screen position.
    private sealed record Choice(string Label, Action Choose, Guid? SessionId = null);

    private MenuKind? _menu;

    private InlineComposer? _filter;

    private IReadOnlyList<Choice> _choices = [];

    private int _selected;

    private Func<CancellationToken, Task>? _idleAction;

    private void OpenMenu(MenuKind kind)
    {
        _hint = null;

        _menu = kind;

        _filter = kind is MenuKind.Slash or MenuKind.Confirm ? null : new InlineComposer();

        _selected = 0;

        if (kind == MenuKind.Slash)
        {
            _draft.Restore("/");
        }
    }

    private void DismissMenu()
    {
        if (_menu == MenuKind.Slash && _draft.Text == "/")
        {
            _draft.Restore("");
        }

        CancelRefresh();

        _sessionPage = null;

        _filter = null;

        _menu = null;

        _choices = [];

        _selected = 0;

        _hint = null;
    }

    private bool HandleMenuKey(ConsoleKeyInfo key)
    {
        bool control = key.Modifiers == ConsoleModifiers.Control;

        if (_menu is { } kind)
        {
            if (control && key.Key is ConsoleKey.C or ConsoleKey.Q)
            {
                DismissMenu();
            }
            else if (kind == MenuKind.Sessions && (key.Key == ConsoleKey.F5 || (control && key.Key == ConsoleKey.R)))
            {
                BeginRefresh();
            }
            else if (kind == MenuKind.Sessions && control && key.Key is ConsoleKey.PageUp or ConsoleKey.PageDown)
            {
                _idleAction = token => LoadSessionsAsync(key.Key, token);
            }
            else if (key.Key is ConsoleKey.UpArrow or ConsoleKey.DownArrow or ConsoleKey.PageUp or ConsoleKey.PageDown)
            {
                int direction = key.Key is ConsoleKey.UpArrow or ConsoleKey.PageUp ? -1 : 1;

                int step = key.Key is ConsoleKey.PageUp or ConsoleKey.PageDown ? MenuCapacity : 1;

                _selected = Math.Clamp(_selected + direction * step, 0, Math.Max(0, _choices.Count - 1));
            }
            else if (key.Key == ConsoleKey.Enter && key.Modifiers == 0)
            {
                if (_selected >= 0 && _selected < _choices.Count)
                {
                    _choices[_selected].Choose();
                }
                else if (kind == MenuKind.Slash)
                {
                    RunSlash(_draft.Text);
                }
            }
            else if (kind == MenuKind.Slash && key.Key == ConsoleKey.Tab)
            {
                CompleteSlash();
            }
            else if (kind != MenuKind.Confirm)
            {
                _ = Editor.Read(key, Size.Width - Prompt.Length, idle: false, hasOlder: false);

                FilterEdited();
            }

            return true;
        }

        if (key.KeyChar == '/' && _draft.Text.Length == 0)
        {
            OpenMenu(MenuKind.Slash);
        }
        else if (key.Key == ConsoleKey.Tab && key.Modifiers == ConsoleModifiers.Shift)
        {
            _idleAction = LoadModelsAsync;
        }
        else if (key.Key == ConsoleKey.F5 || (control && key.Key is ConsoleKey.R or ConsoleKey.O))
        {
            _idleAction = token => LoadSessionsAsync(key.Key, token);
        }
        else if (control && key.Key == ConsoleKey.N)
        {
            RequestSwitch("/clear", "a new Session");
        }
        else if (control && key.Key == ConsoleKey.K)
        {
            OpenMenu(MenuKind.Actions);
        }
        else if (control && key.Key == ConsoleKey.E)
        {
            OpenMenu(MenuKind.Entries);
        }
        else if (control && key.Key == ConsoleKey.G)
        {
            OpenMenu(MenuKind.Tools);
        }
        else if (control && key.Key == ConsoleKey.T)
        {
            TelemetryPane telemetry = new();

            telemetry.UpdateContext(state.LastContextBreakdown);

            Notice(telemetry.Text);
        }
        else if (control && key.Key == ConsoleKey.PageDown && state.HasNewerTranscriptEntries && _draft.Text.Length == 0)
        {
            _idleAction = token => ShowPageAsync(older: false, token);
        }
        else
        {
            return false;
        }

        return true;
    }

    private void FilterEdited()
    {
        _selected = 0;

        _hint = null;

        if (_menu == MenuKind.Slash && CommandPaletteCatalog.DecideSlashFilterEdit(_draft.Text) is not null)
        {
            DismissMenu();
        }
    }

    private int MenuCapacity => Math.Clamp(Size.Height - 8, 1, 6);

    private List<string> MenuRows(MenuKind kind, int width)
    {
        string title = kind switch
        {
            MenuKind.Slash => "Slash commands",
            MenuKind.Actions => "Command palette",
            MenuKind.Models => "Models",
            MenuKind.Sessions => "Sessions",
            MenuKind.Entries => "Saved entries",
            MenuKind.Tools => "Incantations",
            _ => "Discard draft and staged attachments?",
        };

        string keys = kind switch
        {
            MenuKind.Slash => "↑↓ choose  Tab complete  Enter select  Esc back",
            MenuKind.Sessions => "↑↓ choose  Enter open  Ctrl+R refresh  Ctrl+PgUp/PgDn page  Esc back",
            MenuKind.Confirm => "Enter confirm  Esc back",
            _ => "↑↓ choose  Enter select  Esc back",
        };

        if (kind != MenuKind.Confirm)
        {
            _choices = Choices(kind, width);

            title += $" · {_choices.Count}";

            if (kind != MenuKind.Slash)
            {
                title += " · type to filter";
            }
        }

        string Fit(string text) => TerminalCellMetrics.TruncateToCells(TerminalTextSanitizer.SanitizeLine(text), width);

        List<string> lines = [Paint(Fit(_hint ?? title), _colors.Muted)];

        if (_choices.Count == 0)
        {
            lines.Add(Paint(kind == MenuKind.Slash ? Fit(CommandPaletteCatalog.NoMatchingSlashCommand) : "No matches", _colors.Muted));
        }

        int start = Math.Max(0, _selected - MenuCapacity + 1);

        for (int i = start; i < Math.Min(start + MenuCapacity, _choices.Count); i++)
        {
            bool selected = i == _selected;

            lines.Add(Paint(Fit((selected ? "> " : "  ") + _choices[i].Label), selected ? _colors.Accent : _colors.Text));
        }

        lines.Add(Paint(Fit(keys), _colors.Muted));

        return lines;
    }

    private IReadOnlyList<Choice> Choices(MenuKind kind, int width)
    {
        string query = Editor.Text.Trim();

        bool Matches(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);

        switch (kind)
        {
            case MenuKind.Sessions:
                return [.. _sessionPage!.Sessions
                    .Where(s => Matches(s.Title) || Matches(s.Id.ToString("D")) || Matches(s.Status))
                    .Select(s => new Choice($"{(s.Id == state.SessionId ? "●" : " ")} {s.DisplayLine}  {s.Status}",
                        () => RequestSwitch($"/resume {s.Id:D}", s.DisplayLine), s.Id))];

            case MenuKind.Models:
                var models = CommandCenterModelPicker.Filter(state.ModelChoices, query);

                var labels = CommandCenterModelPicker.Render(models, state.Model);

                return [.. models.Select((model, i) => new Choice(labels[i], () =>
                {
                    state.Model = model.Model;

                    state.ModelListing = model.ProviderNames;

                    DismissMenu();
                }))];

            case MenuKind.Entries:
                return [.. state.LoadedTranscriptEntries.Reverse()
                    .Where(entry => !SessionLogBuffer.IsEphemeralReasoningRole(entry.Role)
                        && !PersistedToolInteraction.IsToolInteraction(entry))
                    .Where(entry => Matches(entry.Content) || Matches(entry.Id.ToString("D")) || Matches(entry.Role))
                    .Select(entry => new Choice($"{entry.Id.ToString("N")[..8]}  {entry.Role}  {entry.Content}",
                        () => SelectEntry(entry)))];

            case MenuKind.Tools:
                return [.. state.Incantations.Snapshot().Reverse().Where(record => Matches(record.ToolName))
                    .Select(record => new Choice($"{record.ToolName}  {record.State}", () =>
                    {
                        DismissMenu();

                        Notice(string.Join('\n', IncantationFormatter.FormatBlock(record, Size.Width, includeResult: false)));
                    }))];

            default:
                var mode = kind == MenuKind.Slash ? CommandPaletteMode.Slash : CommandPaletteMode.Actions;

                var actions = CommandPaletteCatalog.Filter(mode, query);

                var rows = CommandPaletteCatalog.Render(actions, mode, width - 2);

                return [.. actions.Select((action, i) => new Choice(rows[i].TrimEnd(), () => Choose(action)))];
        }
    }

    private void SelectEntry(EntryDto entry)
    {
        DismissMenu();

        state.SelectedTranscriptEntryId = entry.Id;

        Notice($"Selected {entry.Role} entry {entry.Id:D}\n{entry.Content}\n/fork at  ·  /fork alternative");
    }

    private void CompleteSlash()
    {
        var commands = CommandPaletteCatalog.Filter(CommandPaletteMode.Slash, _draft.Text);

        if (_selected >= 0 && _selected < commands.Count)
        {
            CommandPaletteEntry command = commands[_selected];

            DismissMenu();

            _draft.Restore(command.CompletionText ?? command.SlashText!);
        }
    }

    private void Choose(CommandPaletteEntry action)
    {
        if (action.Target == CommandPaletteTarget.SlashMenuCommand)
        {
            string typed = _draft.Text;

            // Optional arguments can be omitted. Removed commands still reach
            // the parser for guidance, even if a description matched the text.
            string name = typed[1..].ToLowerInvariant();

            if (_selected == 0 && (SlashCommandRegistry.TryResolveRemoved(name, out _)
                || name is "model" or "mcp" or "fork" or "attachments"))
            {
                RunSlash(typed);

                return;
            }

            var step = CommandPaletteCatalog.DecideSlashKey(typed, SlashMenuKey.Enter, action)!;

            if (step.Kind == SlashMenuStepKind.Run)
            {
                RunSlash(step.Text);
            }
            else
            {
                DismissMenu();

                _draft.Restore(step.Text);
            }

            return;
        }

        DismissMenu();

        switch (action.Target)
        {
            case CommandPaletteTarget.NewSession:
                RequestSwitch("/clear", "a new Session");

                break;
            case CommandPaletteTarget.ChooseModel:
                _idleAction = LoadModelsAsync;

                break;
            case CommandPaletteTarget.OpenSessions:
                _idleAction = token => LoadSessionsAsync(ConsoleKey.O, token);

                break;
            case CommandPaletteTarget.Refresh:
                _idleAction = token => LoadSessionsAsync(ConsoleKey.R, token);

                break;
            case CommandPaletteTarget.BrowseSlashCommands:
                if (_draft.Text.Length == 0)
                {
                    OpenMenu(MenuKind.Slash);
                }
                else
                {
                    _hint = "Use / in an empty prompt. Your draft is still here.";
                }

                break;
            case CommandPaletteTarget.Quit:
                state.RequestExit = true;

                break;
            case CommandPaletteTarget.Help:
                _overlay = Overlay.Help;

                break;
            case CommandPaletteTarget.RunSlashText:
                _idleAction = token => DispatchInlineAsync(action.SlashText!, token);

                break;
        }
    }

    private void RunSlash(string text)
    {
        DismissMenu();

        _draft.Restore(text);

        _draft.Commit();

        _idleAction = token => DispatchInlineAsync(text, token);
    }

    private void RequestSwitch(string command, string destination)
    {
        DismissMenu();

        if (_draft.Text.Length == 0 && state.SnapshotStaged() is { Paths.Length: 0, References.Length: 0 }
            && state.WorkMessageDraft is null)
        {
            _idleAction = token => DispatchInlineAsync(command, token);

            return;
        }

        OpenMenu(MenuKind.Confirm);

        _choices = [new Choice($"Switch to {destination}", () =>
        {
            DismissMenu();

            _idleAction = token => DispatchInlineAsync(command, token);
        })];
    }

    private async Task LoadModelsAsync(CancellationToken token)
    {
        var result = await apiClient.GetModelsAsync(token).ConfigureAwait(false);

        if (result.IsFailure)
        {
            Notice(result.Error.Message);

            return;
        }

        state.ModelChoices = CommandCenterModelPicker.Build(result.Value);

        OpenMenu(MenuKind.Models);
    }

    private CommandCenterState? _sessionPage;

    private Task<CommandCenterState>? _refresh;

    private CancellationTokenSource? _refreshCancellation;

    private void BeginRefresh()
    {
        if (_refresh is not null)
        {
            return;
        }

        _hint = "Refreshing Sessions…";

        _refreshCancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown);

        _refresh = ReadCatalogAsync(_refreshCancellation.Token);
    }

    private async Task<CommandCenterState> ReadCatalogAsync(CancellationToken token)
    {
        // A slow or cancelled refresh must never write through to a later Session visit.
        CommandCenterState page = new(new SessionLogBuffer());

        await sessionWorkspace.RefreshSessionsAsync(page, token).ConfigureAwait(false);

        return page;
    }

    private void CancelRefresh()
    {
        _refreshCancellation?.Cancel();

        _refreshCancellation?.Dispose();

        _refreshCancellation = null;

        _refresh = null;
    }

    private void FinishRefresh()
    {
        if (_refresh is not { IsCompleted: true } refresh)
        {
            return;
        }

        CommandCenterState page = refresh.GetAwaiter().GetResult();

        EraseComposer();

        CancelRefresh();

        if (page.LastError is { } error)
        {
            _hint = error;

            return;
        }

        Guid? selected = _selected >= 0 && _selected < _choices.Count ? _choices[_selected].SessionId : null;

        _sessionPage = page;

        _selected = Choices(MenuKind.Sessions, Size.Width).ToList().FindIndex(choice => choice.SessionId == selected);

        _hint = _selected < 0 ? "Session no longer listed. Choose a row to continue." : null;
    }

    private async Task LoadSessionsAsync(ConsoleKey key, CancellationToken token)
    {
        if (key is ConsoleKey.PageUp or ConsoleKey.PageDown && _sessionPage is { } page)
        {
            CancelRefresh();

            bool loaded = key == ConsoleKey.PageUp
                ? await sessionWorkspace.LoadNewerSessionsPageAsync(page, token).ConfigureAwait(false)
                : await sessionWorkspace.LoadOlderSessionsPageAsync(page, token).ConfigureAwait(false);

            if (!loaded)
            {
                _hint = page.LastError ?? "No more Sessions in this direction.";

                return;
            }

            _selected = 0;

            _hint = null;

            return;
        }

        if (key is ConsoleKey.R or ConsoleKey.F5)
        {
            await sessionWorkspace.RefreshSessionsAsync(state, token).ConfigureAwait(false);

            _hint = state.LastError ?? "Sessions refreshed.";

            return;
        }

        _sessionPage = await ReadCatalogAsync(token).ConfigureAwait(false);

        if (_sessionPage.LastError is { } error)
        {
            Notice(error);

            return;
        }

        OpenMenu(MenuKind.Sessions);
    }
}
