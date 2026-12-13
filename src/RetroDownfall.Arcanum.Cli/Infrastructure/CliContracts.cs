using System.Net.Http;

using System.Text;

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using RetroDownfall.Arcanum.Infrastructure.Hosting;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Api.Configuration;
using RetroDownfall.Arcanum.Cli.Services;
using RetroDownfall.Arcanum.Cli.Services.Setup;
using RetroDownfall.Arcanum.Core.Backup;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Configuration.Presets;
using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.DataLifecycle;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Memory;
using RetroDownfall.Arcanum.Core.Storage;

namespace RetroDownfall.Arcanum.Cli.Infrastructure;

public enum CliExitCode
{
    Success = 0,

    GenericError = 1,

    ConfigurationError = 2,

    NetworkError = 3,

    Cancelled = 130,
}

public readonly record struct CliInvocationOptions(
    bool Json,
    bool Plain,
    bool Yes,
    bool NoContext = false,
    bool Print = false,
    bool Verbose = false);

public interface ICliInvocationContext
{
    CliInvocationOptions Options { get; }
}

public interface IConsoleDispatcher
{
    void WritePayload(string value);

    void WriteDiagnostic(string value);

    /// <summary>
    /// Additional operator-facing detail that is suppressed unless <c>-v</c>/<c>--verbose</c> is
    /// present. It shares the diagnostic stream, so it never contaminates a structured payload, and
    /// it is subject to the same redaction rules as every other diagnostic.
    /// </summary>
    void WriteVerbose(string value);

    void WriteJson<T>(T value, JsonTypeInfo<T> typeInfo);

    void WriteJson(JsonElement value);

    void BeginJsonStream();
}

public interface IConfirmationPrompt
{
    Task<bool> PromptForConfirmationAsync(
        string question,
        CancellationToken cancellationToken);
}

public sealed record CliTextPayload(
    string Output,
    int ExitCode);

public sealed record CliErrorPayload(
    string Error,
    int ExitCode);

public sealed record SessionShowPayload(
    Guid Id,
    Guid? CampaignId,
    string? Title,
    string Status,
    int EntryCount,
    int AttachmentCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Summary,
    long TotalTokensUsed,
    decimal TotalCostUsd,
    Guid? ForkedFromSessionId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    SessionRecoveryCheckpoint? RecoveryCheckpoint = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    TurnFailureEvidence[]? InterruptedToolEffects = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Guid? NextInterruptedToolEffectAfter = null);

public sealed record CliFailure(
    CliExitCode ExitCode,
    string SafeMessage);

/// <summary>
/// What <c>arcanum data repair-installation-identity</c> found or did.
/// </summary>
/// <param name="Outcome">
/// <c>absent</c> when the profile carries no such item, <c>damaged</c> for a dry run that found one it
/// would put right, <c>removed</c> when it was removed, <c>restored</c> when it was replaced by the
/// identity a closed anchor names, and <c>reseeded</c> when it was replaced by the identity the
/// Grimoire's authority row carries.
/// </param>
/// <param name="DryRun">Whether the run was a preview.</param>
/// <param name="Removed">Whether the item was removed.</param>
/// <param name="Restored">Whether the item was replaced by the identity a closed anchor names.</param>
/// <param name="Reseeded">
/// Whether the item was replaced by the identity the Grimoire's authority row carries.
/// </param>
/// <param name="Action">
/// How the item is, or was, put right: <c>reseed</c> when the Grimoire holds its authority row,
/// otherwise <c>remove</c> when no anchor names an installation and <c>restore</c> when a closed anchor
/// does, and <c>none</c> when there was nothing to put right.
/// </param>
/// <param name="CredentialService">The credential service the item is stored under.</param>
/// <param name="CredentialAccount">
/// The account the item is stored under: a fixed prefix and this profile root's namespace digest. The
/// stored value is never reported.
/// </param>
public sealed record InstallationIdentityRepairPayload(
    string Outcome,
    bool DryRun,
    bool Removed,
    bool Restored,
    bool Reseeded,
    string Action,
    string CredentialService,
    string CredentialAccount);

