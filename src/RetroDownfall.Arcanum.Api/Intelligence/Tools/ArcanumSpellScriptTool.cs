using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Environment;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Platform;
using RetroDownfall.Arcanum.Core.Sanctum;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Infrastructure.ProcessExecution;
using RetroDownfall.Arcanum.Infrastructure.Mcp;

namespace RetroDownfall.Arcanum.Api.Intelligence.Tools;

[ExcludeFromCodeCoverage] // Reason: executes external spell scripts via AIFunction; covered via ArcanumSpellScriptToolMultiRootTests and spell integration paths.
public sealed class ArcanumSpellScriptTool : AIFunction
{
    public const string ToolName =
        ArcanumBuiltInToolNames.RunSpellScript;

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Test-only fault injection for the realpath resolution below. On every platform this repo has
    /// measured, any symlink construction that makes the real <see cref="File.ResolveLinkTarget"/> or
    /// <see cref="Directory.ResolveLinkTarget"/> call throw (a genuine cycle, or a chain past the
    /// platform's own hop limit) already makes <see cref="FindScriptMatches"/>'s earlier
    /// <c>File.Exists</c> gate fail first, so the failure this exists to test cannot be reached through
    /// an ordinary filesystem shape. Bind an action that throws to exercise the fail-closed catch below
    /// deterministically; leave unset (the default) for the real resolution to run.
    /// </summary>
    internal static Action<string>? ResolveLinkTargetFaultForTests { get; set; }

    private static readonly JsonDocument SchemaDocument = JsonDocument.Parse(
        """

        {
          "type": "object",
          "properties": {
            "script_name": { "type": "string", "description": "File name only of a script under the active spell or resonant dependency scripts/ folder (e.g. analyze.py)." },
            "arguments": { "type": "string", "description": "Optional extra arguments for the script, space-separated. Double quote characters group a token that contains spaces and are not passed to the script; there is no escape for a literal double quote." }
          },
          "required": ["script_name"],
          "additionalProperties": false
        }

        """);

    private readonly IReadOnlyList<string> _scriptsRootsFull;

    /// <summary>
    /// The normalized full <c>scripts/</c> roots this tool will resolve against (the active spell plus
    /// any Arcane Resonance dependencies). Exposed so the Sanctum preflight can validate every candidate
    /// root, not just the active spell's.
    /// </summary>
    internal IReadOnlyList<string> ScriptRoots => _scriptsRootsFull;

    private readonly long _toolOutputCapBytes;

    /// <summary>
    /// The bound <c>Arcanum:Edition</c> value, so the invocation gate resolves the same edition the
    /// advertisement gate did. Resolving from a hardcoded default here made an operator who set
    /// <c>Development</c> in configuration (rather than via <c>ARCANUM_EDITION</c>) see this tool
    /// advertised and then denied on every call.
    /// </summary>
    private readonly ArcanumEdition _configuredEdition;

    private readonly ILogger? _logger;

    /// <summary>
    /// Null when this tool is constructed without Sanctum/DI context (e.g. direct unit-test
    /// construction). In that case OS-level resource-limit enforcement is skipped for this tool
    /// instance rather than applying an unconfigured default (see <see cref="RetroDownfall.Arcanum.Infrastructure.ProcessExecution.CappedChildProcessRunner"/>).
    /// </summary>
    private readonly ISanctumGuard? _sanctumGuard;

    private readonly IProcessResourceLimiter? _resourceLimiter;

    private readonly string? _campaignWorkspaceRoot;

    /// <summary>
    /// The root of the Campaign whose Sanctum governs the turn this tool belongs to, once the turn is bound. Set by the provider after it
    /// has resolved the governing Campaign, and only ever for lookups of that Campaign's limits and boundary: the workspace root above is
    /// still the directory the script is sandboxed to.
    /// </summary>
    private string? _governingCampaignRoot;

    private readonly bool _allowUnsandboxedToolChildren;

