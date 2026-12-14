using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using System.Text.Json;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using System.Text;
using RetroDownfall.Arcanum.Infrastructure.Mcp.Protocol;

namespace RetroDownfall.Arcanum.Api.Intelligence;

internal readonly record struct ToolLoopProgressEntry(
    string ToolName,
    string ArgumentsJson,
    string ResultText,
    TurnFailurePhase? FailurePhase = null,
    TurnEffectState? Effect = null,
    TurnRecoveryAction? NextAction = null,
    NativeEditTransition? Edit = null,
    bool? WorkspaceCheckPassed = null,
    bool ChangedWorkspace = false,
    bool CanRecheckAfterMutation = false);

internal readonly record struct NativeEditTransition(string Digest, string InverseDigest);

/// <summary>
/// Detects repetition in the last eight completed tool rounds. An exact host-owned message witness
/// permits reacquiring evidence lost to context trimming once while its fingerprint is retained;
/// another identical eviction/reacquisition cycle remains no progress. The fixed ring owns only
/// fingerprints/flags; weak message associations retain neither removed payload nor authority.
/// Productive loops still have no total round, duration or model-call ceiling (DESIGN §2.1).
/// </summary>
internal sealed class ToolLoopProgressDetector
{
    /// <summary>
    /// How many completed rounds the current round is compared against. Small and fixed so memory
    /// stays constant; wide enough to catch the two- and three-round oscillations models fall into.
    /// </summary>
    private const int RecentRoundWindow = 8;

    private readonly RoundEvidence?[] _recentRounds = new RoundEvidence?[RecentRoundWindow];

    private readonly ConditionalWeakTable<ChatMessage, RoundEvidence> _messageEvidence = new();

    private readonly TextContent _trimNotice = new("Tool evidence trimmed; reread narrowly.");

    internal TrimmedWorkspaceMutations WorkspaceMutations { get; } = new();

    internal bool TryProjectWorkspaceMutations(List<ChatMessage> messages, int window, int availableTokens, Func<string, int> estimateText) =>
        WorkspaceMutations.TryProject(messages, _trimNotice, window, availableTokens, estimateText);

    private int _nextSlot;

    private int _completedRounds;

    private string? _restoredCheckRequest;

    private int _freshMutationOrdinal;

    private int _evictedExchanges;

    private int _evictedMessages;

    private int _evictedCalls;

    private int _evictedRounds;

    private int _historicalExchanges;

    private readonly Queue<int> _evictedRoundOrdinals = new(RecentRoundWindow);

    internal ToolLoopProgressDetector(ToolEvidenceEviction? previousEviction = null)
    {
        if (previousEviction is null) return;

        // Provider fallback rebuilds context, so the same historical exchange can be removed
        // again. Carry only diagnostic operations; repetition witnesses stay attempt-local.
        _evictedExchanges = previousEviction.Exchanges;

        _evictedMessages = previousEviction.Messages;

        _evictedCalls = previousEviction.Calls;

        _historicalExchanges = previousEviction.HistoricalExchanges;

        _evictedRounds = Increment(previousEviction.OmittedRoundOrdinals, previousEviction.RecentRoundOrdinals.Count);

        foreach (int ordinal in previousEviction.RecentRoundOrdinals.TakeLast(RecentRoundWindow))
        {
            _evictedRoundOrdinals.Enqueue(ordinal);
        }
    }

    internal ToolEvidenceEviction? Eviction => _evictedExchanges == 0 ? null : new(
        _evictedExchanges,
        _evictedMessages,
        _evictedCalls,
        _evictedRoundOrdinals.ToArray(),
        _evictedRounds - _evictedRoundOrdinals.Count,
        _historicalExchanges);

    private static int Increment(int value, int amount = 1) => ContextTokenBreakdown.SaturatingInt((long)value + amount);

    /// <summary>
    /// Hex digest of the round signature that most recently recurred, for trace/diagnostic capture
    /// of the <c>no_progress</c> stop (DESIGN §10.7.3). <see langword="null"/> until one recurs.
    /// </summary>
    public string? RepeatedSignature { get; private set; }