/// <summary>
/// One Covenant entry as <c>arcanum memory covenant list</c> and <c>show</c> render it.
/// </summary>
/// <remarks>
/// A CLI projection of <see cref="CovenantHeadDto"/> rather than the DTO itself, because the two
/// answer to different contracts: the wire shape is frozen by the API and this one is frozen by the
/// <c>--json</c> promise. Authored content is absent by default for the same reason it is absent from
/// the wire list — a listing is a listing of what exists (§10.16).
/// </remarks>
public sealed record CovenantEntryPayload(
    Guid EntryId,
    Guid VersionId,
    CovenantScope Scope,
    Guid? CampaignId,
    string Key,
    CovenantLane Lane,
    long Revision,
    CovenantLifecycle Lifecycle,
    CovenantOrigin Origin,
    long ByteCost,
    CovenantEffectiveShadowState Shadow,
    CovenantEffectiveMaterialization Materialization,
    DateTimeOffset UpdatedAtUtc,
    string? RenderedHash = null);

/// <summary>One page of Covenant entries, with the cursor a follow-up call would send.</summary>
public sealed record CovenantListPayload(
    CovenantEntryPayload[] Entries,
    string? NextCursor,
    bool Truncated,
    CovenantSearchHealthDto Search,
    CovenantPageTruncation? TruncationReason = null);

/// <summary>
/// One scoped key with both lanes, and its history when <c>--history</c> was asked for.
/// </summary>
public sealed record CovenantShowPayload(
    CovenantScope Scope,
    Guid? CampaignId,
    string Key,
    CovenantEntryPayload? Confirmed,
    CovenantEntryPayload? Proposed,
    long KeyEpoch,
    CovenantVersionDto[] History,
    CovenantCurationStateDto? ConfirmedCuration = null,
    CovenantCurationStateDto? ProposedCuration = null);

/// <summary>
/// The server-authoritative plan a mutation is confirmed against.
/// </summary>
/// <remarks>
/// Every number here comes from the preflight response, never from the CLI's own arithmetic. A client
/// that computed its own byte cost or affected-Campaign count would be asking the operator to confirm
/// a second opinion about an effect only the server can evaluate.
/// </remarks>
public sealed record CovenantMutationPlanPayload(
    CovenantScope Scope,
    Guid? CampaignId,
    string Key,
    CovenantLane Lane,
    CovenantOperation Operation,
    Guid MutationId,
    string? RenderedHash,
    long? ByteCost,
    long CurrentRevision,
    CovenantEffectDecision LocalDecision,
    long AffectedCampaignCount,
    bool ExamplesTruncated,
    bool AppliesToFutureCampaigns,
    DateTimeOffset ExpiresAtUtc,
    bool? ReleasesErasureFingerprint = false);

/// <summary>The durable outcome of one committed Covenant mutation.</summary>
public sealed record CovenantMutationResultPayload(
    Guid MutationId,
    CovenantMutationOutcome Outcome,
    CovenantOperation Operation,
    CovenantScope Scope,
    Guid? CampaignId,
    string Key,
    CovenantLane Lane,
    long? Revision,
    bool Replayed,
    bool? ReleasedErasureFingerprint = false);

/// <summary>What <c>arcanum memory covenant doctor</c> found, and what it would do about it.</summary>
public sealed record CovenantDoctorPayload(
    bool Enabled,
    bool Available,
    CovenantSearchHealthDto Search,
    CovenantScopeCountDto[] Counts,
    string? DegradationCode,
    string[] AvailableRepairs);

/// <summary>One Campaign's physical-root status and the exact verb that resolves it.</summary>
public sealed record CampaignPathStatusPayload(
    CampaignPathIdentityStatusItemDto[] Campaigns,
    string? NextCursor,
    bool Truncated);

/// <summary>The server-opened plan a path operation is confirmed against.</summary>
public sealed record CampaignPathPlanPayload(
    Guid OperationId,
    Guid CampaignId,
    CampaignPathIdentityOperation Operation,
    string? NormalizedDisplayPath,
    string? CurrentIdentityDigest,
    string? ProspectiveIdentityDigest,
    bool MarkerConflict,
    long ActiveTurnBlockerCount,
    bool OldMarkerCleanupRequired,
    DateTimeOffset ExpiresAtUtc);

