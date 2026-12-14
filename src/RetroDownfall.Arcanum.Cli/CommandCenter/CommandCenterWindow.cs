using System.Collections.ObjectModel;
using System.Drawing;
using RetroDownfall.Arcanum.Cli.UX;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

/// <summary>
/// Terminal.Gui view tree for Command Center v2: header, left sessions, transcript, composer, footer.
/// Absolute frames so Warp SIGWINCH resizes refill the screen.
/// </summary>
internal sealed class CommandCenterWindow : Window, ICommandCenterSessionActionWindow
{
    private const int SidebarWidth = 28;

    private const int FooterHeight = 1;

    private const int BorderedHeaderCompactHeight = 3;

    private const int BorderedHeaderWithBrandHeight = 2 + CommandCenterBrandBanner.BrandedContentRows + 1;

    private readonly ObservableCollection<string> _logLines = new();

    private readonly ObservableCollection<string> _incantationLines = new();

    private readonly List<Guid?> _logLineAnchors = new();

    private readonly List<string?> _incantationLineAnchors = new();

    private readonly ObservableCollection<string> _sessionLines = new();

    private readonly ObservableCollection<string> _overlayLines = new();

    private IReadOnlyList<string> _pickerRows = [];

    private int _pickerSelectedIndex = -1;

    private const int PickerCursorWidth = 2;

    private bool _overlayShowFilter;

    private bool _overlayHumanPrompt;

    private IReadOnlyList<string>? _overlayProseLines;

    private int _overlayProseWrapWidth;

    private IReadOnlyList<string> _humanPromptLines = [];

    private int _humanPromptWrapWidth;

    /// <summary>
    /// Which overlay is on screen. Kept separately from <c>OverlayPane.Title</c> because
    /// <see cref="UpdateFocusChrome"/> rewrites that title to carry the focus dot, so any refresh
    /// keyed off the title stops matching after the first pass.
    /// </summary>
    private CommandCenterOverlayKind _overlayKind = CommandCenterOverlayKind.None;

    private volatile bool _followTail = true;

    private bool _incantationsFollowTail = true;

    private bool _refreshingLog;

    private bool _refreshingIncantations;

    private Guid? _preservedLogEntryId;

    private string? _preservedIncantationCallId;

    private int _cols = 80;

    private int _rows = 24;

    private int _logContentWidth = 76;

    private int _incantationContentWidth = 76;

    private int _preservedSelectedItem;

    private int _preservedLogEntryLineOffset;

    private int _preservedIncantationSelectedItem;

    private SessionLogBuffer? _boundLog;

    private CommandCenterState? _headerState;

    private IncantationStore? _boundIncantations;

    private IReadOnlyList<SessionListItem> _boundSessions = [];

    private bool _layoutInProgress;

    private bool _reserveComposerScrollbar;

    private bool _showContextTelemetry = true;

    private Action? _requestComposerLayout;

    public CommandCenterWindow()
    {
        Title = string.Empty;
        BorderStyle = LineStyle.None;
        Arrangement = ViewArrangement.Fixed;
        CanFocus = true;
        SchemeName = CommandCenterTheme.BaseScheme;

        LineStyle chrome = CommandCenterTheme.PaneBorderStyle;

        HeaderPane = new FrameView
        {
            // Empty while the ASCII brand mark and rights line have rows of their own. Below
            // CommandCenterBrandBanner.MinRowsForBanner rows ApplyAbsoluteLayoutCore collapses both into
            // this border title (CommandCenterBrandBanner.CompactTitle), so the brand costs no row.
            Title = string.Empty,
            BorderStyle = chrome,
            // Focusable so the model drop-down it hosts can take focus at all: Terminal.Gui refuses
            // focus to a view whose SuperView cannot focus.
            CanFocus = true,
            SchemeName = CommandCenterTheme.HeaderScheme,
        };

        Banner = new Label
        {
            Text = CommandCenterBrandBanner.AsText(),
            CanFocus = false,
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = CommandCenterBrandBanner.RowCount,
            SchemeName = CommandCenterTheme.BannerScheme,
        };
        HeaderPane.Add(Banner);

        Rights = new Label
        {
            Text = CommandCenterBrandBanner.RightsBlurb,
            CanFocus = false,
            X = 0,
            Y = CommandCenterBrandBanner.RowCount,
            Width = Dim.Fill(),
            Height = 1,
            SchemeName = CommandCenterTheme.SidebarScheme,
        };
        HeaderPane.Add(Rights);

        Header = new Label
        {
            Text = string.Empty,
            CanFocus = false,
            X = 0,
            Y = CommandCenterBrandBanner.BrandedContentRows,
            Width = Dim.Fill(),
            Height = 1,
            SchemeName = CommandCenterTheme.HeaderScheme,
        };
        HeaderPane.Add(Header);

        // Shares the header's single status row rather than claiming one of its own: the fixed
        // viewport has no spare rows, and a control that reflowed the layout would push the
        // transcript or the composer around every time it appeared.
        ModelSelector = new Label
        {
            Text = string.Empty,
            CanFocus = true,
            X = 0,
            Y = CommandCenterBrandBanner.BrandedContentRows,
            Width = 0,
            Height = 1,
            SchemeName = CommandCenterTheme.HeaderScheme,
        };
        HeaderPane.Add(ModelSelector);

        SessionsPane = new FrameView
        {
            Title = "Sessions",
            BorderStyle = chrome,
            CanFocus = true,
            SchemeName = CommandCenterTheme.SidebarScheme,
        };

        SessionsView = new ListView
        {
            CanFocus = true,
            TabStop = TabBehavior.NoStop,
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            SchemeName = CommandCenterTheme.SidebarScheme,
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };
        SessionsView.SetSource(_sessionLines);
        SessionsPane.Add(SessionsView);

        ContextTelemetry = new TelemetryPane();

        ContextTelemetryFrame = new FrameView
        {
            Title = "Context",
            BorderStyle = chrome,
            CanFocus = false,
            SchemeName = CommandCenterTheme.SidebarScheme,
        };

        ContextTelemetryBody = new Label
        {
            Text = ContextTelemetry.Text,
            CanFocus = false,
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            SchemeName = CommandCenterTheme.SidebarScheme,
            TextAlignment = Alignment.Start,
            VerticalTextAlignment = Alignment.Start,
        };

        ContextTelemetryFrame.Add(ContextTelemetryBody);

        // Focusable on purpose: Terminal.Gui refuses focus to a view whose SuperView cannot focus, so an
        // unfocusable pane would leave the Transcript region selected while the keyboard stays on the
        // composer — every printable key silently mutating the draft.
        TranscriptPane = new FrameView
        {
            Title = "Transcript",
            BorderStyle = chrome,
            CanFocus = true,
            SchemeName = CommandCenterTheme.SessionScheme,
        };

        LogView = new ListView
        {
            CanFocus = true,
            TabStop = TabBehavior.NoStop,
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            SchemeName = CommandCenterTheme.SessionScheme,
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };
        LogView.SetSource(_logLines);
        LogView.ValueChanged += (_, _) =>
        {
            if (!_refreshingLog)
            {
                SyncFollowTailFromSelection();
            }
        };
        TranscriptPane.Add(LogView);

        ThinkingLabel = new Label
        {
            Text = string.Empty,
            CanFocus = false,
            Visible = false,
            X = 0,
            Y = Pos.AnchorEnd(1),
            Width = Dim.Fill(),
            Height = 1,
            SchemeName = CommandCenterTheme.HeaderScheme,
        };
        TranscriptPane.Add(ThinkingLabel);

        // Focusable for the same reason as TranscriptPane: an unfocusable pane makes
        // IncantationsView.SetFocus() a permanent no-op and its key handlers dead code.
        IncantationsPane = new FrameView
        {
            Title = "Incantations",
            BorderStyle = chrome,
            CanFocus = true,
            SchemeName = CommandCenterTheme.SessionScheme,
        };

        IncantationsView = new ListView
        {
            CanFocus = true,
            TabStop = TabBehavior.NoStop,
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            SchemeName = CommandCenterTheme.SessionScheme,
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };
        IncantationsView.SetSource(_incantationLines);
        IncantationsView.ValueChanged += (_, _) =>
        {
            if (!_refreshingIncantations)
            {
                SyncIncantationsFollowTailFromSelection();
            }
        };
        IncantationsPane.Add(IncantationsView);

#pragma warning disable CS0618 // TextView obsolete in TG 2.4.17; Command Center still uses it for multiline composer.
        Input = new TextView
        {
            CanFocus = true,
            TabStop = TabBehavior.NoStop,
            BorderStyle = chrome,
            Title = "Composer",
            SchemeName = CommandCenterTheme.InputScheme,
        };
        ConfigureComposerTextView(Input);
#pragma warning restore CS0618
        Input.ContentsChanged += (_, _) =>
        {
            ComposerRevision++;

            // Mark dirty via layout request only — ApplyAbsoluteLayout owns frame changes.
            _requestComposerLayout?.Invoke();
        };

        Footer = new Label
        {
            Text = string.Empty,
            CanFocus = false,
            SchemeName = CommandCenterTheme.SidebarScheme,
        };

        // Focusable on purpose: Terminal.Gui refuses focus to a view whose SuperView cannot focus,
        // so an unfocusable pane would make the answer editor and the type-ahead filter untypeable.
        OverlayPane = new FrameView
        {
            Title = "Overlay",
            BorderStyle = chrome,
            CanFocus = true,
            Visible = false,
            SchemeName = CommandCenterTheme.OverlayScheme,
        };

        OverlayFilter = new TextField
        {
            CanFocus = true,
            TabStop = TabBehavior.NoStop,
            Visible = false,
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = 1,
            SchemeName = CommandCenterTheme.OverlayScheme,
        };

        // Confirm dialogs (quit, discard): multiline Label so each choice is its own row.
        // ListView is reserved for filterable pickers (Sessions).
        OverlayBody = new Label
        {
            CanFocus = true,
            TabStop = TabBehavior.NoStop,
            Visible = false,
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            SchemeName = CommandCenterTheme.OverlayScheme,
            TextAlignment = Alignment.Start,
            VerticalTextAlignment = Alignment.Start,
        };

        // Dim.Fill() and never Dim.Fill(1): Terminal.Gui's Dim.Fill(margin) fills to the end of the
        // SuperView's content area and LEAVES `margin` cells empty. The list already sits at Y = 1
        // under the filter row, so Dim.Fill(1) gave it the inner height minus two: one row for a
        // two-model picker whose frame OverlayLayout.MeasureHeight had sized to five, clipping the
        // second model below the frame.
        OverlayList = new ListView
        {
            CanFocus = true,
            TabStop = TabBehavior.NoStop,
            Visible = false,
            X = 0,
            Y = 1,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            SchemeName = CommandCenterTheme.OverlayScheme,
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };
        OverlayList.SetSource(_overlayLines);

#pragma warning disable CS0618 // TextView obsolete in TG 2.4.17; multiline answer for HumanPrompt.
        OverlayAnswer = new TextView
        {
            CanFocus = true,
            TabStop = TabBehavior.NoStop,
            Visible = false,
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = HumanPromptOverlayContent.AnswerViewportRows,
            BorderStyle = LineStyle.Single,
            Title = "Answer",
            SchemeName = CommandCenterTheme.OverlayScheme,
        };
        ConfigureComposerTextView(OverlayAnswer);
#pragma warning restore CS0618

        OverlayAnswer.KeyDown += (_, key) =>
        {
            if (_overlayHumanPrompt && (key == Key.PageUp || key == Key.PageDown))
            {
                key.Handled = true;

                PageHumanPromptQuestion(key == Key.PageDown);
            }
        };

        OverlayPane.Add(OverlayFilter, OverlayBody, OverlayList, OverlayAnswer);

        Add(
            HeaderPane,
            SessionsPane,
            ContextTelemetryFrame,
            TranscriptPane,
            IncantationsPane,
            Input,
            Footer,
            OverlayPane);
        ApplyAbsoluteLayout(80, 24);
    }