    internal bool ReacquiredEvictedRound { get; private set; }

    internal bool RecentlyObserved(string diagnostic) =>
        _recentRounds.Any(round => round is not null && (round.Diagnostics & DiagnosticFlag(diagnostic)) != 0);

    private byte[]? _protectedKey;

    /// <summary>Preserves equality within this turn without retaining protected text or a stable digest.</summary>
    public ToolLoopProgressEntry CreateEntry(string toolName, string argumentsJson, string resultText, bool protect,
        TurnFailureEvidence? failure = null,
        IReadOnlyList<WorkspaceMutationFact>? mutations = null,
        bool? workspaceCheckPassed = null,
        bool completedObservation = false)
    {
        argumentsJson = CanonicalArguments(argumentsJson);

        if (failure?.Output is { } output && Guid.TryParseExact(output.Handle, "N", out _))
        {
            // The owner mints this opaque locator after collecting the evidence. A new locator
            // for the same result does not make the workspace observation fresh.
            resultText = resultText.Replace(output.Handle, "<retained-output>", StringComparison.Ordinal);
        }

        if (protect)
        {
            _protectedKey ??= RandomNumberGenerator.GetBytes(32);

            argumentsJson = Protect(argumentsJson);

            resultText = Protect(resultText);

            return new(toolName, argumentsJson, resultText, failure?.Phase, failure?.Effect, failure?.NextAction);
        }

        NativeEditTransition? edit = null;

        // The tool pipeline supplies committed facts only from a native workspace owner.
        bool changedWorkspace = failure is null && mutations is { Count: > 0 } && toolName switch
        {
            "edit_file" => mutations is [{ Operation: WorkspaceMutationOperation.Edit, RelativePath: var path }]
                && TryReadEditTransition(path, argumentsJson, out edit),
            "write_file" => mutations is [{ Operation: WorkspaceMutationOperation.Write }],
            ToolRiskClassifier.ApplyPatchToolName => true,
            _ => false,
        };

        bool canRecheckAfterMutation = completedObservation
            && (failure is null || workspaceCheckPassed.HasValue)
            && (mutations is null or { Count: 0 });

        return new(toolName, argumentsJson, resultText, failure?.Phase, failure?.Effect, failure?.NextAction,
            edit, workspaceCheckPassed, changedWorkspace, canRecheckAfterMutation);
    }

    private static bool TryReadEditTransition(string path, string arguments, out NativeEditTransition? transition)
    {
        transition = null;

        ReplaceTextBlockParams? edit;

        try
        {
            edit = JsonSerializer.Deserialize(arguments, McpJsonSerializerContext.Default.ReplaceTextBlockParams);
        }
        catch (JsonException)
        {
            return false;
        }

        if (edit is not { ExactSearchText.Length: > 0, ReplacementText: not null }
            || string.Equals(edit.ExactSearchText, edit.ReplacementText, StringComparison.Ordinal))
            return false;

        if (edit is { ReplacementText.Length: > 0, ReplaceAll: not true })
        {
            transition = new(EditDigest(path, edit.ExactSearchText, edit.ReplacementText),
                EditDigest(path, edit.ReplacementText, edit.ExactSearchText));
        }

        return true;
    }

    private static string EditDigest(string path, string from, string to)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        AppendString(hash, path);
        AppendString(hash, from);
        AppendString(hash, to);

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string CanonicalArguments(string json)
    {
        if (json.Length == 0 || json.Length > ArcanumCanonicalJsonV1.MaxInputUtf8Bytes) return json;

        try
        {
            return Encoding.UTF8.GetString(ArcanumCanonicalJsonV1.Canonicalize(json));
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException)
        {
            return json;
        }
    }

    private string Protect(string content) =>
        Convert.ToHexString(HMACSHA256.HashData(_protectedKey!, Encoding.UTF8.GetBytes(content)));