/// <summary>The durable outcome of one committed path operation.</summary>
public sealed record CampaignPathResultPayload(
    Guid CampaignId,
    CampaignPathIdentityOperation Operation,
    CampaignPathIdentityState State,
    long PathRevision,
    long DrainedTurnCount,
    bool Replayed);

/// <summary>Every Session's immutable Campaign binding, or the fact that it has none yet.</summary>
public sealed record SessionBindingStatusPayload(
    SessionCampaignBindingStatusItemDto[] Sessions,
    string? NextCursor,
    bool Truncated);

/// <summary>The one immutable binding choice a legacy Session is allowed.</summary>
public sealed record SessionBindingResultPayload(
    Guid SessionId,
    RetroDownfall.Arcanum.Core.Tower.SessionCampaignBindingKind Kind,
    Guid? CampaignId,
    bool Replayed);

public sealed record FileDownloadPayload(
    string Id,
    string Path,
    long Bytes);

public sealed record BatchArtifactPayload(
    string BatchId,
    string Kind,
    string FileId,
    string Path,
    long Bytes);

public sealed record HealthWatchSnapshot(
    DateTimeOffset Timestamp,
    RetroDownfall.Arcanum.Api.Models.HealthStatus Status,
    RetroDownfall.Arcanum.Api.Models.HealthComponentDto[] Components);

public sealed record ConfigurationPresetListItemPayload(
    string Id,
    int Version,
    string DisplayName,
    string Purpose,
    string EffectiveState,
    bool IsActive);

public sealed record ConfigurationPresetListPayload(
    ConfigurationPresetListItemPayload[] Presets,
    ConfigurationPresetCompletionSummary? CompletionSummary);

public sealed record ConfigurationPresetShowPayload(
    ConfigurationPresetDefinition Preset,
    string EffectiveState,
    bool IsActive,
    ConfigurationPresetGlossaryEntry[] Glossary);

/// <summary>
/// One Arcanum-owned credential identity. Carries presence/status and fixed recovery guidance only —
/// never the credential value, and never a value-derived hint (§8.1, issue #47).
/// </summary>
public sealed record CredentialInventoryEntryPayload(
    string Id,
    string Kind,
    string DisplayName,
    string Storage,
    string Status,
    string Source,
    string? EnvironmentVariable,
    string Recovery);

public sealed record CredentialInventoryPayload(
    CredentialInventoryEntryPayload[] Credentials);

internal sealed class CliInvocationContext : ICliInvocationContext
{
    private static readonly AsyncLocal<InvocationState?> AmbientState = new();

    public CliInvocationOptions Options =>
        AmbientState.Value?.Options ?? default;

    internal static CliInvocationOptions Current =>
        AmbientState.Value?.Options ?? default;

    internal static bool StructuredPayloadWritten =>
        AmbientState.Value?.StructuredPayloadWritten ?? false;

    internal static bool JsonStreamStarted =>
        AmbientState.Value?.JsonStreamStarted ?? false;

    internal static IDisposable Push(CliInvocationOptions options)
    {
        InvocationState? previous = AmbientState.Value;

        AmbientState.Value = new InvocationState(options);

        return new RestoreScope(previous);
    }

    internal static void MarkStructuredPayloadWritten()
    {
        if (AmbientState.Value is { } state)
        {
            state.StructuredPayloadWritten = true;
        }
    }

    internal static void AttachJsonOutput(DeferredJsonTextWriter output)
    {
        if (AmbientState.Value is { } state)
        {
            state.JsonOutput = output;
        }
    }

    internal static void BeginJsonStream()
    {
        if (AmbientState.Value is { } state)
        {
            state.StructuredPayloadWritten = true;

            state.JsonStreamStarted = true;

            state.JsonOutput?.BeginStreaming();
        }
    }

    private sealed class InvocationState(CliInvocationOptions options)
    {
        public CliInvocationOptions Options { get; } = options;

        public bool StructuredPayloadWritten { get; set; }

        public bool JsonStreamStarted { get; set; }

        public DeferredJsonTextWriter? JsonOutput { get; set; }
    }