    public FrameView HeaderPane { get; }

    public Label Banner { get; }

    public Label Rights { get; }

    public Label Header { get; }

    /// <summary>The header model drop-down. Hidden — and out of the Tab cycle — on a narrow terminal.</summary>
    public Label ModelSelector { get; }

    public Label ThinkingLabel { get; }

    public FrameView SessionsPane { get; }

    public ListView SessionsView { get; }

    public TelemetryPane ContextTelemetry { get; }

    public FrameView ContextTelemetryFrame { get; }

    public Label ContextTelemetryBody { get; }

    public FrameView TranscriptPane { get; }

    public ListView LogView { get; }

    public FrameView IncantationsPane { get; }

    public ListView IncantationsView { get; }

#pragma warning disable CS0618
    public TextView Input { get; }
#pragma warning restore CS0618

    public Label Footer { get; }

    public FrameView OverlayPane { get; }

    public TextField OverlayFilter { get; }

    public Label OverlayBody { get; }

    /// <summary>Multiline answer editor for <see cref="CommandCenterOverlayKind.HumanPrompt"/>.</summary>
#pragma warning disable CS0618
    public TextView OverlayAnswer { get; }
#pragma warning restore CS0618

    public ListView OverlayList { get; }

    public bool SidebarVisible { get; private set; } = true;

    /// <summary>
    /// Whether the model drop-down is on screen. Below the width threshold it is hidden and
    /// selection degrades to <c>/model &lt;name&gt;</c>, which never went away.
    /// </summary>
    public bool ModelSelectorVisible { get; private set; }

    public bool FollowTail => _followTail;

    public bool IncantationsFollowTail => _incantationsFollowTail;

    public bool IsLogFocused => LogView.HasFocus;

    public bool IsIncantationsFocused => IncantationsView.HasFocus;

    public bool IsSessionsFocused => SessionsView.HasFocus
        || (OverlayPane.Visible && _overlayKind == CommandCenterOverlayKind.SessionPicker
            && (OverlayFilter.HasFocus || OverlayList.HasFocus));

    /// <summary>
    /// The region Terminal.Gui focus is actually in. The overlay's filter and list belong to the
    /// Sessions region only while they are showing the session picker; under any other overlay —
    /// the palette, the slash menu, the model drop-down — they are that overlay's own.
    /// </summary>
    public CommandCenterFocusRegion? ResolveFocusedRegion()
    {
        if (Input.HasFocus)
        {
            return CommandCenterFocusRegion.Composer;
        }

        bool overlayChildFocused = OverlayPane.Visible
            && (OverlayFilter.HasFocus || OverlayList.HasFocus || OverlayBody.HasFocus || OverlayAnswer.HasFocus);

        if (SessionsView.HasFocus
            || (OverlayPane.Visible
                && _overlayKind == CommandCenterOverlayKind.SessionPicker
                && (OverlayFilter.HasFocus || OverlayList.HasFocus)))
        {
            return CommandCenterFocusRegion.Sessions;
        }

        if (overlayChildFocused)
        {
            return CommandCenterFocusRegion.Overlay;
        }

        if (LogView.HasFocus)
        {
            return CommandCenterFocusRegion.Transcript;
        }

        if (IncantationsView.HasFocus)
        {
            return CommandCenterFocusRegion.Incantations;
        }

        if (ModelSelector.HasFocus)
        {
            return CommandCenterFocusRegion.Model;
        }

        return null;
    }

    public IReadOnlyList<string> GetLogLinesSnapshot() => _logLines.ToArray();

    /// <summary>The rows the overlay list is currently showing — what the operator actually sees.</summary>
    public IReadOnlyList<string> GetOverlayLinesSnapshot() => _overlayLines.ToArray();

    public int GetSelectedLogIndex() =>
        _logLines.Count == 0 ? -1 : Math.Clamp(LogView.SelectedItem ?? 0, 0, _logLines.Count - 1);

    public Guid? GetSelectedTranscriptEntryId(CommandCenterState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        int index = GetSelectedLogIndex();
        if (index < 0 || index >= _logLineAnchors.Count)
        {
            return null;
        }

        if (_logLineAnchors[index] is not { } anchor)
        {
            return null;
        }

        return state.Log.Snapshot().FirstOrDefault(entry => entry.Id == anchor)?.SourceEntryId;
    }

    public Guid? GetSelectedSessionId(CommandCenterState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        // A background refresh can replace the state list before the window redraws.
        // An index from either view belongs to the rows already bound to that view.
        IReadOnlyList<SessionListItem> list = _boundSessions;

        if (list.Count == 0 || (OverlayPane.Visible && _overlayKind != CommandCenterOverlayKind.SessionPicker))
        {
            return null;
        }

        ListView view = OverlayPane.Visible ? OverlayList : SessionsView;
        int index = Math.Clamp(view.SelectedItem ?? 0, 0, list.Count - 1);
        return list[index].Id;
    }

    internal long ComposerRevision { get; private set; }

    public string GetComposerText()
    {
        // Prefer live model lines so typing/paste is reflected before Text is set; preserve blank lines.
        try
        {
            var lines = Input.GetAllLines();
            if (lines is { Count: > 0 })
            {
                return JoinComposerLines(lines);
            }
        }
        catch
        {
        }

        return Input.Text?.ToString() ?? string.Empty;
    }

    /// <summary>
    /// Whether the composer holds anything but whitespace. Evaluated on every mapped key event and
    /// once more per layout pass, so it inspects the live cells in place instead of rebuilding a
    /// pasted buffer into a string each time.
    /// </summary>
    public bool ComposerHasText
    {
        get
        {
            try
            {
                var lines = Input.GetAllLines();
                if (lines is { Count: > 0 })
                {
                    return ComposerLinesHaveContent(lines);
                }
            }
            catch
            {
            }

            return !string.IsNullOrWhiteSpace(Input.Text?.ToString());
        }
    }

    /// <summary>
    /// True as soon as one composer cell holds a non-whitespace grapheme. The scan stops there, so
    /// the cost is proportional to the leading whitespace rather than to the whole buffer.
    /// </summary>
    internal static bool ComposerLinesHaveContent(System.Collections.IList lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            object? line = lines[i];
            if (line is System.Collections.Generic.List<Cell> cells)
            {
                foreach (Cell cell in cells)
                {
                    if (!string.IsNullOrWhiteSpace(cell.Grapheme))
                    {
                        return true;
                    }
                }
            }
            else if (line is string text && !string.IsNullOrWhiteSpace(text))
            {
                return true;
            }
        }