    /// <summary>
    /// The variable names the operator declared as holding Arcanum's own secrets — the list
    /// <see cref="RetroDownfall.Arcanum.Infrastructure.Familiars.FamiliarSecretEnvironmentNames.Collect"/>
    /// builds from configuration. Threaded in rather than resolved here because this tool is
    /// constructed per turn and holds no <c>IOptions</c>.
    /// </summary>
    /// <remarks>
    /// The <c>ARCANUM_</c> prefix scrub the SpellScript profile already applies covers only the
    /// derived default names. A provider credential the operator legitimately pointed at
    /// <c>MY_OPENAI_KEY</c> carries no prefix, so without this list every spell script — including
    /// one authored from untrusted content — reads it straight out of its own environment.
    /// </remarks>
    private readonly IReadOnlyList<string>? _operatorDeclaredSecretEnvironmentVariables;

    public ArcanumSpellScriptTool(
        IReadOnlyList<string> scriptsDirectoryPaths,
        long toolOutputCapBytes = 1L * 1024L * 1024L,
        ILogger? logger = null,
        ISanctumGuard? sanctumGuard = null,
        IProcessResourceLimiter? resourceLimiter = null,
        string? campaignWorkspaceRoot = null,
        bool allowUnsandboxedToolChildren = false,
        ArcanumEdition configuredEdition = ArcanumEdition.Local,
        IReadOnlyList<string>? operatorDeclaredSecretEnvironmentVariables = null)
    {
        _toolOutputCapBytes = toolOutputCapBytes < 2048L ? 2048L : toolOutputCapBytes;

        _logger = logger;

        _sanctumGuard = sanctumGuard;

        _resourceLimiter = resourceLimiter;

        _campaignWorkspaceRoot = campaignWorkspaceRoot;

        _allowUnsandboxedToolChildren = allowUnsandboxedToolChildren;

        _configuredEdition = configuredEdition;

        _operatorDeclaredSecretEnvironmentVariables = operatorDeclaredSecretEnvironmentVariables;

        var roots = new List<string>(scriptsDirectoryPaths.Count);

        foreach (string path in scriptsDirectoryPaths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            try
            {
                string full = Path.GetFullPath(path);

                if (full.Length > 0)
                {
                    roots.Add(full);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
            {
            }
        }

        _scriptsRootsFull = roots;
    }

    public ArcanumSpellScriptTool(
        string scriptsDirectoryPath,
        long toolOutputCapBytes = 1L * 1024L * 1024L,
        ILogger? logger = null,
        ISanctumGuard? sanctumGuard = null,
        IProcessResourceLimiter? resourceLimiter = null,
        string? campaignWorkspaceRoot = null,
        bool allowUnsandboxedToolChildren = false,
        ArcanumEdition configuredEdition = ArcanumEdition.Local,
        IReadOnlyList<string>? operatorDeclaredSecretEnvironmentVariables = null)
        : this(
            [scriptsDirectoryPath],
            toolOutputCapBytes,
            logger,
            sanctumGuard,
            resourceLimiter,
            campaignWorkspaceRoot,
            allowUnsandboxedToolChildren,
            configuredEdition,
            operatorDeclaredSecretEnvironmentVariables)
    {
    }

    /// <summary>
    /// The directory the Sanctum's per-workspace lookups (limits, child-process boundary, breach record) are keyed on: the governing
    /// Campaign's root once the turn is bound, otherwise the working directory the tool was built with.
    /// </summary>
    private string? SanctumLookupRoot => _governingCampaignRoot ?? _campaignWorkspaceRoot;

    /// <summary>
    /// Tells this tool which Campaign governs the turn it belongs to, by that Campaign's registered root. A turn is governed by the Campaign
    /// it is bound to (its Session, an explicit identifier, or the registered root containing its working directory), and a Session-bound
    /// turn has no working directory for the Sanctum to find that Campaign from. The limits, boundary and breach record for a script then
    /// come from the governing Campaign instead of being looked up by a directory that may name none, or another one.
    /// </summary>
    internal void BindGoverningCampaignRoot(string? campaignRoot) =>
        _governingCampaignRoot = string.IsNullOrWhiteSpace(campaignRoot) ? null : campaignRoot;

    public override string Name => ToolName;

    public override string Description =>
        $"Runs a script file only from the active spell and its resonant dependency scripts/ directories (no path traversal). "
        + $"Stdout and stderr are captured; execution uses UseShellExecute=false. "
        + $"Execution continues until the script exits or caller cancellation terminates the full process tree.";

    public override JsonElement JsonSchema => SchemaDocument.RootElement;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        if (GuildToolInvocationContext.TryRefuseNative(Name, cancellationToken, out ValueTask<object?> refusal))
        {
            return await refusal.ConfigureAwait(false);
        }

        bool unrestricted = HostProcessToolPolicy.AllowsUnrestrictedForegroundExecution;

        if (!unrestricted && !HostProcessToolPolicy.AreAllowed(ArcanumEnvironment.ResolveEdition(_configuredEdition)))
        {
            return HostProcessToolPolicy.DeniedMessage;
        }

        if (_scriptsRootsFull.Count == 0)
        {
            return "run_script: scripts directory path could not be resolved.";
        }

        if (!TryGetStringArgument(arguments, "script_name", out string? scriptName) || string.IsNullOrWhiteSpace(scriptName))
        {
            return "run_script: 'script_name' is required and must be a non-empty string.";
        }

        scriptName = scriptName.Trim();

        if (!string.Equals(Path.GetFileName(scriptName), scriptName, StringComparison.Ordinal))
        {
            return "run_script: 'script_name' must be a bare file name (no directories or path separators).";
        }

        List<(string Root, string Candidate)> matches = FindScriptMatches(scriptName);

        if (matches.Count == 0)
        {
            return $"run_script: script not found: '{scriptName}'.";
        }

        if (matches.Count > 1)
        {
            string rootsList = string.Join(", ", matches.Select(static m => m.Root));

            _logger?.LogWarning(
                "run_script ambiguous script {Script} across roots {Roots}",
                scriptName,
                rootsList);

            return $"run_script: ambiguous script '{scriptName}'; it exists in multiple resonant spells ({rootsList}). Rename the script to a unique file name.";
        }

        (string scriptsRootFull, string candidate) = matches[0];

        if (!WorkspacePathPolicy.IsPathUnderWorkspaceWithSymlinkCheck(scriptsRootFull, candidate, out _))
        {
            return "run_script: resolved path leaves the spell scripts directory; request rejected.";
        }

        // W3.5: allow-list the documented interpreter-wrapped script types. Without this, an
        // unknown extension (e.g. a shipped .exe or extensionless binary in an imported spell's
        // scripts/ dir) fell through to being launched directly as a process image.
        string scriptExtension = Path.GetExtension(candidate);

        if (!IsAllowedScriptExtension(scriptExtension))
        {
            return $"run_script: unsupported script type '{scriptExtension}'. Allowed extensions: .py, .js, .sh, .ps1.";
        }

        _ = TryGetStringArgument(arguments, "arguments", out string? extraArgs);

        ProcessStartInfo psi = BuildProcessStartInfo(scriptsRootFull, candidate, extraArgs);

        try
        {
            ResolveLinkTargetFaultForTests?.Invoke(candidate);

            string? resolvedScript = File.ResolveLinkTarget(candidate, returnFinalTarget: true)?.FullName;

            if (!string.IsNullOrEmpty(resolvedScript))
            {
                candidate = Path.GetFullPath(resolvedScript);

                // The interpreter is derived from the file that will actually run, so a link whose own
                // name is allowed but whose target is not must be refused here, not rebuilt below.
                string resolvedExtension = Path.GetExtension(candidate);

                if (!IsAllowedScriptExtension(resolvedExtension))
                {
                    return $"run_script: unsupported script type '{resolvedExtension}'. Allowed extensions: .py, .js, .sh, .ps1.";
                }

                // Rebuild so argv carries the realpath Seatbelt/Landlock will match.
                psi = BuildProcessStartInfo(
                    Path.GetDirectoryName(candidate) is string parent
                        ? parent
                        : scriptsRootFull,
                    candidate,
                    extraArgs);

                // Keep working directory on the resolved scripts root when possible.
                string? resolvedRoot = Directory.ResolveLinkTarget(scriptsRootFull, returnFinalTarget: true)?.FullName
                                       ?? scriptsRootFull;

                psi.WorkingDirectory = Path.GetFullPath(resolvedRoot);
            }
        }
        // Matches the exception set WorkspacePathPolicy.TryResolveFinalSymlinkTarget already treats as a
        // fail-closed resolution failure one call earlier (a genuine ELOOP cycle, a permission failure,
        // or a malformed resolved target). Silently continuing here used to launch the child on the
        // pre-resolution candidate with no realpath rewrite and no record that resolution failed at all;
        // refusing instead matches how every other resolution failure on this path is already handled.
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or ArgumentException or PathTooLongException or NotSupportedException)
        {
            _logger?.LogWarning(
                ex,
                "run_script: could not resolve the real path for {ScriptName}.",
                scriptName);

            return "run_script: could not resolve the script's real path; request rejected.";
        }
        // BuildProcessStartInfo throws for an extension with no interpreter. The allow-list checks above
        // make that unreachable; if one ever slips past them the call is refused, never faulted.
        catch (InvalidOperationException ex)
        {
            _logger?.LogWarning(
                ex,
                "run_script: no interpreter for {ScriptName}.",
                scriptName);

            return "run_script: unsupported script type; request rejected.";
        }

        if (!File.Exists(candidate))
        {
            return $"run_script: script not found: '{scriptName}'.";
        }

        if (!WorkspacePathPolicy.RevalidatePathBeforeIo(scriptsRootFull, candidate))
        {
            return "run_script: resolved path leaves the spell scripts directory; request rejected.";
        }

        ResourceLimits? resourceLimits = unrestricted || _sanctumGuard is null
            ? null
            : await _sanctumGuard
                .GetEffectiveResourceLimitsForWorkspaceAsync(SanctumLookupRoot, cancellationToken)
                .ConfigureAwait(false);

        SanctumChildProcessBoundary? boundary = unrestricted || _sanctumGuard is null
            ? null
            : await _sanctumGuard
                .GetChildProcessBoundaryForWorkspaceAsync(SanctumLookupRoot, cancellationToken)
                .ConfigureAwait(false);

        ChildProcessSandboxRequest? sandboxRequest = unrestricted
            ? null
            : ChildProcessSandboxRoots.ForSpellScript(
                _scriptsRootsFull,
                _campaignWorkspaceRoot,
                boundary?.AllowedPaths,
                _allowUnsandboxedToolChildren,
                windowsPathBoundaryRequired: boundary?.PathBoundaryRequired == true);

        // No Sanctum context (resourceLimits null) leaves resource-limit enforcement skipped for
        // this invocation rather than applying an unconfigured default, so the wall-clock ceiling is
        // skipped the same way; 0 is the documented "unlimited" spelling everywhere else in
        // ResourceLimits.
        TimeSpan processTimeout = resourceLimits is { ProcessTimeoutSeconds: > 0 } limits
            ? TimeSpan.FromSeconds(limits.ProcessTimeoutSeconds)
            : Timeout.InfiniteTimeSpan;

        CappedChildProcessRunResult runResult = await CappedChildProcessRunner.RunAsync(
            psi,
            ChildProcessEnvironmentProfile.SpellScript,
            _toolOutputCapBytes,
            processTimeout,
            resourceLimits,
            unrestricted ? null : _resourceLimiter,
            cancellationToken,
            sandboxRequest,
            _logger,
            operatorDeclaredSecretEnvironmentVariables: _operatorDeclaredSecretEnvironmentVariables)
            .ConfigureAwait(false);

        switch (runResult.Outcome)
        {
            case CappedChildProcessOutcome.PreStartValidationFailed:

                return runResult.PreStartValidationError ?? WorkspaceProcessBoundary.Message;

            case CappedChildProcessOutcome.FilesystemSandboxUnavailable:

            case CappedChildProcessOutcome.FilesystemSandboxDeniedByWindowsSanctum:

                return runResult.FilesystemSandboxDenialMessage
                       ?? ChildProcessSandboxMessages.SandboxUnavailable;

            case CappedChildProcessOutcome.ResourceLimitApplyFailed:

                _logger?.LogError(
                    "run_script: failed to apply Sanctum resource limits: {Error}",
                    runResult.ResourceLimitApplyError);

                return "run_script: the invocation was blocked because OS-level resource limits could not be applied.";

            case CappedChildProcessOutcome.MemoryMonitorStopped:

                _logger?.LogError(
                    runResult.FaultException,
                    "run_script: the memory monitor stopped while the script was running; the process tree was killed.");

                return ChildProcessMemoryMonitorMessages.Describe("run_script");

            case CappedChildProcessOutcome.ResourceLimitExceeded when _sanctumGuard is not null:

                return await ResourceLimitDenialFormatter.RecordAndDescribeAsync(
                    _sanctumGuard,
                    SanctumLookupRoot,
                    ToolName,
                    resourceLimits ?? new ResourceLimits(),
                    runResult.ExceededResource,
                    cancellationToken).ConfigureAwait(false);

            case CappedChildProcessOutcome.ResourceLimitExceeded:

                return "run_script: execution blocked after exceeding an OS-enforced resource limit.";

            case CappedChildProcessOutcome.IoErrorOnStart:

            case CappedChildProcessOutcome.AccessDeniedOnStart:

            case CappedChildProcessOutcome.FailedToStart:

                return "run_script: failed to start the script process.";

            case CappedChildProcessOutcome.CanceledBeforeStart:

                return "run_script: canceled before start completed.";

            case CappedChildProcessOutcome.TimedOut:

                return "run_script: canceled by an external process deadline.";

            case CappedChildProcessOutcome.Canceled:

                return "run_script: canceled.";

            case CappedChildProcessOutcome.IoErrorReadingOutput:

            case CappedChildProcessOutcome.AccessDeniedReadingOutput:

                return "run_script: failed to read process output.";

            case CappedChildProcessOutcome.CanceledWhileReadingOutput:

                return "run_script: canceled while reading output.";

            case CappedChildProcessOutcome.Completed:

                break;

            default:

                return "run_script: failed to start the script process.";
        }

        long perStreamCap = runResult.PerStreamCapBytes;

        var text = new StringBuilder();

        text.Append("--- stdout ---").Append('\n');

        text.Append(runResult.Stdout.Text).Append('\n');

        if (runResult.Stdout.Truncated)
        {
            text.Append($"[truncated: exceeded {perStreamCap} bytes]").Append('\n');
        }

        text.Append("--- stderr ---").Append('\n');

        text.Append(runResult.Stderr.Text).Append('\n');

        if (runResult.Stderr.Truncated)
        {
            text.Append($"[truncated: exceeded {perStreamCap} bytes]").Append('\n');
        }

        text.Append("--- exit code ---\n");

        text.Append(runResult.ExitCode);

        return text.ToString();
    }