    private sealed class RestoreScope(InvocationState? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            AmbientState.Value = previous;
        }
    }
}

internal sealed class ConsoleDispatcher : IConsoleDispatcher
{
    private readonly TextWriter? _standardOutput;

    private readonly TextWriter? _standardError;

    private readonly CliInvocationOptions? _fixedOptions;

    private readonly ICliInvocationContext? _invocationContext;

    public ConsoleDispatcher(ICliInvocationContext invocationContext)
    {
        _invocationContext = invocationContext;
    }

    internal ConsoleDispatcher(
        TextWriter standardOutput,
        TextWriter standardError,
        CliInvocationOptions options)
    {
        _standardOutput = standardOutput;

        _standardError = standardError;

        _fixedOptions = options;
    }

    public void WritePayload(string value) =>
        WriteLine(StandardOutput, value);

    public void WriteDiagnostic(string value) =>
        WriteLine(StandardError, value);

    public void WriteVerbose(string value)
    {
        if (!Options.Verbose)
        {
            return;
        }

        WriteLine(StandardError, value);
    }

    /// <summary>
    /// Serializes through explicit source-generated metadata only. Serialization runs to completion
    /// in memory before a single line is written, so a failure can never emit a partial document; a
    /// failure degrades to the fixed <see cref="CliErrorPayload"/> envelope rather than falling back
    /// to reflection-based serialization, which would not survive Native AOT (issue #49).
    /// </summary>
    public void WriteJson<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        string json;

        try
        {
            json = JsonSerializer.Serialize(value, typeInfo);
        }
        catch (Exception exception) when (
            exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            WriteSerializationFailure();

            return;
        }

        WriteLine(StandardOutput, json);

        CliInvocationContext.MarkStructuredPayloadWritten();
    }

    public void WriteJson(JsonElement value)
    {
        string json;

        try
        {
            json = JsonSerializer.Serialize(value, CliJsonContext.Default.JsonElement);
        }
        catch (Exception exception) when (
            exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            WriteSerializationFailure();

            return;
        }

        WriteLine(StandardOutput, json);

        CliInvocationContext.MarkStructuredPayloadWritten();
    }

    private void WriteSerializationFailure()
    {
        WriteLine(
            StandardOutput,
            JsonSerializer.Serialize(
                new CliErrorPayload(
                    "The command result could not be serialized.",
                    (int)CliExitCode.GenericError),
                CliJsonContext.Default.CliErrorPayload));

        WriteLine(StandardError, "The command result could not be serialized.");

        CliInvocationContext.MarkStructuredPayloadWritten();
    }

    public void BeginJsonStream()
    {
        CliInvocationContext.BeginJsonStream();
    }

    private CliInvocationOptions Options =>
        _fixedOptions ?? _invocationContext?.Options ?? default;

    private TextWriter StandardOutput =>
        _standardOutput ?? Console.Out;

    private TextWriter StandardError =>
        _standardError ?? Console.Error;

    private void WriteLine(TextWriter writer, string value)
    {
        writer.WriteLine(Options.Plain ? StripAnsi(value) : value);
    }

    internal static string StripAnsi(string value)
    {
        int escapeIndex = value.IndexOf('\u001b');

        if (escapeIndex < 0)
        {
            return value;
        }

        char[] buffer = new char[value.Length];

        int written = 0;

        for (int index = 0; index < value.Length;)
        {
            if (value[index] != '\u001b')
            {
                buffer[written++] = value[index++];

                continue;
            }

            index++;

            if (index >= value.Length)
            {
                break;
            }

            if (value[index] == '[')
            {
                index++;

                while (index < value.Length)
                {
                    char current = value[index++];

                    if (current is >= '@' and <= '~')
                    {
                        break;
                    }
                }

                continue;
            }

            if (value[index] is ']' or 'P' or 'X' or '^' or '_')
            {
                index++;

                while (index < value.Length)
                {
                    if (value[index] is '\a' or '\u009c')
                    {
                        index++;

                        break;
                    }

                    if (value[index] == '\u001b'
                        && index + 1 < value.Length
                        && value[index + 1] == '\\')
                    {
                        index += 2;

                        break;
                    }

                    index++;
                }

                continue;
            }

            index++;
        }

        return new string(buffer, 0, written);
    }
}