        return false;
    }

    public void ClearComposer()
    {
        Input.Text = string.Empty;
        if (!_layoutInProgress)
        {
            ApplyAbsoluteLayout(_cols, _rows);
        }
    }

    /// <summary>
    /// Host wires this so ContentsChanged only marks dirty and requests UI-thread layout
    /// (ApplyAbsoluteLayout owns frame changes).
    /// </summary>
    public void SetComposerLayoutRequest(Action? request) => _requestComposerLayout = request;

    /// <summary>
    /// Splits the composer line at the caret. Goes through TextView's own <see cref="Command.NewLine"/>,
    /// which Terminal.Gui binds to the handler Enter used to reach, so undo and the wrap model stay
    /// intact. <c>InsertText("\n")</c> must not be used: it appends an empty row after the current line
    /// instead of splitting it.
    /// </summary>
    public void InsertComposerNewLine()
    {
        _ = Input.InvokeCommand(Command.NewLine);

        _requestComposerLayout?.Invoke();
    }

    /// <summary>Splits the ask_human answer line at the caret, the same way <see cref="InsertComposerNewLine"/> does.</summary>
    public void InsertHumanPromptNewLine() => _ = OverlayAnswer.InvokeCommand(Command.NewLine);

    public void WireResize(IApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        RelayoutFromApp(app);
        app.ScreenChanged += (_, args) =>
        {
            app.Invoke(() =>
            {
                Rectangle screen = args.Value;
                int cols = Math.Max(screen.Width, app.Driver?.Cols ?? 0);
                int rows = Math.Max(screen.Height, app.Driver?.Rows ?? 0);
                if (cols < 2 || rows < 3)
                {
                    return;
                }

                ApplyAbsoluteLayout(cols, rows);
                SetNeedsDraw();
                app.ClearScreenNextIteration = true;
            });
        };
    }

    public void RelayoutFromApp(IApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        (int cols, int rows) = CommandCenterApp.ResolveViewportSize(app);
        if (cols < 2)
        {
            cols = 80;
        }

        if (rows < 3)
        {
            rows = 24;
        }

        ApplyAbsoluteLayout(cols, rows);
    }

    public void ApplyState(
        CommandCenterState state,
        IApplication? app = null,
        bool forceFollowTail = false,
        CommandCenterUiUpdateKind kind = CommandCenterUiUpdateKind.RefreshAll)
    {
        ArgumentNullException.ThrowIfNull(state);

        void Apply()
        {
            if (kind is CommandCenterUiUpdateKind.RefreshAll
                or CommandCenterUiUpdateKind.RefreshHeader
                or CommandCenterUiUpdateKind.RefreshFooter)
            {
                _headerState = state;

                UpdateHeader(state);

                Footer.Text = string.IsNullOrWhiteSpace(state.FooterHint)
                    ? CommandCenterHintBar.Fit(state.FooterHintItems(ModelSelectorVisible), Math.Max(8, _cols - 2))
                    : TruncateToWidth(state.FooterHint!, Math.Max(8, _cols - 2));

                UpdateThinkingLabel(state);
            }

            if (kind is CommandCenterUiUpdateKind.RefreshAll or CommandCenterUiUpdateKind.RefreshSidebar)
            {
                RefreshSessionList(state);

                ContextTelemetry.UpdateContext(state.LastContextBreakdown);

                ContextTelemetryBody.Text = ContextTelemetry.Text;

                bool visibilityChanged = _showContextTelemetry != state.ShowTelemetryPane;

                _showContextTelemetry = state.ShowTelemetryPane;

                if (visibilityChanged)
                {
                    ApplyAbsoluteLayout(_cols, _rows);
                }
            }

            if (kind is CommandCenterUiUpdateKind.RefreshAll or CommandCenterUiUpdateKind.RefreshLog)
            {
                _boundLog = state.Log;
                if (forceFollowTail)
                {
                    _followTail = true;
                }

                RefreshLogLines(state.Log, preserveScroll: !forceFollowTail);
            }

            if (kind is CommandCenterUiUpdateKind.RefreshAll or CommandCenterUiUpdateKind.RefreshIncantations)
            {
                _boundIncantations = state.Incantations;
                RefreshIncantationLines(state.Incantations, preserveScroll: true);
            }

            UpdateFocusChrome(state);
            SyncOverlay(state);
        }

        if (app is not null)
        {
            app.Invoke(Apply);
        }
        else
        {
            Apply();
        }
    }

    public void FocusInput(IApplication? app = null)
    {
        void Focus()
        {
            Input.SetFocus();
        }

        if (app is not null)
        {
            app.Invoke(Focus);
        }
        else
        {
            Focus();
        }
    }

    public void FocusLog(IApplication? app = null)
    {
        void Focus()
        {
            // Re-assert the pane invariant before every move: Terminal.Gui refuses focus to a view whose
            // SuperView cannot focus, and a silently unfocusable pane makes this whole method a no-op.
            TranscriptPane.CanFocus = true;
            LogView.CanFocus = true;
            LogView.SetFocus();
            if (_logLines.Count == 0)
            {
                return;
            }

            if (_followTail)
            {
                int last = _logLines.Count - 1;
                LogView.SelectedItem = last;
            }

            EnsureLogSelectionVisible();
        }

        if (app is not null)
        {
            app.Invoke(Focus);
        }
        else
        {
            Focus();
        }
    }

    public void FocusIncantations(IApplication? app = null)
    {
        void Focus()
        {
            IncantationsPane.CanFocus = true;
            IncantationsView.CanFocus = true;
            IncantationsView.SetFocus();
            if (_incantationLines.Count == 0)
            {
                return;
            }

            if (_incantationsFollowTail)
            {
                IncantationsView.SelectedItem = _incantationLines.Count - 1;
            }
        }

        if (app is not null)
        {
            app.Invoke(Focus);
        }
        else
        {
            Focus();
        }
    }

    public void FocusSessions(IApplication? app = null, bool forceOverlay = false)
    {
        void Focus()
        {
            if (!SidebarVisible || forceOverlay)
            {
                ShowSessionPickerOverlay();
                OverlayFilter.SetFocus();
                return;
            }

            HideOverlayVisual();
            SessionsPane.CanFocus = true;
            SessionsView.CanFocus = true;
            // Prefer the list itself so ↑↓/jk land on SessionsView.KeyDown.
            if (!SessionsView.HasFocus)
            {
                SessionsView.SetFocus();
            }
        }

        if (app is not null)
        {
            app.Invoke(Focus);
        }
        else
        {
            Focus();
        }
    }

    /// <summary>
    /// Ensures a concrete session row is selected when focusing the sidebar (Claude Code–style).
    /// </summary>
    public void EnsureSessionSelection(CommandCenterState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        IReadOnlyList<SessionListItem> list = _boundSessions;
        if (list.Count == 0)
        {
            return;
        }

        int idx = 0;
        if (state.SelectedSessionId is { } selected)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Id == selected)
                {
                    idx = i;
                    break;
                }
            }
        }
        else if (state.SessionId is { } current)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Id == current)
                {
                    idx = i;
                    break;
                }
            }
        }

        SessionsView.SelectedItem = idx;
        state.SelectedSessionId = list[idx].Id;
        try
        {
            SessionsView.EnsureSelectedItemVisible();
        }
        catch
        {
        }
    }

    public void ShowOverlay(CommandCenterOverlayKind kind, IReadOnlyList<string> lines, string title, bool showFilter)
    {
        // Overlay rows are built from text the Command Center did not write (a Session title, an MCP
        // server name from a repository's own config), and the terminal acts on control sequences
        // instead of showing them, so every row and the title are stripped on the way in.
        lines = [.. lines.Select(TerminalTextSanitizer.SanitizeLine)];
        title = TerminalTextSanitizer.SanitizeLine(title);

        _overlayKind = kind;
        _overlayHumanPrompt = false;
        _overlayProseLines = showFilter || kind == CommandCenterOverlayKind.CommandPalette ? null : lines;
        _overlayProseWrapWidth = 0;
        OverlayAnswer.Visible = false;
        try
        {
            OverlayAnswer.Text = string.Empty;
        }
        catch
        {
        }

        // The palette is a list of actions, not prose: it renders through the list view so the row
        // Enter will run is highlighted, and its rows stay one-to-one with the actions behind them.
        // Help renders through the list view too, wrapped, so ↑↓, PgUp/PgDn and Home/End scroll it:
        // as a label it was clipped to the frame and lost its last lines on any ordinary terminal.
        bool listBacked = kind is CommandCenterOverlayKind.CommandPalette or CommandCenterOverlayKind.Help;

        OverlayPane.Title = title;
        OverlayPane.Visible = true;
        _overlayShowFilter = showFilter;
        OverlayFilter.Visible = showFilter;
        OverlayFilter.Text = string.Empty;

        if (kind == CommandCenterOverlayKind.CommandPalette)
        {
            SetPickerRows(lines, lines.Count > 0 ? 0 : -1);
        }
        else
        {
            _overlayLines.Clear();
            foreach (string line in lines)
            {
                _overlayLines.Add(line);
            }
        }

        if (showFilter || listBacked)
        {
            OverlayBody.Visible = false;
            OverlayBody.Text = string.Empty;
            OverlayList.Visible = true;
            OverlayList.Y = showFilter ? 1 : 0;

            // No fill margin with or without the filter row: the Y offset already makes room for it.
            OverlayList.Height = Dim.Fill();
            if (_overlayLines.Count > 0)
            {
                OverlayList.SelectedItem = 0;
            }
        }
        else
        {
            OverlayList.Visible = false;
            OverlayBody.Visible = true;
            OverlayBody.Y = 0;
            OverlayBody.Height = Dim.Fill();
            OverlayBody.Text = string.Join('\n', lines);
        }

        // Recompute frame to content height before focusing (half-screen default is too tall for confirms).
        ApplyAbsoluteLayout(_cols, _rows);

        if (showFilter)
        {
            OverlayFilter.SetFocus();
        }
        else if (listBacked)
        {
            OverlayList.SetFocus();
        }
        else
        {
            OverlayBody.SetFocus();
        }
    }

    /// <summary>
    /// Hard-modal HumanPrompt: complete question and prompt ID in a scrollable ListView;
    /// multiline answer TextView below.
    /// </summary>
    public void ShowHumanPromptOverlay(string question, string promptId, string? statusMessage)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(promptId);

        // The question is model text. Line breaks are kept (a question may run to several lines), but
        // nothing a terminal would act on survives. The prompt id is only displayed here: the id the
        // answer is sent back with is the request's own, never this copy.
        question = TerminalTextSanitizer.SanitizeBlock(question);
        promptId = TerminalTextSanitizer.SanitizeLine(promptId);
        statusMessage = statusMessage is null ? null : TerminalTextSanitizer.SanitizeLine(statusMessage);

        _overlayKind = CommandCenterOverlayKind.HumanPrompt;
        _overlayHumanPrompt = true;
        _overlayProseLines = null;
        _overlayProseWrapWidth = 0;
        _overlayShowFilter = false;
        OverlayPane.Title = "Mage asks";
        OverlayPane.Visible = true;
        OverlayFilter.Visible = false;
        OverlayFilter.Text = string.Empty;
        OverlayList.Visible = true;

        List<string> lines =
        [
            question,
            string.Empty,
            $"promptId: {promptId}",
        ];
        lines.AddRange(HumanPromptOverlayContent.HintLines);
        if (!string.IsNullOrWhiteSpace(statusMessage))
        {
            lines.Add(string.Empty);
            lines.Add(statusMessage!);
        }

        _humanPromptLines = lines.SelectMany(static line => line.Split('\n')).ToArray();

        _humanPromptWrapWidth = 0;

        int answerRows = HumanPromptOverlayContent.AnswerViewportRows;
        OverlayBody.Visible = false;
        OverlayList.Y = 0;

        OverlayAnswer.Visible = true;
        OverlayAnswer.Height = answerRows;
        OverlayAnswer.Width = Dim.Fill();

        ApplyAbsoluteLayout(_cols, _rows);

        OverlayList.SelectedItem = 0;

        OverlayList.EnsureSelectedItemVisible();

        OverlayAnswer.SetFocus();
    }

    public void PageHumanPromptQuestion(bool down)
    {
        if (_overlayLines.Count == 0)
        {
            return;
        }

        int pageRows = Math.Max(1, OverlayList.Viewport.Height - 1);

        OverlayList.SelectedItem = Math.Clamp(
            (OverlayList.SelectedItem ?? 0) + (down ? pageRows : -pageRows),
            0,
            _overlayLines.Count - 1);

        OverlayList.EnsureSelectedItemVisible();
    }

    public string GetHumanPromptAnswer()
    {
        try
        {
            var lines = OverlayAnswer.GetAllLines();
            if (lines is { Count: > 0 })
            {
                return JoinComposerLines(lines);
            }
        }
        catch
        {
        }

        return OverlayAnswer.Text?.ToString() ?? string.Empty;
    }

    public void ClearHumanPromptAnswer()
    {
        try
        {
            OverlayAnswer.Text = string.Empty;
        }
        catch
        {
        }
    }

    public void HideOverlayVisual()
    {
        _overlayKind = CommandCenterOverlayKind.None;
        OverlayPane.Visible = false;
        OverlayFilter.Visible = false;
        OverlayFilter.Text = string.Empty;
        OverlayBody.Visible = false;
        OverlayBody.Text = string.Empty;
        OverlayList.Visible = false;
        OverlayAnswer.Visible = false;
        try
        {
            OverlayAnswer.Text = string.Empty;
        }
        catch
        {
        }

        _overlayShowFilter = false;
        _overlayHumanPrompt = false;
        _overlayProseLines = null;
        _overlayProseWrapWidth = 0;
        _humanPromptLines = [];
        _humanPromptWrapWidth = 0;
        _overlayLines.Clear();
    }

    /// <summary>All choice lists show the pending Enter target even while their filter has focus.</summary>
    private static string RenderPickerRow(string row, int index, int selectedIndex) =>
        selectedIndex < 0 ? row : $"{(index == selectedIndex ? "> " : "  ")}{row}";

    private void SetPickerRows(IReadOnlyList<string> rows, int selectedIndex)
    {
        _pickerRows = rows;

        _overlayProseLines = null;

        _overlayProseWrapWidth = 0;

        _overlayLines.Clear();

        foreach (string row in rows)
        {
            _overlayLines.Add(row);
        }

        UpdatePickerSelection(selectedIndex);
    }

    private void UpdatePickerSelection(int selectedIndex)
    {
        _pickerSelectedIndex = selectedIndex;

        for (int i = 0; i < _pickerRows.Count; i++)
        {
            _overlayLines[i] = RenderPickerRow(_pickerRows[i], i, selectedIndex);
        }

        try
        {
            OverlayList.SelectedItem = Math.Max(0, selectedIndex);

            OverlayList.EnsureSelectedItemVisible();
        }
        catch
        {
        }
    }

    /// <summary>
    /// Opens the model drop-down as a filterable list, the same shape the Sessions picker uses —
    /// the only overlay form in this codebase that is genuinely keyboard-navigable.
    /// </summary>
    public void ShowModelPickerOverlay(CommandCenterState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        _overlayKind = CommandCenterOverlayKind.ModelPicker;
        _overlayHumanPrompt = false;
        OverlayAnswer.Visible = false;
        try
        {
            OverlayAnswer.Text = string.Empty;
        }
        catch
        {
        }

        // The first row is a blank text field; the title says so, or it reads as an empty row.
        OverlayPane.Title = "Models · type to filter";
        OverlayPane.Visible = true;
        _overlayShowFilter = true;
        OverlayBody.Visible = false;
        OverlayBody.Text = string.Empty;
        OverlayFilter.Visible = true;
        try
        {
            OverlayFilter.Text = string.Empty;
        }
        catch
        {
        }

        OverlayList.Visible = true;
        OverlayList.Y = 1;

        // Dim.Fill(), not Dim.Fill(1): see the OverlayList initializer.
        OverlayList.Height = Dim.Fill();
        RefreshModelList(state);
        ApplyAbsoluteLayout(_cols, _rows);
        OverlayFilter.SetFocus();
    }

    /// <summary>
    /// Refills the overlay rows from the current filter and highlights the active model, so opening
    /// the drop-down starts on the model prompts are already going to.
    /// </summary>
    public void RefreshModelList(CommandCenterState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        IReadOnlyList<ModelPickerItem> visible = state.FilteredModels;

        int active = visible
            .Select(static (item, index) => (item, index))
            .Where(pair => string.Equals(pair.item.Model, state.Model, StringComparison.OrdinalIgnoreCase))
            .Select(static pair => pair.index)
            .DefaultIfEmpty(0)
            .First();

        state.SelectedModelIndex = visible.Count == 0 ? 0 : Math.Clamp(active, 0, visible.Count - 1);

        SetPickerRows(
            CommandCenterModelPicker.Render(visible, state.Model),
            visible.Count > 0 ? state.SelectedModelIndex : -1);
    }

    /// <summary>
    /// Moves the model selection. Separate from <see cref="MoveSessionSelection"/> on purpose: that
    /// one clamps to the sessions list, and sharing it would bound one list by the other's length.
    /// </summary>
    public void MoveModelSelection(int delta, CommandCenterState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        IReadOnlyList<ModelPickerItem> list = state.FilteredModels;
        if (list.Count == 0)
        {
            return;
        }

        int current = Math.Clamp(OverlayList.SelectedItem ?? 0, 0, list.Count - 1);
        int next = Math.Clamp(current + delta, 0, list.Count - 1);
        state.SelectedModelIndex = next;

        UpdatePickerSelection(next);
    }

    public void FocusModelSelector(IApplication? app = null)
    {
        _ = app;

        if (!ModelSelectorVisible)
        {
            FocusInput();
            return;
        }

        HideOverlayVisual();
        ModelSelector.CanFocus = true;
        if (!ModelSelector.HasFocus)
        {
            ModelSelector.SetFocus();
        }
    }

    private void UpdateHeader(CommandCenterState state)
    {
        Header.Text = TruncateToWidth(
            state.FormatHeaderText(includeModel: !ModelSelectorVisible),
            Math.Max(8, Header.Frame.Width - 2));

        if (!ModelSelectorVisible)
        {
            ModelSelector.Text = string.Empty;
            return;
        }

        bool focused = state.FocusRegion == CommandCenterFocusRegion.Model || ModelSelector.HasFocus;

        ModelSelector.Text = TruncateToWidth(
            CommandCenterModelPicker.RenderSelector(state.Model, focused),
            Math.Max(8, ModelSelector.Frame.Width));
    }

    public void ShowSessionPickerOverlay()
    {
        _overlayKind = CommandCenterOverlayKind.SessionPicker;
        _overlayHumanPrompt = false;
        _overlayProseLines = null;
        _overlayProseWrapWidth = 0;
        OverlayAnswer.Visible = false;
        try
        {
            OverlayAnswer.Text = string.Empty;
        }
        catch
        {
        }

        OverlayPane.Title = "Sessions";
        OverlayPane.Visible = true;
        _overlayShowFilter = true;
        OverlayBody.Visible = false;
        OverlayBody.Text = string.Empty;
        OverlayFilter.Text = string.Empty;
        OverlayFilter.Visible = true;
        OverlayList.Visible = true;
        OverlayList.Y = 1;

        // Dim.Fill(), not Dim.Fill(1): see the OverlayList initializer. The rows arrive afterwards,
        // through RefreshSessionList, which re-measures the frame once they do.
        OverlayList.Height = Dim.Fill();
        ApplyAbsoluteLayout(_cols, _rows);
        OverlayFilter.SetFocus();
    }

    public bool IsOverlayFocused =>
        OverlayPane.Visible
        && (OverlayList.HasFocus || OverlayFilter.HasFocus || OverlayBody.HasFocus || OverlayAnswer.HasFocus);

    public int GetOverlaySelectedIndex() =>
        _overlayLines.Count == 0 ? -1 : Math.Clamp(OverlayList.SelectedItem ?? 0, 0, _overlayLines.Count - 1);

    /// <summary>
    /// Moves the command palette highlight. Bounded by the overlay's own rows rather than the
    /// sessions list: clamping it to the session count would put most palette entries out of reach.
    /// </summary>
    public void MovePaletteSelection(int delta)
    {
        if (_overlayLines.Count == 0)
        {
            return;
        }

        int current = Math.Clamp(OverlayList.SelectedItem ?? 0, 0, _overlayLines.Count - 1);
        int next = Math.Clamp(current + delta, 0, _overlayLines.Count - 1);

        if (_overlayKind == CommandCenterOverlayKind.CommandPalette)
        {
            if (_pickerSelectedIndex >= 0)
            {
                UpdatePickerSelection(next);
            }

            return;
        }

        try
        {
            OverlayList.SelectedItem = next;
            OverlayList.EnsureSelectedItemVisible();
        }
        catch
        {
        }
    }

    /// <summary>The narrowest palette row: an overlay frame of the shared 60-cell default width.</summary>
    private const int MinimumPaletteRowWidth = OverlayLayout.DefaultMaxWidth - 2;

    /// <summary>
    /// The width every palette row is rendered at. The overlay frame is sized from its widest row,
    /// so the frame comes out at exactly this plus its border and the two cannot drift apart.
    /// </summary>
    private int _paletteRowWidth = MinimumPaletteRowWidth;

    /// <summary>
    /// Opens the command palette — the curated actions or, in <see cref="CommandPaletteMode.Slash"/>,
    /// every slash command — as a two-column list under a filter field that has the keyboard, the
    /// same shape the model and session pickers use.
    /// </summary>
    public void ShowPaletteOverlay(CommandCenterState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        _overlayKind = CommandCenterOverlayKind.CommandPalette;

        _overlayHumanPrompt = false;

        OverlayAnswer.Visible = false;

        try
        {
            OverlayAnswer.Text = string.Empty;
        }
        catch
        {
        }

        OverlayPane.Title = state.PaletteMode == CommandPaletteMode.Slash
            ? "Slash commands · type to filter"
            : "Commands · type to filter";

        OverlayPane.Visible = true;

        _overlayShowFilter = true;

        OverlayBody.Visible = false;

        OverlayBody.Text = string.Empty;

        OverlayFilter.Visible = true;

        OverlayFilter.Text = state.PaletteFilter;

        OverlayList.Visible = true;

        OverlayList.Y = 1;

        // The list already starts below the filter row; a fill margin on top of that would hide the
        // last row of a list that exactly fills its frame.
        OverlayList.Height = Dim.Fill();

        _paletteRowWidth = Math.Clamp(
            CommandPaletteCatalog.NaturalRowWidth(state.PaletteMode) + 1 + PickerCursorWidth,
            MinimumPaletteRowWidth,
            Math.Max(MinimumPaletteRowWidth, Math.Min(_cols - 6, OverlayLayout.AbsoluteMaxWidth - 2)));

        RefreshPaletteList(state);

        ApplyAbsoluteLayout(_cols, _rows);

        OverlayFilter.SetFocus();

        OverlayFilter.MoveEnd();
    }

    /// <summary>
    /// Refills the palette from the current filter and highlights the first row, which is the best
    /// match for what has been typed. Every row comes from the palette catalog, never from the host
    /// or a model, so nothing here needs stripping.
    /// </summary>
    public void RefreshPaletteList(CommandCenterState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        IReadOnlyList<CommandPaletteEntry> entries = state.FilteredPaletteEntries;

        SetPickerRows(
            CommandPaletteCatalog.Render(entries, state.PaletteMode, _paletteRowWidth - PickerCursorWidth),
            entries.Count > 0 ? 0 : -1);
    }

    /// <summary>
    /// Replaces the composer text and leaves the caret at its end, so whatever is typed next
    /// continues the line — how the slash menu hands a command back for its argument.
    /// </summary>
    public void SetComposerText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        Input.Text = text;

        Input.MoveEnd();

        if (!_layoutInProgress)
        {
            ApplyAbsoluteLayout(_cols, _rows);
        }
    }

    public void MoveSessionSelection(int delta, CommandCenterState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        // Overlay arrow / j-k keys route here for every overlay kind, but only the session picker is
        // bound to the session rows. Any other overlay — palette, MCP status, help — owns a shorter
        // list of its own: clamping to the session count would put its lower entries out of reach,
        // and assigning a session index to it walks past its last row.
        if (OverlayPane.Visible && _overlayKind != CommandCenterOverlayKind.SessionPicker)
        {
            MovePaletteSelection(delta);

            return;
        }

        IReadOnlyList<SessionListItem> list = _boundSessions;
        if (list.Count == 0)
        {
            return;
        }

        ListView view = OverlayPane.Visible ? OverlayList : SessionsView;
        int current = Math.Clamp(view.SelectedItem ?? 0, 0, list.Count - 1);
        int next = Math.Clamp(current + delta, 0, list.Count - 1);
        view.SelectedItem = next;
        state.SelectedSessionId = list[next].Id;
        try
        {
            view.EnsureSelectedItemVisible();
        }
        catch
        {
        }

        // Refresh > markers for the new selection without resetting focus.
        RefreshSessionList(state);
        UpdateFocusChrome(state);
    }

    public void ScrollLogUp(int lines = 1)
    {
        if (_logLines.Count == 0)
        {
            return;
        }

        _followTail = false;
        for (int i = 0; i < Math.Max(1, lines); i++)
        {
            LogView.MoveUp();
        }

        SyncFollowTailFromSelection();
        EnsureLogSelectionVisible();
    }

    public void ScrollLogDown(int lines = 1)
    {
        if (_logLines.Count == 0)
        {
            return;
        }

        for (int i = 0; i < Math.Max(1, lines); i++)
        {
            LogView.MoveDown();
        }

        SyncFollowTailFromSelection();
        EnsureLogSelectionVisible();
    }

    public void PageLogUp()
    {
        if (_logLines.Count == 0)
        {
            return;
        }

        _followTail = false;
        LogView.MovePageUp();
        SyncFollowTailFromSelection();
        EnsureLogSelectionVisible();
    }

    public void PageLogDown()
    {
        if (_logLines.Count == 0)
        {
            return;
        }

        LogView.MovePageDown();
        SyncFollowTailFromSelection();
        EnsureLogSelectionVisible();
    }

    public void ScrollLogHome()
    {
        if (_logLines.Count == 0)
        {
            return;
        }

        _followTail = false;
        LogView.MoveHome();
        SyncFollowTailFromSelection();
        EnsureLogSelectionVisible();
    }

    public void ScrollLogEnd()
    {
        if (_logLines.Count == 0)
        {
            return;
        }

        LogView.MoveEnd();
        _followTail = true;
        EnsureLogSelectionVisible();
    }

    public void ScrollIncantationsUp(int lines = 1)
    {
        if (_incantationLines.Count == 0)
        {
            return;
        }

        _incantationsFollowTail = false;
        for (int i = 0; i < Math.Max(1, lines); i++)
        {
            IncantationsView.MoveUp();
        }

        SyncIncantationsFollowTailFromSelection();
        try
        {
            IncantationsView.EnsureSelectedItemVisible();
        }
        catch
        {
        }
    }

    public void ScrollIncantationsDown(int lines = 1)
    {
        if (_incantationLines.Count == 0)
        {
            return;
        }

        for (int i = 0; i < Math.Max(1, lines); i++)
        {
            IncantationsView.MoveDown();
        }

        SyncIncantationsFollowTailFromSelection();
        try
        {
            IncantationsView.EnsureSelectedItemVisible();
        }
        catch
        {
        }
    }

    public void PageIncantationsUp()
    {
        if (_incantationLines.Count == 0)
        {
            return;
        }

        _incantationsFollowTail = false;
        IncantationsView.MovePageUp();
        SyncIncantationsFollowTailFromSelection();
        try
        {
            IncantationsView.EnsureSelectedItemVisible();
        }
        catch
        {
        }
    }

    public void PageIncantationsDown()
    {
        if (_incantationLines.Count == 0)
        {
            return;
        }

        IncantationsView.MovePageDown();
        SyncIncantationsFollowTailFromSelection();
        try
        {
            IncantationsView.EnsureSelectedItemVisible();
        }
        catch
        {
        }
    }

    public void ScrollIncantationsHome()
    {
        if (_incantationLines.Count == 0)
        {
            return;
        }

        _incantationsFollowTail = false;
        IncantationsView.MoveHome();
        SyncIncantationsFollowTailFromSelection();
        try
        {
            IncantationsView.EnsureSelectedItemVisible();
        }
        catch
        {
        }
    }

    public void ScrollIncantationsEnd()
    {
        if (_incantationLines.Count == 0)
        {
            return;
        }

        _incantationsFollowTail = true;
        IncantationsView.MoveEnd();
        SyncIncantationsFollowTailFromSelection();
        try
        {
            IncantationsView.EnsureSelectedItemVisible();
        }
        catch
        {
        }
    }

    public void ApplyAbsoluteLayout(int cols, int rows)
    {
        if (_layoutInProgress)
        {
            return;
        }

        _layoutInProgress = true;
        try
        {
            ApplyAbsoluteLayoutCore(cols, rows);
        }
        finally
        {
            _layoutInProgress = false;
        }
    }

    private void ApplyAbsoluteLayoutCore(int cols, int rows)
    {
        _cols = Math.Max(cols, 2);
        _rows = Math.Max(rows, 3);

        X = 0;
        Y = 0;
        Width = _cols;
        Height = _rows;

        LineStyle chrome = CommandCenterTheme.PaneBorderStyle;
        HeaderPane.BorderStyle = chrome;
        SessionsPane.BorderStyle = chrome;
        ContextTelemetryFrame.BorderStyle = chrome;
        TranscriptPane.BorderStyle = chrome;
        Input.BorderStyle = chrome;
        OverlayPane.BorderStyle = chrome;

        bool showSidebar = _cols >= 100;
        SidebarVisible = showSidebar;
        SessionsPane.Visible = showSidebar;

        bool showBrand = CommandCenterBrandBanner.Fits(_cols, _rows);
        Banner.Visible = showBrand;
        Rights.Visible = showBrand;
        Banner.Text = showBrand ? CommandCenterBrandBanner.AsText() : string.Empty;
        Rights.Text = showBrand ? CommandCenterBrandBanner.RightsBlurb : string.Empty;

        // Without rows of its own the brand moves into the border title, which costs none.
        HeaderPane.Title = showBrand ? string.Empty : CommandCenterBrandBanner.CompactTitle;

        int headerH = showBrand ? BorderedHeaderWithBrandHeight : BorderedHeaderCompactHeight;
        int footerH = FooterHeight;

        // First-pass viewport width estimate: full width minus left/right border.
        int composerOuterW = _cols;
        int viewportWidth = Math.Max(1, composerOuterW - ComposerLayout.BorderOverhead);
        if (_reserveComposerScrollbar)
        {
            viewportWidth = Math.Max(1, viewportWidth - ComposerLayout.ScrollbarReservation);
        }

        string composerText = GetComposerText();
        // Prefer the larger of cell-wrap count and TextView.Lines so we never under-size
        // while the caret is on a trailing blank line the string join might under-count.
        int lineFloor = 1;
        try
        {
            lineFloor = Math.Max(1, Input.Lines);
        }
        catch
        {
        }

        int wrapped = Math.Max(ComposerLayout.CountWrappedRows(composerText, Math.Max(1, viewportWidth)), lineFloor);
        ComposerLayoutResult measure = ComposerLayout.Measure(
            composerText,
            viewportWidth + (_reserveComposerScrollbar ? ComposerLayout.ScrollbarReservation : 0),
            _rows,
            headerH,
            footerH,
            wrappedRowCount: wrapped);

        // Stabilize scrollbar reservation to avoid width oscillation across layout passes.
        if (measure.ReserveScrollbar != _reserveComposerScrollbar)
        {
            _reserveComposerScrollbar = measure.ReserveScrollbar;
            viewportWidth = Math.Max(1, composerOuterW - ComposerLayout.BorderOverhead);
            if (_reserveComposerScrollbar)
            {
                viewportWidth = Math.Max(1, viewportWidth - ComposerLayout.ScrollbarReservation);
            }

            wrapped = Math.Max(
                ComposerLayout.CountWrappedRows(composerText, Math.Max(1, viewportWidth)),
                lineFloor);
            measure = ComposerLayout.Measure(
                composerText,
                viewportWidth + (_reserveComposerScrollbar ? ComposerLayout.ScrollbarReservation : 0),
                _rows,
                headerH,
                footerH,
                wrappedRowCount: wrapped);
            _reserveComposerScrollbar = measure.ReserveScrollbar;
        }

        int inputH = measure.InputHeight;

        if (headerH + inputH + footerH + ComposerLayout.MinBodyHeight > _rows)
        {
            showBrand = false;
            Banner.Visible = false;
            Rights.Visible = false;
            Banner.Text = string.Empty;
            Rights.Text = string.Empty;
            HeaderPane.Title = CommandCenterBrandBanner.CompactTitle;
            headerH = Math.Min(BorderedHeaderCompactHeight, Math.Max(3, _rows / 5));
            int tightWidth = Math.Max(1, _cols - ComposerLayout.BorderOverhead);
            wrapped = Math.Max(ComposerLayout.CountWrappedRows(composerText, tightWidth), lineFloor);
            measure = ComposerLayout.Measure(
                composerText,
                tightWidth,
                _rows,
                headerH,
                footerH,
                wrappedRowCount: wrapped);
            inputH = measure.InputHeight;
            _reserveComposerScrollbar = measure.ReserveScrollbar;
        }

        if (showBrand)
        {
            Banner.Y = 0;
            Banner.Height = CommandCenterBrandBanner.RowCount;
            Rights.Y = CommandCenterBrandBanner.RowCount;
            Rights.Height = 1;
            Header.Y = CommandCenterBrandBanner.BrandedContentRows;
        }
        else
        {
            Header.Y = 0;
        }

        Header.Height = 1;

        // The selector needs room for a model id without crowding the status line out; below that
        // it is hidden entirely rather than rendered truncated to uselessness.
        const int ModelSelectorMinCols = 72;

        const int ModelSelectorWidth = 30;

        ModelSelectorVisible = _cols >= ModelSelectorMinCols;

        ModelSelector.Visible = ModelSelectorVisible;

        ModelSelector.CanFocus = ModelSelectorVisible;

        ModelSelector.Y = Header.Y;

        if (ModelSelectorVisible)
        {
            int selectorX = Math.Max(0, _cols - ModelSelectorWidth - 3);

            ModelSelector.Width = ModelSelectorWidth;

            ModelSelector.X = selectorX;

            Header.Width = Math.Max(8, selectorX - 1);
        }
        else
        {
            ModelSelector.Width = 0;

            Header.Width = Dim.Fill();
        }

        if (_headerState is { } headerState)
        {
            UpdateHeader(headerState);
        }

        int bodyH = Math.Max(ComposerLayout.MinBodyHeight, _rows - headerH - inputH - footerH);
        // If body ate into composer due to MinBodyHeight, shrink composer content further.
        int maxInputFromBody = Math.Max(
            ComposerLayout.MinContentRows + ComposerLayout.BorderOverhead,
            _rows - headerH - footerH - ComposerLayout.MinBodyHeight);
        if (inputH > maxInputFromBody)
        {
            inputH = maxInputFromBody;
            bodyH = Math.Max(ComposerLayout.MinBodyHeight, _rows - headerH - inputH - footerH);
        }

        int sidebarW = showSidebar ? Math.Min(SidebarWidth, Math.Max(14, _cols / 4)) : 0;

        bool showContextTelemetry = showSidebar
            && _showContextTelemetry
            && bodyH >= ContextTelemetry.Height + ComposerLayout.MinTranscriptHeight;

        int contextTelemetryH = showContextTelemetry
            ? Math.Min(ContextTelemetry.Height, Math.Max(5, bodyH / 2))
            : 0;

        int sessionsH = Math.Max(1, bodyH - contextTelemetryH);

        int transcriptW = Math.Max(1, _cols - sidebarW);
        _logContentWidth = Math.Max(8, transcriptW - 3);
        _incantationContentWidth = _logContentWidth;

        int incantH = Math.Max(
            ComposerLayout.MinIncantationsHeight,
            bodyH / 3);
        int transcriptH = bodyH - incantH;
        if (transcriptH < ComposerLayout.MinTranscriptHeight)
        {
            transcriptH = ComposerLayout.MinTranscriptHeight;
            incantH = Math.Max(ComposerLayout.MinIncantationsHeight, bodyH - transcriptH);
        }

        if (incantH + transcriptH > bodyH)
        {
            incantH = Math.Max(ComposerLayout.MinIncantationsHeight, bodyH - ComposerLayout.MinTranscriptHeight);
            transcriptH = Math.Max(ComposerLayout.MinTranscriptHeight, bodyH - incantH);
        }

        HeaderPane.X = 0;
        HeaderPane.Y = 0;
        HeaderPane.Width = _cols;
        HeaderPane.Height = headerH;

        if (showSidebar)
        {
            SessionsPane.X = 0;
            SessionsPane.Y = headerH;
            SessionsPane.Width = sidebarW;
            SessionsPane.Height = sessionsH;
            SessionsPane.Visible = true;

            ContextTelemetryFrame.X = 0;

            ContextTelemetryFrame.Y = headerH + sessionsH;

            ContextTelemetryFrame.Width = sidebarW;

            ContextTelemetryFrame.Height = contextTelemetryH;

            ContextTelemetryFrame.Visible = showContextTelemetry;

            TranscriptPane.X = sidebarW;
            TranscriptPane.Y = headerH;
            TranscriptPane.Width = transcriptW;
            TranscriptPane.Height = transcriptH;

            IncantationsPane.X = sidebarW;
            IncantationsPane.Y = headerH + transcriptH;
            IncantationsPane.Width = transcriptW;
            IncantationsPane.Height = incantH;
        }
        else
        {
            SessionsPane.Visible = false;

            ContextTelemetryFrame.Visible = false;

            TranscriptPane.X = 0;
            TranscriptPane.Y = headerH;
            TranscriptPane.Width = _cols;
            TranscriptPane.Height = transcriptH;

            IncantationsPane.X = 0;
            IncantationsPane.Y = headerH + transcriptH;
            IncantationsPane.Width = _cols;
            IncantationsPane.Height = incantH;
        }

        Input.X = 0;
        Input.Y = headerH + bodyH;
        Input.Width = _cols;
        Input.Height = inputH;

        Footer.X = 0;
        Footer.Y = headerH + bodyH + inputH;
        Footer.Width = _cols;
        Footer.Height = footerH;

        int longestOverlay = 0;
        foreach (string line in _overlayHumanPrompt ? _humanPromptLines : _overlayProseLines ?? _overlayLines)
        {
            int cells = TerminalCellMetrics.MeasureWidth(line);

            if (cells > longestOverlay)
            {
                longestOverlay = cells;
            }
        }

        int overlayW = OverlayLayout.MeasureWidth(_cols, longestOverlay);

        // Keep complete sanitized prose so narrowing and widening both reflow from the source.
        // Picker rows retain their one-to-one action mapping and are never wrapped here.
        int proseWidth = Math.Max(8, overlayW - 2);

        if (_overlayProseLines is not null && proseWidth != _overlayProseWrapWidth)
        {
            int selected = OverlayList.SelectedItem ?? 0;

            _overlayProseWrapWidth = proseWidth;

            _overlayLines.Clear();

            foreach (string line in OverlayLayout.WrapLines(_overlayProseLines, proseWidth))
            {
                _overlayLines.Add(line);
            }

            OverlayList.SelectedItem = Math.Clamp(selected, 0, Math.Max(0, _overlayLines.Count - 1));

            if (OverlayBody.Visible)
            {
                OverlayBody.Text = string.Join('\n', _overlayLines);
            }
        }

        // The question viewport reserves one column for its scrollbar in addition to the frame.
        // Reflow from the complete sanitized text when the terminal width changes.
        int questionWidth = Math.Max(8, overlayW - 3);

        if (_overlayHumanPrompt && questionWidth != _humanPromptWrapWidth)
        {
            int selected = OverlayList.SelectedItem ?? 0;

            _humanPromptWrapWidth = questionWidth;

            _overlayLines.Clear();

            foreach (string line in OverlayLayout.WrapLines(_humanPromptLines, questionWidth, maxWrappedRows: null))
            {
                _overlayLines.Add(line);
            }

            OverlayList.SelectedItem = Math.Clamp(selected, 0, Math.Max(0, _overlayLines.Count - 1));
        }

        int contentRows = _overlayLines.Count;
        if (_overlayHumanPrompt)
        {
            contentRows += HumanPromptOverlayContent.AnswerViewportRows;
        }

        int overlayH = OverlayPane.Visible
            ? OverlayLayout.MeasureHeight(
                contentRows,
                _overlayShowFilter || OverlayFilter.Visible,
                bodyH,
                _rows,
                headerH)
            : OverlayLayout.MinHeight;
        OverlayPane.X = Math.Max(0, (_cols - overlayW) / 2);
        OverlayPane.Y = Math.Max(headerH, (_rows - overlayH) / 2);
        OverlayPane.Width = overlayW;
        OverlayPane.Height = overlayH;

        if (_overlayHumanPrompt && OverlayAnswer.Visible)
        {
            int answerRows = HumanPromptOverlayContent.AnswerViewportRows;
            int bodyRows = Math.Max(1, overlayH - 2 - answerRows);
            OverlayList.Height = bodyRows;
            OverlayAnswer.Y = bodyRows;
            OverlayAnswer.Height = answerRows;
        }

        if (_boundLog is not null)
        {
            RefreshLogLines(_boundLog, preserveScroll: true);
        }

        if (_boundIncantations is not null)
        {
            RefreshIncantationLines(_boundIncantations, preserveScroll: true);
        }

        // TextView may scroll to keep the caret visible while still at the old height
        // (e.g. 2nd newline with 2 content rows → Viewport.Y=1). After we grow to fit,
        // that offset sticks and hides the first line — pin to top when content fits.
        SyncComposerScroll(contentFits: !measure.ReserveScrollbar);

        try
        {
            SetNeedsLayout();
        }
        catch
        {
        }
    }

    /// <summary>
    /// Configures the composer (and the ask_human answer) TextView for soft-wrap. Terminal.Gui couples
    /// <c>EnterKeyAddsLine=false</c> to <c>Multiline=false</c> and <c>WordWrap=false</c>, so it stays
    /// true; Enter never reaches TextView's own binding anyway, because the host's KeyDown handler maps
    /// bare Enter to send and every other Enter-like chord to <see cref="Command.NewLine"/> and marks the
    /// key handled first.
    /// </summary>