    public bool ObserveCompletedRound(
        IReadOnlyList<ToolLoopProgressEntry> entries,
        IReadOnlyList<ChatMessage>? exchangeMessages = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        if (entries.Count == 0)
        {
            throw new ArgumentException(
                "A completed tool round must contain at least one entry.",
                nameof(entries));
        }

        byte[] fingerprint = ComputeFingerprint(entries);

        bool repeated = false;
        bool allEvidenceEvicted = true;
        bool reacquisitionUsed = false;
        bool restorationUsed = false;
        RoundEvidence? latestMatch = null;

        foreach (RoundEvidence? previous in _recentRounds)
        {
            if (previous is not null && CryptographicOperations.FixedTimeEquals(previous.Fingerprint, fingerprint))
            {
                repeated = true;
                allEvidenceEvicted &= previous.EvidenceEvicted;
                reacquisitionUsed |= previous.ReacquisitionUsed;
                restorationUsed |= previous.RestorationUsed;

                if (latestMatch is null || previous.Ordinal > latestMatch.Ordinal) latestMatch = previous;
            }
        }

        // A visible equivalent result is still evidence. Repeated loss never renews the allowance,
        // including when several retained observations have this same fingerprint.
        bool reacquiring = repeated && allEvidenceEvicted && !reacquisitionUsed;

        ReacquiredEvictedRound = reacquiring;

        if (reacquiring)
        {
            foreach (RoundEvidence? previous in _recentRounds)
            {
                if (previous is not null && CryptographicOperations.FixedTimeEquals(previous.Fingerprint, fingerprint))
                    previous.ReacquisitionUsed = true;
            }
        }

        _completedRounds = Increment(_completedRounds);

        ToolLoopProgressEntry single = entries.Count == 1 ? entries[0] : default;

        // A successful check against changed source can return exactly the earlier summary.
        // One newly observed native mutation makes the immediately following recheck fresh.
        bool rechecking = _protectedKey is null && single.CanRecheckAfterMutation && latestMatch is not null
            && latestMatch.Ordinal < _freshMutationOrdinal && _freshMutationOrdinal == _completedRounds - 1;

        _freshMutationOrdinal = !repeated && single.ChangedWorkspace ? _completedRounds : 0;

        string? checkRequest = single.WorkspaceCheckPassed.HasValue
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(single.ArgumentsJson)))
            : null;

        bool confirming = checkRequest is not null && checkRequest == _restoredCheckRequest;

        _restoredCheckRequest = latestMatch is not null && !reacquiring && !restorationUsed
            && single.Edit is { } edit && latestMatch.Edit == edit
            ? FindRestoredCheckRequest(latestMatch.Ordinal, edit)
            : null;

        bool restoring = _restoredCheckRequest is not null;

        int diagnostics = 0;

        foreach (ToolLoopProgressEntry entry in entries)
            diagnostics |= DiagnosticFlag(entry.ToolName);

        RoundEvidence current = new(fingerprint, _completedRounds, diagnostics)
        {
            ReacquisitionUsed = reacquisitionUsed || reacquiring,
            RestorationUsed = restorationUsed || restoring,
            Edit = single.Edit,
            CheckRequest = checkRequest,
            CheckPassed = single.WorkspaceCheckPassed,
        };
        _recentRounds[_nextSlot] = current;
        _nextSlot = (_nextSlot + 1) % RecentRoundWindow;

        if (exchangeMessages is not null)
        {
            foreach (ChatMessage message in exchangeMessages)
            {
                if (message.Contents.Any(static content => content is FunctionCallContent or FunctionResultContent))
                    _messageEvidence.AddOrUpdate(message, current);
            }
        }

        bool stopped = repeated && !reacquiring && !restoring && !confirming && !rechecking;

        if (stopped && _protectedKey is null)
            RepeatedSignature = Convert.ToHexString(fingerprint.AsSpan(0, 8));

        return stopped;
    }

    private string? FindRestoredCheckRequest(int earlierEdit, NativeEditTransition edit)
    {
        // An identical committed edit can return to a verified state after an inverse edit
        // changed the result of the same check. Let the caller observe that state again once.
        RoundEvidence? inverse = _recentRounds.OfType<RoundEvidence>()
            .Where(round => round.Ordinal > earlierEdit && round.Edit?.Digest == edit.InverseDigest)
            .MaxBy(round => round.Ordinal);

        if (inverse is null) return null;

        RoundEvidence? latestCheck = _recentRounds.OfType<RoundEvidence>()
            .Where(round => round.Ordinal > inverse.Ordinal && round.CheckRequest is not null)
            .MaxBy(round => round.Ordinal);

        if (latestCheck is not { CheckPassed: false, CheckRequest: { } request }) return null;

        return _recentRounds.Any(round => round is { CheckPassed: true } && round.CheckRequest == request
            && round.Ordinal > earlierEdit && round.Ordinal < inverse.Ordinal)
            ? request
            : null;
    }

    internal ChatMessage? EnsureTrimNotice(List<ChatMessage> messages)
    {
        if (messages.Any(message => message.Contents.Any(content => ReferenceEquals(content, _trimNotice)))) return null;
        ChatMessage? user = messages.LastOrDefault(static message => message.Role == ChatRole.User);
        if (user is null) messages.Add(new ChatMessage(ChatRole.Assistant, [_trimNotice]));
        else user.Contents.Add(_trimNotice);
        return new ChatMessage(ChatRole.User, [_trimNotice]);
    }

    internal void ObserveTrimmedExchanges(IReadOnlyList<ChatMessage> removed)
    {
        foreach (ChatMessage message in removed)
        {
            WorkspaceMutations.ObserveEviction(message);

            _evictedMessages = Increment(_evictedMessages);

            int calls = message.Contents.OfType<FunctionCallContent>().Count()
                + TurnContextGuards.HistoricalToolCallCount(message);

            _evictedCalls = Increment(_evictedCalls, calls);

            if (calls > 0) _evictedExchanges = Increment(_evictedExchanges);

            if (_messageEvidence.TryGetValue(message, out RoundEvidence? evidence))
            {
                if (!evidence.EvidenceEvicted)
                {
                    _evictedRounds = Increment(_evictedRounds);

                    if (_evictedRoundOrdinals.Count == RecentRoundWindow) _evictedRoundOrdinals.Dequeue();

                    _evictedRoundOrdinals.Enqueue(evidence.Ordinal);
                }

                evidence.EvidenceEvicted = true;
            }
            else if (calls > 0)
            {
                _historicalExchanges = Increment(_historicalExchanges);
            }
        }
    }

    private static int DiagnosticFlag(string tool) => tool switch
    {
        "read_file" => 1,
        "list_directory" => 2,
        "search_workspace" => 4,
        ToolRiskClassifier.ReadToolOutputToolName => 8,
        _ => 0,
    };

    private sealed class RoundEvidence(byte[] fingerprint, int ordinal, int diagnostics)
    {
        internal byte[] Fingerprint { get; } = fingerprint;

        internal int Ordinal { get; } = ordinal;

        internal int Diagnostics { get; } = diagnostics;
        internal bool EvidenceEvicted { get; set; }
        internal bool ReacquisitionUsed { get; set; }
        internal bool RestorationUsed { get; init; }
        internal NativeEditTransition? Edit { get; init; }
        internal string? CheckRequest { get; init; }
        internal bool? CheckPassed { get; init; }
    }

    private static byte[] ComputeFingerprint(
        IReadOnlyList<ToolLoopProgressEntry> entries)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(
            HashAlgorithmName.SHA256);

        AppendInt32(hash, entries.Count);

        foreach (ToolLoopProgressEntry entry in entries)
        {
            AppendString(hash, entry.ToolName);

            AppendString(hash, entry.ArgumentsJson);

            AppendString(hash, entry.ResultText);

            AppendInt32(hash, (int?)entry.FailurePhase ?? -1);

            AppendInt32(hash, (int?)entry.Effect ?? -1);

            AppendInt32(hash, (int?)entry.NextAction ?? -1);
        }

        return hash.GetHashAndReset();
    }

    private static void AppendString(
        IncrementalHash hash,
        string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);

        AppendInt32(hash, bytes.Length);

        hash.AppendData(bytes);
    }

    private static void AppendInt32(
        IncrementalHash hash,
        int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];

        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);

        hash.AppendData(bytes);
    }
}