internal sealed class DeferredJsonTextWriter(TextWriter destination) : TextWriter
{
    private readonly StringWriter _buffer = new();

    private readonly object _gate = new();

    private bool _streaming;

    public override Encoding Encoding => destination.Encoding;

    public bool IsStreaming
    {
        get
        {
            lock (_gate)
            {
                return _streaming;
            }
        }
    }

    public string BufferedOutput
    {
        get
        {
            lock (_gate)
            {
                return _buffer.ToString();
            }
        }
    }

    public void BeginStreaming()
    {
        lock (_gate)
        {
            if (_streaming)
            {
                return;
            }

            destination.Write(_buffer.ToString());

            destination.Flush();

            _streaming = true;
        }
    }

    public override void Write(char value)
    {
        lock (_gate)
        {
            ActiveWriter.Write(value);

            FlushDestinationWhenStreaming();
        }
    }

    public override void Write(string? value)
    {
        lock (_gate)
        {
            ActiveWriter.Write(value);

            FlushDestinationWhenStreaming();
        }
    }

    public override void WriteLine(string? value)
    {
        lock (_gate)
        {
            ActiveWriter.WriteLine(value);

            FlushDestinationWhenStreaming();
        }
    }

    public override void Flush()
    {
        lock (_gate)
        {
            ActiveWriter.Flush();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _buffer.Dispose();
        }

        base.Dispose(disposing);
    }

    private TextWriter ActiveWriter => _streaming ? destination : _buffer;

    private void FlushDestinationWhenStreaming()
    {
        if (_streaming)
        {
            destination.Flush();
        }
    }
}

internal sealed class ConfirmationPrompt : IConfirmationPrompt
{
    private readonly IConsoleDispatcher _dispatcher;

    private readonly ICliInvocationContext? _invocationContext;

    private readonly CliInvocationOptions? _fixedOptions;

    private readonly TextReader _input;

    private readonly Func<bool> _isOutputRedirected;

    private readonly Func<bool> _isInputRedirected;

    public ConfirmationPrompt(
        IConsoleDispatcher dispatcher,
        ICliInvocationContext invocationContext)
        : this(
            dispatcher,
            invocationContext,
            fixedOptions: null,
            Console.In,
            static () => Console.IsOutputRedirected,
            static () => Console.IsInputRedirected)
    {
    }

    internal ConfirmationPrompt(
        IConsoleDispatcher dispatcher,
        CliInvocationOptions options,
        TextReader input,
        Func<bool> isOutputRedirected,
        Func<bool> isInputRedirected)
        : this(
            dispatcher,
            invocationContext: null,
            options,
            input,
            isOutputRedirected,
            isInputRedirected)
    {
    }

    private ConfirmationPrompt(
        IConsoleDispatcher dispatcher,
        ICliInvocationContext? invocationContext,
        CliInvocationOptions? fixedOptions,
        TextReader input,
        Func<bool> isOutputRedirected,
        Func<bool> isInputRedirected)
    {
        _dispatcher = dispatcher;

        _invocationContext = invocationContext;

        _fixedOptions = fixedOptions;

        _input = input;

        _isOutputRedirected = isOutputRedirected;

        _isInputRedirected = isInputRedirected;
    }