#pragma warning disable CS0618
    internal static void ConfigureComposerTextView(TextView input)
#pragma warning restore CS0618
    {
        ArgumentNullException.ThrowIfNull(input);
        input.Multiline = true;
        input.WordWrap = true;
        // Tab cycles Command Center panes — never insert \t into the composer.
        input.TabKeyAddsTab = false;
        // Leave EnterKeyAddsLine at its Multiline=true default (true). Setting it false
        // clears Multiline/WordWrap in Terminal.Gui 2.4.17.
    }

    private void SyncComposerScroll(bool contentFits)
    {
        try
        {
            if (contentFits)
            {
                // Pin top so a pre-grow caret scroll (Viewport.Y>0) cannot hide earlier lines.
                System.Drawing.Rectangle vp = Input.Viewport;
                if (vp.Y != 0 || vp.X != 0)
                {
                    Input.ScrollTo(System.Drawing.Point.Empty);
                }

                return;
            }

            Input.PositionCursor();
        }
        catch
        {
        }
    }

    private static string JoinComposerLines(System.Collections.IList lines)
    {
        if (lines.Count == 0)
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0)
            {
                _ = sb.Append('\n');
            }

            if (lines[i] is System.Collections.Generic.List<Cell> cells)
            {
                foreach (Cell cell in cells)
                {
                    _ = sb.Append(cell.Grapheme);
                }
            }
            else if (lines[i] is string s)
            {
                _ = sb.Append(s);
            }
        }

        return sb.ToString();
    }

    private void RefreshSessionList(CommandCenterState state)
    {
        _boundSessions = state.FilteredSessions;

        int selectedIndex = _boundSessions.Count > 0 ? 0 : -1;

        for (int i = 0; i < _boundSessions.Count; i++)
        {
            if (_boundSessions[i].Id == state.SelectedSessionId)
            {
                selectedIndex = i;

                break;
            }

            if (_boundSessions[i].Id == state.SessionId)
            {
                selectedIndex = i;
            }
        }

        List<string> rows = [];

        if (_boundSessions.Count == 0)
        {
            rows.Add("(no sessions yet)");
        }
        else
        {
            foreach (SessionListItem item in _boundSessions)
            {
                string active = state.SessionId == item.Id ? CommandCenterModelPicker.ActiveMarker : " ";

                rows.Add($"{active} {item.DisplayLine}");
            }

            state.SelectedSessionId = _boundSessions[selectedIndex].Id;
        }

        _sessionLines.Clear();

        for (int i = 0; i < rows.Count; i++)
        {
            _sessionLines.Add(RenderPickerRow(rows[i], i, selectedIndex));
        }

        if (selectedIndex >= 0)
        {
            SessionsView.SelectedItem = selectedIndex;

            try
            {
                SessionsView.EnsureSelectedItemVisible();
            }
            catch
            {
            }
        }

        if (OverlayPane.Visible && _overlayKind == CommandCenterOverlayKind.SessionPicker)
        {
            int previousRows = _overlayLines.Count;

            SetPickerRows(rows, selectedIndex);

            // The picker opens before its rows arrive. Measure again when filtering changes their count.
            if (_overlayLines.Count != previousRows)
            {
                ApplyAbsoluteLayout(_cols, _rows);
            }
        }
    }

    private void SyncOverlay(CommandCenterState state)
    {
        if (state.Overlay == CommandCenterOverlayKind.None && OverlayPane.Visible
            && _overlayKind != CommandCenterOverlayKind.SessionPicker)
        {
            // Host may leave session picker open; don't auto-hide Sessions overlay here.
        }
    }

    private void UpdateFocusChrome(CommandCenterState state)
    {
        SessionsPane.Title = state.FocusRegion == CommandCenterFocusRegion.Sessions
            ? "Sessions ●"
            : "Sessions";
        TranscriptPane.Title = state.FocusRegion == CommandCenterFocusRegion.Transcript
            ? "Transcript ●"
            : "Transcript";
        IncantationsPane.Title = state.FocusRegion == CommandCenterFocusRegion.Incantations
            ? "Incantations ●"
            : "Incantations";
        Input.Title = state.FocusRegion == CommandCenterFocusRegion.Composer
            ? CommandCenterGuidance.ComposerFocusedTitle
            : "Composer";

        if (OverlayPane.Visible && !string.IsNullOrEmpty(OverlayPane.Title?.ToString()))
        {
            string raw = OverlayPane.Title.ToString()!;
            string baseTitle = raw.EndsWith(" ●", StringComparison.Ordinal) ? raw[..^2] : raw;
            OverlayPane.Title = state.FocusRegion == CommandCenterFocusRegion.Overlay
                || (state.FocusRegion == CommandCenterFocusRegion.Sessions && baseTitle == "Sessions")
                ? $"{baseTitle} ●"
                : baseTitle;
        }
    }

    private void UpdateThinkingLabel(CommandCenterState state)
    {
        string? label = state.ThinkingActive ? state.ThinkingDisplay : state.ProviderActivityDisplay;

        ThinkingLabel.Visible = label is not null;

        ThinkingLabel.Text = label is null ? string.Empty : TruncateToWidth(label, Math.Max(8, _logContentWidth));
    }

    private void RefreshLogLines(SessionLogBuffer log, bool preserveScroll)
    {
        if (preserveScroll && !_followTail)
        {
            int idx = Math.Clamp(LogView.SelectedItem ?? 0, 0, Math.Max(0, _logLineAnchors.Count - 1));
            if (_logLineAnchors.Count > 0)
            {
                _preservedLogEntryId = _logLineAnchors[idx];
                _preservedLogEntryLineOffset = 0;
                for (int i = idx - 1;
                     i >= 0 && _logLineAnchors[i] == _preservedLogEntryId;
                     i--)
                {
                    _preservedLogEntryLineOffset++;
                }
            }

            _preservedSelectedItem = idx;
        }

        _refreshingLog = true;
        try
        {
            log.CopyLinesTo(_logLines, _logLineAnchors, _logContentWidth);
            RestoreLogViewport();
        }
        finally
        {
            _refreshingLog = false;
        }
    }

    private void RefreshIncantationLines(IncantationStore store, bool preserveScroll)
    {
        if (preserveScroll && !_incantationsFollowTail)
        {
            int idx = Math.Clamp(
                IncantationsView.SelectedItem ?? 0,
                0,
                Math.Max(0, _incantationLineAnchors.Count - 1));
            if (_incantationLineAnchors.Count > 0)
            {
                _preservedIncantationCallId = _incantationLineAnchors[idx];
            }

            _preservedIncantationSelectedItem = idx;
        }

        _refreshingIncantations = true;
        try
        {
            store.CopyDisplayLinesTo(_incantationLines, _incantationLineAnchors, _incantationContentWidth);
            RestoreIncantationsViewport();
        }
        finally
        {
            _refreshingIncantations = false;
        }
    }

    private void RestoreLogViewport()
    {
        if (_logLines.Count == 0)
        {
            return;
        }

        if (_followTail)
        {
            int last = _logLines.Count - 1;
            LogView.SelectedItem = last;
            _preservedSelectedItem = last;
            _preservedLogEntryId = _logLineAnchors.Count > last ? _logLineAnchors[last] : null;
            _preservedLogEntryLineOffset = 0;
        }
        else if (_preservedLogEntryId is { } entryId)
        {
            int found = -1;
            for (int i = 0; i < _logLineAnchors.Count; i++)
            {
                if (_logLineAnchors[i] == entryId)
                {
                    found = i;
                    break;
                }
            }

            int idx;
            if (found >= 0)
            {
                idx = found;
                for (int offset = 0;
                     offset < _preservedLogEntryLineOffset
                     && idx + 1 < _logLineAnchors.Count
                     && _logLineAnchors[idx + 1] == entryId;
                     offset++)
                {
                    idx++;
                }
            }
            else
            {
                idx = Math.Clamp(_preservedSelectedItem, 0, _logLines.Count - 1);
            }

            LogView.SelectedItem = idx;
            _preservedSelectedItem = idx;
        }
        else
        {
            int clamped = Math.Clamp(_preservedSelectedItem, 0, _logLines.Count - 1);
            LogView.SelectedItem = clamped;
            _preservedSelectedItem = clamped;
        }

        EnsureLogSelectionVisible();
    }

    private void RestoreIncantationsViewport()
    {
        if (_incantationLines.Count == 0)
        {
            return;
        }

        if (_incantationsFollowTail)
        {
            int last = _incantationLines.Count - 1;
            IncantationsView.SelectedItem = last;
            _preservedIncantationSelectedItem = last;
            _preservedIncantationCallId =
                _incantationLineAnchors.Count > last ? _incantationLineAnchors[last] : null;
        }
        else if (_preservedIncantationCallId is { } callId)
        {
            int found = -1;
            for (int i = 0; i < _incantationLineAnchors.Count; i++)
            {
                if (string.Equals(_incantationLineAnchors[i], callId, StringComparison.Ordinal))
                {
                    found = i;
                    break;
                }
            }

            int idx = found >= 0
                ? found
                : Math.Clamp(_preservedIncantationSelectedItem, 0, _incantationLines.Count - 1);
            IncantationsView.SelectedItem = idx;
            _preservedIncantationSelectedItem = idx;
        }
        else
        {
            int clamped = Math.Clamp(_preservedIncantationSelectedItem, 0, _incantationLines.Count - 1);
            IncantationsView.SelectedItem = clamped;
            _preservedIncantationSelectedItem = clamped;
        }

        try
        {
            IncantationsView.EnsureSelectedItemVisible();
        }
        catch
        {
        }
    }

    private void SyncFollowTailFromSelection()
    {
        if (_logLines.Count == 0)
        {
            return;
        }

        int selected = LogView.SelectedItem ?? 0;
        _preservedSelectedItem = Math.Max(0, selected);
        if (selected >= 0 && selected < _logLineAnchors.Count)
        {
            _preservedLogEntryId = _logLineAnchors[selected];
        }

        _followTail = selected >= _logLines.Count - 1;
    }

    private void SyncIncantationsFollowTailFromSelection()
    {
        if (_incantationLines.Count == 0)
        {
            return;
        }

        int selected = IncantationsView.SelectedItem ?? 0;
        _preservedIncantationSelectedItem = Math.Max(0, selected);
        if (selected >= 0 && selected < _incantationLineAnchors.Count)
        {
            _preservedIncantationCallId = _incantationLineAnchors[selected];
        }

        _incantationsFollowTail = selected >= _incantationLines.Count - 1;
    }

    private void EnsureLogSelectionVisible()
    {
        try
        {
            LogView.EnsureSelectedItemVisible();
        }
        catch
        {
        }
    }

    /// <summary>
    /// Clips <paramref name="text"/> to <paramref name="width"/> terminal cells, not UTF-16 units:
    /// a CJK glyph or emoji paints two cells, so a code-unit budget overflows the pane and can slice a
    /// surrogate pair into replacement glyphs.
    /// </summary>
    private static string TruncateToWidth(string text, int width)
    {
        if (width < 2 || TerminalCellMetrics.MeasureWidth(text) <= width)
        {
            return text;
        }

        return TerminalCellMetrics.TruncateToCells(text, width - 1) + "…";
    }
}