    private List<(string Root, string Candidate)> FindScriptMatches(string scriptName)
    {
        var matches = new List<(string Root, string Candidate)>();

        foreach (string scriptsRootFull in _scriptsRootsFull)
        {
            string candidate;

            try
            {
                candidate = Path.GetFullPath(Path.Combine(scriptsRootFull, scriptName));
            }
            catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
            {
                continue;
            }

            if (!IsPathUnderRoot(scriptsRootFull, candidate))
            {
                continue;
            }

            if (!File.Exists(candidate))
            {
                continue;
            }

            if (!WorkspacePathPolicy.IsPathUnderWorkspaceWithSymlinkCheck(scriptsRootFull, candidate, out _))
            {
                continue;
            }

            matches.Add((scriptsRootFull, candidate));
        }

        return matches;
    }

    private static ProcessStartInfo BuildProcessStartInfo(string scriptsRootFull, string scriptFullPath, string? argumentsLine)
    {
        string ext = Path.GetExtension(scriptFullPath);

        ProcessStartInfo psi = new()
        {
            UseShellExecute = false,

            RedirectStandardOutput = true,

            RedirectStandardError = true,

            CreateNoWindow = true,

            StandardOutputEncoding = Utf8NoBom,

            StandardErrorEncoding = Utf8NoBom,

            WorkingDirectory = scriptsRootFull,
        };

        if (string.Equals(ext, ".py", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = OperatingSystem.IsWindows() ? "python" : "/usr/bin/env";

            if (!OperatingSystem.IsWindows())
            {
                psi.ArgumentList.Add("python3");
            }

            psi.ArgumentList.Add(scriptFullPath);

            AppendTokenizedArguments(psi.ArgumentList, argumentsLine);
        }
        else if (string.Equals(ext, ".js", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = OperatingSystem.IsWindows() ? "node" : "/usr/bin/env";

            if (!OperatingSystem.IsWindows())
            {
                psi.ArgumentList.Add("node");
            }

            psi.ArgumentList.Add(scriptFullPath);

            AppendTokenizedArguments(psi.ArgumentList, argumentsLine);
        }
        else if (string.Equals(ext, ".sh", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = OperatingSystem.IsWindows() ? "bash" : "/bin/bash";

            psi.ArgumentList.Add(scriptFullPath);

            AppendTokenizedArguments(psi.ArgumentList, argumentsLine);
        }
        else if (string.Equals(ext, ".ps1", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = "pwsh";

            psi.ArgumentList.Add("-File");

            psi.ArgumentList.Add(scriptFullPath);

            AppendTokenizedArguments(psi.ArgumentList, argumentsLine);
        }
        else
        {
            // W3.5: defense-in-depth — callers allow-list the extension first, so an unknown type
            // must never reach here and be launched directly as a process image.
            throw new InvalidOperationException(
                $"run_script: unsupported script extension '{ext}'.");
        }

        return psi;
    }

    private static readonly HashSet<string> AllowedScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".py",
        ".js",
        ".sh",
        ".ps1",
    };

    private static bool IsAllowedScriptExtension(string extension) =>
        AllowedScriptExtensions.Contains(extension);

    private static void AppendTokenizedArguments(ICollection<string> argumentList, string? argumentsLine)
    {
        if (string.IsNullOrWhiteSpace(argumentsLine))
        {
            return;
        }

        foreach (string token in TokenizeArguments(argumentsLine))
        {
            argumentList.Add(token);
        }
    }

    private static IEnumerable<string> TokenizeArguments(string line)
    {
        var current = new StringBuilder();

        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];

            if (c == '"')
            {
                inQuotes = !inQuotes;

                continue;
            }

            if (!inQuotes && char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();

                    current.Clear();
                }

                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    private static bool TryGetStringArgument(AIFunctionArguments arguments, string key, out string? value)
    {
        value = null;

        foreach (KeyValuePair<string, object?> pair in arguments)
        {
            if (!string.Equals(pair.Key, key, StringComparison.Ordinal))
            {
                continue;
            }

            value = CoerceToString(pair.Value);

            return true;
        }

        return false;
    }

    private static string? CoerceToString(object? raw)
    {
        switch (raw)
        {
            case null:
                return null;

            case string s:
                return s;

            case JsonElement je when je.ValueKind == JsonValueKind.String:
                return je.GetString();

            case JsonElement je when je.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                return je.ToString();

            default:
                return raw.ToString();
        }
    }

    private static bool IsPathUnderRoot(string rootFullPath, string candidateFullPath)
    {
        char sep = Path.DirectorySeparatorChar;

        string normalizedRoot = rootFullPath.TrimEnd(sep);

        string prefix = normalizedRoot + sep;

        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return candidateFullPath.Equals(normalizedRoot, cmp) || candidateFullPath.StartsWith(prefix, cmp);
    }
}