    public async Task<bool> PromptForConfirmationAsync(
        string question,
        CancellationToken cancellationToken)
    {
        CliInvocationOptions options =
            _fixedOptions ?? _invocationContext?.Options ?? default;

        if (options.Yes)
        {
            return true;
        }

        // Both halves of the console have to be a terminal, not just the half that shows the question.
        // A redirected stdin is usually already exhausted by the command that consumed it — `covenant
        // set` reads the whole pipe as authored content — so the read below returns null immediately
        // and the caller reports a cancellation the operator never made. Refusing here turns that
        // silent success into the typed refusal that names --yes.
        //
        // The structured-output modes join it because they are non-interactive by declaration rather
        // than by plumbing: an operator who asked for a JSON document or for --print asked for output
        // a program consumes, and nothing redirects the handles when a CI wrapper allocates a pty. A
        // prompt written for that caller waits forever. CliEnvironment.IsInteractive and
        // SensitiveValueInput already read both flags; this was the one console path that did not.
        if (_isOutputRedirected() || _isInputRedirected() || options.Json || options.Print)
        {
            throw new NonInteractiveConfirmationException();
        }

        _dispatcher.WriteDiagnostic($"{question} [y/N]");

        string? response = await _input
            .ReadLineAsync(cancellationToken)
            .ConfigureAwait(false);

        return string.Equals(
            response?.Trim(),
            "y",
            StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                response?.Trim(),
                "yes",
                StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class NonInteractiveConfirmationException()
    : InvalidOperationException(
        "Confirmation requires an interactive console. Re-run with --yes to approve.");

internal static class CliFailureMapper
{
    public static CliFailure Map(Exception exception) =>
        // A startup failure that names what to do is unwrapped first, because the host wraps whatever
        // a hosted service throws and the switch below would otherwise fall to its default arm and
        // print "An unexpected CLI error occurred." on exactly the failures that came with remedies.
        UnwrapGrimoireUnavailable(exception) is { } unavailable
            ? new CliFailure(CliExitCode.ConfigurationError, unavailable)
            : exception switch
        {
            // HttpIOException derives from IOException but is a transport fault, so it has to be
            // matched here, before the local-file arm below can claim it.
            HttpRequestException or HttpIOException => new CliFailure(
                CliExitCode.NetworkError,
                "A network operation failed."),
            NonInteractiveConfirmationException => new CliFailure(
                CliExitCode.ConfigurationError,
                "Confirmation is required. Re-run interactively or pass --yes."),
            BackupPassphraseInputException passphrase => new CliFailure(
                CliExitCode.ConfigurationError,
                passphrase.Message),
            InvalidTestCredentialIsolationException isolation => new CliFailure(
                CliExitCode.ConfigurationError,
                isolation.Message),
            ConfigurationValidationException validation => new CliFailure(
                CliExitCode.ConfigurationError,
                DescribeConfigurationValidationFailure(validation)),
            OperationCanceledException => new CliFailure(
                CliExitCode.Cancelled,
                "The operation was cancelled."),
            // A refusal to replace a saved context this build cannot use carries its own operator-facing
            // explanation (the file, its format version and what to do), written for exactly this line.
            CliContextFileUnusableException unusable => new CliFailure(
                CliExitCode.GenericError,
                unusable.Message),
            // The exception message of a file fault is a path the operator did not ask us to echo, so
            // the line names the class of failure only; `-v` adds the exception type.
            _ when IsLocalFileFault(exception) => new CliFailure(
                CliExitCode.GenericError,
                "Local file access failed. Check the path and its permissions."),
            _ => new CliFailure(
                CliExitCode.GenericError,
                "An unexpected CLI error occurred."),
        };

    /// <summary>
    /// Whether the file system itself raised <paramref name="exception"/>: a permission refusal, a
    /// missing file, directory or drive, a path that is too long, or an <see cref="IOException"/> the
    /// runtime raised directly (a sharing violation, a full disk). An <see cref="IOException"/> that
    /// wraps another failure is not one: Kestrel reports a port that cannot be bound as an
    /// <see cref="IOException"/> around the socket error, and `arcanum serve` has no catch of its own, so
    /// the file-permission hint would point the operator at the wrong thing.
    /// </summary>
    private static bool IsLocalFileFault(Exception exception) =>
        exception is UnauthorizedAccessException
            or FileNotFoundException
            or DirectoryNotFoundException
            or DriveNotFoundException
            or PathTooLongException
        || (exception is IOException
            && exception.GetType() == typeof(IOException)
            && exception.InnerException is null);

    /// <summary>
    /// The operator-facing message of a Grimoire startup refusal anywhere in the exception chain.
    /// </summary>
    /// <remarks>
    /// Walked rather than matched on the outermost type, because the generic host wraps what a hosted
    /// service throws and the wrapper carries none of the recovery steps. Both refusals this finds
    /// state what the operator has to do; before this they reached only the rolling log, which has no
    /// console sink unless enterprise telemetry is enabled.
    /// </remarks>
    private static string? UnwrapGrimoireUnavailable(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is GrimoireDatabaseUnavailableException)
            {
                return current.Message;
            }

            if (current is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                {
                    if (UnwrapGrimoireUnavailable(inner) is { } found)
                    {
                        return found;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Renders the startup validation failure the operator has to act on. Without this the only copy
    /// of the per-pointer detail is the rolling JSON log file, which has no console sink unless
    /// enterprise telemetry is enabled.
    /// </summary>
    internal static string DescribeConfigurationValidationFailure(
        ConfigurationValidationException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        StringBuilder builder = new(exception.Message);

        if (exception.Error.Details is { Count: > 0 } details)
        {
            foreach (ConfigurationValidationError detail in details)
            {
                builder.Append(Environment.NewLine)
                    .Append("  - ")
                    .Append(detail.Pointer)
                    .Append(": ")
                    .Append(detail.Detail);
            }
        }

        builder.Append(Environment.NewLine)
            .Append("Run 'arcanum config validate' to re-check, or 'arcanum config edit' to repair arcanum.json.");

        return builder.ToString();
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false)]
[JsonSerializable(typeof(CliTextPayload))]
[JsonSerializable(typeof(CliErrorPayload))]
[JsonSerializable(typeof(CliContextStatusPayload))]
[JsonSerializable(typeof(CliContextMutationResult))]
[JsonSerializable(typeof(SessionShowPayload))]
[JsonSerializable(typeof(FileDownloadPayload))]
[JsonSerializable(typeof(BatchArtifactPayload))]

[JsonSerializable(typeof(BackupPlan))]

[JsonSerializable(typeof(BackupCreateResult))]

[JsonSerializable(typeof(BackupInspectResult))]

[JsonSerializable(typeof(BackupVerifyResult))]

[JsonSerializable(typeof(BackupListItem[]))]

[JsonSerializable(typeof(BackupRestorePlan))]

[JsonSerializable(typeof(BackupRestoreResult))]

[JsonSerializable(typeof(BackupMigrateResult))]

[JsonSerializable(typeof(HealthWatchSnapshot))]

[JsonSerializable(typeof(ConfigurationPresetListPayload))]

[JsonSerializable(typeof(ConfigurationPresetShowPayload))]

[JsonSerializable(typeof(ConfigurationPresetPlan))]

[JsonSerializable(typeof(ConfigurationPresetApplyResult))]

[JsonSerializable(typeof(ConfigurationPresetResetResult))]

[JsonSerializable(typeof(CredentialInventoryEntryPayload))]

[JsonSerializable(typeof(CredentialInventoryPayload))]

[JsonSerializable(typeof(SetupPlanPayload))]

[JsonSerializable(typeof(SetupResultPayload))]

[JsonSerializable(typeof(InstallationResetPlan))]

[JsonSerializable(typeof(InstallationResetResult))]

[JsonSerializable(typeof(InstallationIdentityRepairPayload))]

[JsonSerializable(typeof(FullInstallationResetExternalRemediationAttestation))]

[JsonSerializable(typeof(FullInstallationResetRequest))]

[JsonSerializable(typeof(CovenantCurationStateDto))]

[JsonSerializable(typeof(CovenantEntryPayload))]

[JsonSerializable(typeof(CovenantListPayload))]

[JsonSerializable(typeof(CovenantShowPayload))]

[JsonSerializable(typeof(CovenantMutationPlanPayload))]

[JsonSerializable(typeof(CovenantMutationResultPayload))]

[JsonSerializable(typeof(CovenantDoctorPayload))]

[JsonSerializable(typeof(CampaignPathStatusPayload))]

[JsonSerializable(typeof(CampaignPathPlanPayload))]

[JsonSerializable(typeof(CampaignPathResultPayload))]

[JsonSerializable(typeof(SessionBindingStatusPayload))]

[JsonSerializable(typeof(SessionBindingResultPayload))]

[JsonSerializable(typeof(RetroDownfall.Arcanum.Cli.Commands.Guild.GuildTaskContentView))]
[JsonSerializable(typeof(RetroDownfall.Arcanum.Cli.Commands.Guild.GuildWatchRecord))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class CliJsonContext : JsonSerializerContext;
