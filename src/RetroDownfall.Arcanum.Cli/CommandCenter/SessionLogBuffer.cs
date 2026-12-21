using System.Globalization;
using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core.Primitives;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

internal enum SessionLogEntryKind
{
    Status,
    User,
    Reasoning,
    Assistant,
    Tool,
    Command,
    Error,
    Dashboard,
}

internal sealed class SessionLogEntry
{
    public SessionLogEntry(
        SessionLogEntryKind kind,
        string text,
        bool streaming = false,
        Guid? sourceEntryId = null)
    {
        Id = Guid.NewGuid();
        Kind = kind;
        Text = text ?? string.Empty;
        Streaming = streaming;
        CreatedUtc = DateTimeOffset.UtcNow;
        SourceEntryId = sourceEntryId;
    }

    public Guid Id { get; }

    public SessionLogEntryKind Kind { get; }

    public string Text { get; set; }

    public bool Streaming { get; set; }

    public DateTimeOffset CreatedUtc { get; }

    public Guid? SourceEntryId { get; }
}

/// <summary>
/// Bounded session log for the Command Center main pane.
/// </summary>
internal sealed class SessionLogBuffer
{
    public const int DefaultMaxEntries = 1000;

    public const int DefaultMaxCommandChars = 16_384;

    public const int DefaultMaxToolChars = 4_096;

    public const int DefaultMaxAssistantChars = 200_000;

    public const int DefaultMaxReasoningChars = 64 * 1024;

    public const string TruncationMarker = "\n… [truncated]";

    public const string ReasoningTruncationMarker = "\n… [reasoning truncated]";

    /// <summary>API placeholder that must not linger in the scrollback.</summary>
    public const string GeneratingStatusMessage = "Mage is generating response...";

    private readonly object _gate = new();

    private readonly List<SessionLogEntry> _entries = new();

    /// <summary>
    /// Wrapped display lines per entry, keyed by entry id and invalidated by the exact text instance,
    /// streaming flag and wrap width. A streaming flush therefore re-wraps only the entry whose text
    /// actually changed instead of re-formatting the whole transcript at 20 frames per second.
    /// </summary>

    public SessionLogBuffer(
        int maxEntries = DefaultMaxEntries,
        int maxCommandChars = DefaultMaxCommandChars,
        int maxToolChars = DefaultMaxToolChars,
        int maxAssistantChars = DefaultMaxAssistantChars,
        int maxReasoningChars = DefaultMaxReasoningChars)
    {
        MaxEntries = Math.Max(1, maxEntries);
        MaxCommandChars = Math.Max(64, maxCommandChars);
        MaxToolChars = Math.Max(64, maxToolChars);
        MaxAssistantChars = Math.Max(256, maxAssistantChars);
        MaxReasoningChars = Math.Max(64, maxReasoningChars);
    }

    public int MaxEntries { get; }

    public int MaxCommandChars { get; }

    public int MaxToolChars { get; }

    public int MaxAssistantChars { get; }

    public int MaxReasoningChars { get; }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public static bool IsEphemeralGeneratingStatus(string? message) =>
        string.Equals(message?.Trim(), GeneratingStatusMessage, StringComparison.OrdinalIgnoreCase)
        || string.Equals(message?.Trim(), "generating…", StringComparison.OrdinalIgnoreCase)
        || string.Equals(message?.Trim(), "generating...", StringComparison.OrdinalIgnoreCase);

    public SessionLogEntry Append(SessionLogEntryKind kind, string text, bool streaming = false)
    {
        string clamped = SanitizeAndClamp(kind, text ?? string.Empty);
        SessionLogEntry entry = new(kind, clamped, streaming);

        lock (_gate)
        {
            _entries.Add(entry);
            TrimUnlocked();
        }

        return entry;
    }

    public SessionLogEntry InsertBefore(
        SessionLogEntry before,
        SessionLogEntryKind kind,
        string text,
        bool streaming = false,
        Guid? sourceEntryId = null)
    {
        ArgumentNullException.ThrowIfNull(before);
        SessionLogEntry entry = new(kind, SanitizeAndClamp(kind, text ?? string.Empty), streaming, sourceEntryId);

        lock (_gate)
        {
            int index = _entries.FindIndex(candidate => ReferenceEquals(candidate, before));
            if (index < 0)
            {
                index = _entries.Count;
            }

            _entries.Insert(index, entry);
            TrimUnlocked();
        }

        return entry;
    }

    public void UpdateStreaming(SessionLogEntry entry, string text)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (_gate)
        {
            entry.Text = SanitizeAndClamp(entry.Kind, text ?? string.Empty);
        }
    }

    public void CompleteStreaming(SessionLogEntry entry, string? finalText = null)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (_gate)
        {
            if (finalText is not null)
            {
                entry.Text = SanitizeAndClamp(entry.Kind, finalText);
            }

            entry.Streaming = false;
        }
    }

    /// <summary>Drops stuck "Mage is generating…" status lines from the scrollback.</summary>
    public int RemoveEphemeralGeneratingStatuses()
    {
        lock (_gate)
        {
            int removed = _entries.RemoveAll(static e =>
                e.Kind == SessionLogEntryKind.Status && IsEphemeralGeneratingStatus(e.Text));

            return removed;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    public const string OlderMessagesMarker = "Older messages not loaded";

    public const string NewerMessagesMarker = "Newer messages not loaded";

    public const string EmptySessionMessage = "No messages in this session yet.";

    /// <summary>
    /// Replaces the transcript with loaded history (already chronological).
    /// Optionally prepends an older-messages marker.
    /// </summary>
    public void ReplaceWithHistory(
        IReadOnlyList<(SessionLogEntryKind Kind, string Text)> entries,
        bool showOlderMessagesMarker)
        => ReplaceWithApiHistory(
            entries.Select(static entry => (entry.Kind, entry.Text, (Guid?)null)).ToArray(),
            showOlderMessagesMarker);

    /// <summary>Keeps existing durable anchors and local diagnostics, replacing only this turn's provisional rows.</summary>
    public void ReconcileApiHistory(
        IReadOnlyList<(SessionLogEntryKind Kind, string Text, Guid? SourceEntryId)> entries,
        IReadOnlyList<Guid> provisionalEntryIds,
        bool showOlderMessagesMarker)
    {
        lock (_gate)
        {
            Dictionary<Guid, SessionLogEntry> existing = _entries
                .Where(entry => entry.SourceEntryId.HasValue)
                .ToDictionary(entry => entry.SourceEntryId!.Value);
            HashSet<Guid> provisional = provisionalEntryIds.ToHashSet();
            List<SessionLogEntry> locals = _entries.Where(entry => entry.SourceEntryId is null
                && !provisional.Contains(entry.Id)
                && entry.Text is not OlderMessagesMarker and not NewerMessagesMarker and not EmptySessionMessage).ToList();
            _entries.Clear();
            if (showOlderMessagesMarker)
            {
                _entries.Add(new SessionLogEntry(SessionLogEntryKind.Status, OlderMessagesMarker));
            }

            foreach ((SessionLogEntryKind kind, string text, Guid? id) in entries)
            {
                SessionLogEntry entry = id is { } source && existing.TryGetValue(source, out SessionLogEntry? prior)
                    ? prior
                    : new SessionLogEntry(kind, SanitizeAndClamp(kind, text), sourceEntryId: id);
                entry.Text = SanitizeAndClamp(kind, text);
                _entries.Add(entry);
            }

            _entries.AddRange(locals);
            TrimUnlocked();
        }
    }

    public void ReplaceWithApiHistory(
        IReadOnlyList<(SessionLogEntryKind Kind, string Text, Guid? SourceEntryId)> entries,
        bool showOlderMessagesMarker,
        bool showNewerMessagesMarker = false)
    {
        ArgumentNullException.ThrowIfNull(entries);

        lock (_gate)
        {
            _entries.Clear();

            if (showOlderMessagesMarker)
            {
                _entries.Add(new SessionLogEntry(SessionLogEntryKind.Status, OlderMessagesMarker));
            }

            bool addedHistory = false;
            foreach ((SessionLogEntryKind kind, string text, Guid? sourceEntryId) in entries)
            {
                if (kind == SessionLogEntryKind.Reasoning)
                {
                    continue;
                }

                _entries.Add(new SessionLogEntry(
                    kind, SanitizeAndClamp(kind, text ?? string.Empty), sourceEntryId: sourceEntryId));
                addedHistory = true;
            }

            if (!addedHistory)
            {
                _entries.Add(new SessionLogEntry(SessionLogEntryKind.Status, EmptySessionMessage));
            }

            if (showNewerMessagesMarker)
            {
                _entries.Add(new SessionLogEntry(SessionLogEntryKind.Status, NewerMessagesMarker));
            }

            TrimUnlocked();
        }
    }

    public static SessionLogEntryKind MapEntryRole(string? role)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            return SessionLogEntryKind.Status;
        }

        if (role.Equals("user", StringComparison.OrdinalIgnoreCase))
        {
            return SessionLogEntryKind.User;
        }

        if (role.Equals("assistant", StringComparison.OrdinalIgnoreCase)
            || role.Equals("mage", StringComparison.OrdinalIgnoreCase))
        {
            return SessionLogEntryKind.Assistant;
        }

        if (role.Equals("tool", StringComparison.OrdinalIgnoreCase)
            || role.Equals("function", StringComparison.OrdinalIgnoreCase))
        {
            return SessionLogEntryKind.Tool;
        }

        if (role.Equals("reasoning", StringComparison.OrdinalIgnoreCase))
        {
            return SessionLogEntryKind.Reasoning;
        }

        if (role.Equals("system", StringComparison.OrdinalIgnoreCase)
            || role.Equals("ward", StringComparison.OrdinalIgnoreCase))
        {
            return SessionLogEntryKind.Status;
        }

        return SessionLogEntryKind.Status;
    }

    public static bool IsEphemeralReasoningRole(string? role) =>
        string.Equals(role?.Trim(), "reasoning", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<SessionLogEntry> Snapshot()
    {
        lock (_gate)
        {
            return _entries.ToArray();
        }
    }

    public string RenderPlainText()
    {
        lock (_gate)
        {
            return string.Join(
                Environment.NewLine + Environment.NewLine,
                _entries.Select(static e => FormatEntry(e)));
        }
    }

    private static string FormatEntry(SessionLogEntry entry)
    {
        string prefix = entry.Kind switch
        {
            SessionLogEntryKind.User => "Dungeon Master: ",
            SessionLogEntryKind.Reasoning => "Reasoning (ephemeral): ",
            SessionLogEntryKind.Assistant => entry.Streaming
                ? (string.IsNullOrEmpty(entry.Text) ? "Mage is generating…" : "Mage (streaming): ")
                : "Mage: ",
            SessionLogEntryKind.Tool => "Tool: ",
            SessionLogEntryKind.Command => "",
            SessionLogEntryKind.Error => "Error: ",
            SessionLogEntryKind.Dashboard => "",
            _ => "",
        };

        return prefix + entry.Text;
    }

    /// <summary>
    /// The one place text enters an entry. Control characters and escape sequences are stripped here —
    /// not when a line is formatted — because model and tool text is attacker-influenced and the
    /// transcript hands its lines to the terminal, and because stripping at the boundary leaves the
    /// wrap cache's reference check on <see cref="SessionLogEntry.Text"/> effective: clean text keeps
    /// its string instance. The cap is applied after the strip so a tab expansion cannot overshoot it.
    /// </summary>
    private string SanitizeAndClamp(SessionLogEntryKind kind, string text)
    {
        text = TerminalTextSanitizer.SanitizeBlock(text);

        int max = kind switch
        {
            SessionLogEntryKind.Command => MaxCommandChars,
            SessionLogEntryKind.Tool => MaxToolChars,
            SessionLogEntryKind.Reasoning => MaxReasoningChars,
            SessionLogEntryKind.Assistant => MaxAssistantChars,
            SessionLogEntryKind.User => MaxAssistantChars,
            _ => MaxCommandChars,
        };

        if (text.Length <= max)
        {
            return text;
        }

        string marker = kind == SessionLogEntryKind.Reasoning
            ? ReasoningTruncationMarker
            : TruncationMarker;
        int keep = Math.Max(0, max - marker.Length);

        // A character-count cutoff can land between the halves of a surrogate pair; the shared helper
        // nudges the boundary back so an astral-plane glyph is kept or dropped whole.
        return text[..Utf8Truncation.SafeCharSliceLength(text, keep)] + marker;
    }

    private void TrimUnlocked()
    {
        while (_entries.Count > MaxEntries)
        {
            _entries.RemoveAt(0);
        }
    }
}
