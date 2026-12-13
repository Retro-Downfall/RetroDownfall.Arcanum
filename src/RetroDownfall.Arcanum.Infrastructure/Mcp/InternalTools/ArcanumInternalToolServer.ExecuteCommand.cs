using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Platform;
using RetroDownfall.Arcanum.Core.Sanctum;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Infrastructure.Familiars;
using RetroDownfall.Arcanum.Infrastructure.Mcp.Protocol;
using RetroDownfall.Arcanum.Infrastructure.ProcessExecution;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Infrastructure.Workspaces;

namespace RetroDownfall.Arcanum.Infrastructure.Mcp;

internal sealed partial class ArcanumInternalToolServer
{
    private bool CanUseExecuteCommand => UseUnrestrictedExecuteCommand || _allowSandboxedExecuteCommand || _allowHostProcessTools;

    private static bool UseUnrestrictedExecuteCommand => HostProcessToolPolicy.AllowsUnrestrictedForegroundExecution
        && GuildToolInvocationAmbient.Current is null;

    private bool UseReadOnlyExecuteCommand => _allowSandboxedExecuteCommand
        && (!_allowHostProcessTools || _guildTaskToolsEnabled || WorkspaceMutationFence.IsInstalled);

    private async Task<McpToolsCallResultWire> ExecuteCommandAsync(
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        if (!CanUseExecuteCommand)
        {
            return ToolError(HostProcessToolPolicy.CommandDeniedMessage, denied: true);
        }

        bool unrestricted = UseUnrestrictedExecuteCommand;

        McpToolsCallResultWire? gate = unrestricted ? null : TryRequireWorkspaceRoot();

        if (gate is not null)
        {
            return gate;
        }

        ExecuteCommandParams? args;

        try
        {
            args = JsonSerializer.Deserialize(arguments, _json.ExecuteCommandParams);
        }
        catch (JsonException ex)
        {
            _logger?.LogError(ex, "execute_command argument deserialization failed.");

            if (ex.Path is string path
                && (path == "$.argumentList" || path.StartsWith("$.argumentList[", StringComparison.Ordinal)))
            {
                return ToolError(
                    "execute_command: 'argumentList' must be an array of strings. Put the executable name or path in 'command' and each argument in a separate array entry.");
            }

            return ToolError("Invalid arguments for execute_command.");
        }

        if (args is null || string.IsNullOrWhiteSpace(args.Command))
        {
            return ToolError("execute_command requires 'command'.");
        }

        string commandFileName = args.Command.Trim();

        IReadOnlyList<string> tokenizedArgs = ResolveCommandArgumentTokens(args.ArgumentList, args.Arguments);

        string root = _workspaceRoot ?? Environment.CurrentDirectory;

        McpToolsCallResultWire? cwdError = ResolveExecuteCommandDirectory(root, args.WorkingDirectory, unrestricted, out string workingDir);

        if (cwdError is not null)
        {
            return cwdError;
        }

        ProcessStartInfo psi = new()
        {
            FileName = commandFileName,

            UseShellExecute = false,

            RedirectStandardOutput = true,

            RedirectStandardError = true,

            CreateNoWindow = true,

            WorkingDirectory = workingDir,
        };

        foreach (string token in tokenizedArgs)
        {
            psi.ArgumentList.Add(token);
        }

        long effectiveToolOutputBytes =
            ArcanumSettingClamps.EffectiveInProcessToolOutputCapBytes(
                _settings.ToolOutputCapBytes,
                _maxJsonRpcLineBytes);

        const long retrievalMetadataReserveBytes = 4096L;

        long totalOutputCapBytes = Math.Max(
            2048L,
            effectiveToolOutputBytes - retrievalMetadataReserveBytes);

        await using AsyncServiceScope resourceScope = _scopeFactory.CreateAsyncScope();

        IOptionsMonitor<ArcanumSettings> optionsMonitor =
            resourceScope.ServiceProvider.GetRequiredService<IOptionsMonitor<ArcanumSettings>>();

        ISanctumGuard? sanctumGuard = null;

        IProcessResourceLimiter? resourceLimiter = null;

        ResourceLimits? resourceLimits = null;

        ChildProcessSandboxRequest? sandboxRequest = null;

        bool readOnlyCommand = !unrestricted && UseReadOnlyExecuteCommand;

        if (!unrestricted)
        {
            sanctumGuard = resourceScope.ServiceProvider.GetRequiredService<ISanctumGuard>();

            resourceLimiter = resourceScope.ServiceProvider.GetRequiredService<IProcessResourceLimiter>();

            resourceLimits = await sanctumGuard
                .GetEffectiveResourceLimitsForWorkspaceAsync(_workspaceRoot, cancellationToken)
                .ConfigureAwait(false);

            if (readOnlyCommand)
            {
                if (!ChildProcessSandboxRoots.TryForReadOnlyExecuteCommand(root, out sandboxRequest))
                {
                    return ToolError("execute_command: the read-only sandbox requires a workspace outside the Arcanum installation directories.", denied: true);
                }

                resourceLimits = resourceLimits with { MaxProcessCount = 1 };
            }
            else
            {
                SanctumChildProcessBoundary? boundary = await sanctumGuard
                    .GetChildProcessBoundaryForWorkspaceAsync(_workspaceRoot, cancellationToken)
                    .ConfigureAwait(false);

                sandboxRequest = ChildProcessSandboxRoots.ForExecuteCommand(
                    root,
                    boundary?.AllowedPaths,
                    optionsMonitor.CurrentValue.Security.AllowUnsandboxedToolChildren,
                    windowsPathBoundaryRequired: boundary?.PathBoundaryRequired == true);
            }
        }

        TimeSpan processTimeout = resourceLimits is { ProcessTimeoutSeconds: > 0 } limits
            ? TimeSpan.FromSeconds(limits.ProcessTimeoutSeconds)
            : Timeout.InfiniteTimeSpan;

        string outputSpillDirectory;

        try
        {
            outputSpillDirectory = _commandOutputArtifacts.SpillDirectory;
        }
        catch (Exception ex)
            when (ex is IOException
                  or UnauthorizedAccessException)
        {
            _logger?.LogError(
                "execute_command: private complete-output storage allocation failed ({ExceptionType}).",
                ex.GetType().Name);

            return ToolError(
                "execute_command: private complete-output storage could not be allocated, so the process was not started.");
        }

        // The ARCANUM_ prefix scrub only covers the derived default names. Every one of these variables
        // can be pointed at a name the operator chose — a provider key at MY_OPENAI_KEY, the Comm Link
        // webhook URL at TEAM_WEBHOOK_URL — and a model-directed child would inherit it untouched, so the
        // configured names travel with the profile rather than being assumed from a prefix.
        IReadOnlyList<string> operatorDeclaredSecrets =
            FamiliarSecretEnvironmentNames.Collect(optionsMonitor.CurrentValue);

        CappedChildProcessRunResult runResult = await CappedChildProcessRunner.RunAsync(
            psi,
            readOnlyCommand ? ChildProcessEnvironmentProfile.ReadOnlyToolExec : ChildProcessEnvironmentProfile.ToolExec,
            totalOutputCapBytes,
            processTimeout,
            resourceLimits,
            resourceLimiter,
            cancellationToken,
            sandboxRequest,
            _logger,
            preStartValidation: readOnlyCommand && sandboxRequest is { } readOnlySandbox
                ? () => ValidateReadOnlyExecuteCommandStart(root, workingDir, readOnlySandbox.ReadOnlyRoots[0])
                : null,
            outputSpillDirectory: outputSpillDirectory,
            operatorDeclaredSecretEnvironmentVariables: operatorDeclaredSecrets)
            .ConfigureAwait(false);

        if (runResult.Outcome != CappedChildProcessOutcome.Completed)
        {
            _commandOutputArtifacts.Discard(
                runResult.Stdout,
                runResult.Stderr);
        }

        switch (runResult.Outcome)
        {
            case CappedChildProcessOutcome.PreStartValidationFailed:

                return ToolError(runResult.PreStartValidationError ?? WorkspaceProcessBoundary.Message);

            case CappedChildProcessOutcome.FilesystemSandboxUnavailable:

            case CappedChildProcessOutcome.FilesystemSandboxDeniedByWindowsSanctum:

                return ToolError(
                    runResult.FilesystemSandboxDenialMessage
                    ?? ChildProcessSandboxMessages.SandboxUnavailable, denied: true);

            case CappedChildProcessOutcome.ResourceLimitApplyFailed:

                _logger?.LogError(
                    "execute_command: failed to apply Sanctum resource limits: {Error}",
                    runResult.ResourceLimitApplyError);

                return ToolError(
                    "execute_command: the invocation was blocked because OS-level resource limits could not be applied.", denied: true);

            case CappedChildProcessOutcome.MemoryMonitorStopped:

                _logger?.LogError(
                    runResult.FaultException,
                    "execute_command: the memory monitor stopped while the command was running; the process tree was killed.");

                return ToolError(
                    ChildProcessMemoryMonitorMessages.Describe("execute_command"));

            case CappedChildProcessOutcome.ResourceLimitExceeded when sanctumGuard is not null && resourceLimits is not null:

                string denialMessage = await ResourceLimitDenialFormatter.RecordAndDescribeAsync(
                    sanctumGuard,
                    _workspaceRoot,
                    "execute_command",
                    resourceLimits,
                    runResult.ExceededResource,
                    cancellationToken).ConfigureAwait(false);

                return ToolError(denialMessage, denied: true);

            case CappedChildProcessOutcome.IoErrorOnStart:

                _logger?.LogError(runResult.FaultException, "execute_command: I/O error starting process.");

                return ToolError("execute_command: failed to start the process.");

            case CappedChildProcessOutcome.AccessDeniedOnStart:

                _logger?.LogError(runResult.FaultException, "execute_command: access denied starting process.");

                return ToolError("execute_command: access denied starting the process.");

            case CappedChildProcessOutcome.CanceledBeforeStart:

                return ToolError("execute_command: canceled before start completed.");

            case CappedChildProcessOutcome.FailedToStart:

                _logger?.LogError(runResult.FaultException, "execute_command: could not start process.");

                return ToolError("execute_command: failed to start the process.");

            case CappedChildProcessOutcome.TimedOut:

                return ToolError("execute_command: canceled by an external process deadline.");

            case CappedChildProcessOutcome.Canceled when cancellationToken.IsCancellationRequested:

                return ToolError("execute_command: canceled.");

            case CappedChildProcessOutcome.Canceled:

                return ToolError("execute_command: canceled.");

            case CappedChildProcessOutcome.IoErrorReadingOutput:

                _logger?.LogError(runResult.FaultException, "execute_command: I/O error reading process output.");

                return ToolError("execute_command: failed to read process output.");

            case CappedChildProcessOutcome.AccessDeniedReadingOutput:

                _logger?.LogError(runResult.FaultException, "execute_command: access denied reading process output.");

                return ToolError("execute_command: access denied reading process output.");

            case CappedChildProcessOutcome.CanceledWhileReadingOutput:

                return ToolError("execute_command: canceled while reading output.");

            case CappedChildProcessOutcome.OutputPreservationFailed:

                _logger?.LogError(
                    "execute_command: complete output preservation failed ({ExceptionType}).",
                    runResult.FaultException?.GetType().Name ?? "unknown");

                Exception? preservationFailure =
                    runResult.FaultException?.GetBaseException();

                return preservationFailure is CommandOutputSpillLimitException spillLimit
                    ? ToolError("execute_command: " + spillLimit.Message)
                    : ToolError(
                        "execute_command: complete output could not be preserved, so the process tree was terminated instead of silently discarding diagnostics.");

            case CappedChildProcessOutcome.Completed:

                break;

            default:

                return ToolError("execute_command: failed to start the process.");
        }

        long perStreamCapBytes = runResult.PerStreamCapBytes;

        CommandOutputArtifactRegistration? completeOutput = null;

        // A pipe the drain gave up on (a descendant still held it after the command exited) has no
        // complete output to retain; the stream that did finish is retained on its own.
        if (runResult.Stdout is { Truncated: true, ReadAbandoned: false }
            || runResult.Stderr is { Truncated: true, ReadAbandoned: false })
        {
            try
            {
                completeOutput = _commandOutputArtifacts.Register(
                    runResult.Stdout,
                    runResult.Stderr);
            }
            catch (Exception ex)
                when (ex is IOException
                      or UnauthorizedAccessException
                      or InvalidOperationException
                      or ObjectDisposedException)
            {
                _commandOutputArtifacts.Discard(
                    runResult.Stdout,
                    runResult.Stderr);

                _logger?.LogError(
                    "execute_command: complete output retention failed ({ExceptionType}).",
                    ex.GetType().Name);

                return ToolError(
                    "execute_command: complete output could not be retained, so the invocation failed without silently discarding diagnostics.");
            }
        }

        StringBuilder text = new();

        text.Append("--- stdout ---").Append('\n');

        text.Append(runResult.Stdout.Text).Append('\n');

        if (runResult.Stdout.ReadAbandoned)
        {
            text.Append(AbandonedStreamNotice("stdout")).Append('\n');
        }
        else if (runResult.Stdout.Truncated)
        {
            text.Append($"[preview ended after {perStreamCapBytes} bytes; complete stdout is available below]").Append('\n');
        }

        text.Append("--- stderr ---").Append('\n');

        text.Append(runResult.Stderr.Text).Append('\n');

        if (runResult.Stderr.ReadAbandoned)
        {
            text.Append(AbandonedStreamNotice("stderr")).Append('\n');
        }
        else if (runResult.Stderr.Truncated)
        {
            text.Append($"[preview ended after {perStreamCapBytes} bytes; complete stderr is available below]").Append('\n');
        }

        text.Append("--- exit code ---\n");

        text.Append(runResult.ExitCode);

        if (!OperatingSystem.IsWindows()
            && runResult.ExitCode is 126 or 127
            && tokenizedArgs.Count == 0
            && commandFileName.Any(char.IsWhiteSpace)
            && (runResult.Stderr.Text.Contains($"{commandFileName}: No such file or directory", StringComparison.Ordinal)
                || runResult.Stderr.Text.Contains($"{commandFileName}: command not found", StringComparison.Ordinal)))
        {
            text.Append(
                "\n\nPut the executable name or path in 'command' and pass each argument separately in 'argumentList'.");
        }

        if (completeOutput is not null)
        {
            text.Append('\n');

            text.Append("--- complete output handle ---").Append('\n');

            text.Append(completeOutput.Value.Handle).Append('\n');

            text.Append("--- complete output streams ---").Append('\n');

            text.Append(string.Join(", ", completeOutput.Value.AvailableStreams)).Append('\n');

            text.Append(
                "Use read_command_output with this handle, a listed stream, offset 0, then each returned nextOffset. The handle expires when this connection closes.");
        }

        return new McpToolsCallResultWire
        {
            Content =
            [
                new McpToolContentTextWire { Text = text.ToString() },
            ],
            IsError = false,
        };
    }

    private McpToolsCallResultWire? ResolveExecuteCommandDirectory(
        string root,
        string? requestedDirectory,
        bool unrestricted,
        out string workingDirectory)
    {
        workingDirectory = root;

        if (string.IsNullOrWhiteSpace(requestedDirectory))
        {
            return null;
        }

        if (unrestricted)
        {
            try
            {
                workingDirectory = Path.GetFullPath(requestedDirectory.Trim(), root);
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
            {
                return ToolError("execute_command: workingDirectory is not a valid path.");
            }
        }
        else
        {
            if (Path.IsPathRooted(requestedDirectory))
            {
                return ToolError("execute_command: workingDirectory must be relative to the workspace root; absolute paths are not allowed.");
            }

            if (!TryResolveSandboxedPath(requestedDirectory.Trim(), out string? resolved, out McpToolsCallResultWire? error))
            {
                return error!;
            }

            workingDirectory = resolved;
        }

        if (Directory.Exists(workingDirectory))
        {
            return null;
        }

        string guidance = _workspaceRoot is not null && Directory.Exists(_workspaceRoot)
            ? " Omit workingDirectory to use the workspace root."
            : string.Empty;

        return ToolError($"execute_command: workingDirectory does not exist or is not a directory: '{requestedDirectory}'.{guidance}");
    }

    private static CappedChildProcessPreStartValidationResult ValidateReadOnlyExecuteCommandStart(
        string requestedRoot,
        string workingDirectory,
        string sandboxRoot)
    {
        bool valid = ChildProcessSandboxRoots.TryResolveReadOnlyToolRoot(requestedRoot, out string? currentRoot)
            && string.Equals(sandboxRoot, currentRoot, StringComparison.Ordinal)
            && ChildProcessSandboxRoots.TryResolveReadOnlyToolRoot(workingDirectory, out string? currentDirectory)
            && WorkspacePathPolicy.IsPathUnderWorkspaceWithSymlinkCheck(sandboxRoot, currentDirectory, out _);

        return new(valid, valid ? null : "execute_command: the workspace changed or failed the read-only sandbox boundary before start.");
    }

    private static string AbandonedStreamNotice(string streamName) =>
        $"[{streamName} not captured: the command exited but a process it left running still held the pipe open, so the output was abandoned]";

    private Task<McpToolsCallResultWire> ExecuteReadCommandOutputAsync(
        JsonElement arguments,
        CancellationToken cancellationToken) =>
        ExecuteReadOutputAsync(arguments, diagnosticsOnly: false, cancellationToken);

    private Task<McpToolsCallResultWire> ExecuteReadToolOutputAsync(
        JsonElement arguments,
        CancellationToken cancellationToken) =>
        ExecuteReadOutputAsync(arguments, diagnosticsOnly: true, cancellationToken);

    private async Task<McpToolsCallResultWire> ExecuteReadOutputAsync(
        JsonElement arguments,
        bool diagnosticsOnly,
        CancellationToken cancellationToken)
    {
        if (!diagnosticsOnly && !CanUseExecuteCommand)
        {
            return ToolError(
                HostProcessToolPolicy.CommandDeniedMessage);
        }

        McpToolsCallResultWire? gate = !diagnosticsOnly && UseUnrestrictedExecuteCommand ? null : TryRequireWorkspaceRoot();

        if (gate is not null)
        {
            return gate;
        }

        string toolName = diagnosticsOnly
            ? ToolRiskClassifier.ReadToolOutputToolName
            : ToolRiskClassifier.ReadCommandOutputToolName;

        ReadCommandOutputParams? args;

        try
        {
            args = JsonSerializer.Deserialize(
                arguments,
                _json.ReadCommandOutputParams);
        }
        catch (JsonException ex)
        {
            _logger?.LogError(
                ex,
                "{ToolName} argument deserialization failed.", toolName);

            return ToolError(
                $"Invalid arguments for {toolName}.");
        }

        if (args is null
            || string.IsNullOrWhiteSpace(args.Handle)
            || !Guid.TryParseExact(
                args.Handle,
                "N",
                out _))
        {
            return ToolError(
                diagnosticsOnly
                    ? "read_tool_output requires the opaque diagnostic 'handle' returned by a native coding tool."
                    : "read_command_output requires the opaque 'handle' returned by execute_command.");
        }

        string streamName = args.Stream?.ToLowerInvariant() ?? string.Empty;
        bool validStream = diagnosticsOnly ? streamName == "diagnostics" : streamName is "stdout" or "stderr";

        if (!validStream)
        {
            return ToolError(
                diagnosticsOnly
                    ? "read_tool_output stream must be 'diagnostics'."
                    : "read_command_output stream must be 'stdout' or 'stderr'.");
        }

        int maximumPageBytes = diagnosticsOnly ? GetMaxToolOutputPageBytes() : GetMaxCommandOutputPageBytes();

        int defaultPageBytes = diagnosticsOnly ? 1024 : 64 * 1024;

        int pageBytes = args.MaxBytes
            ?? Math.Min(
                defaultPageBytes,
                maximumPageBytes);

        if (pageBytes < 4 || pageBytes > maximumPageBytes)
        {
            return ToolError(
                $"{toolName} maxBytes must be between 4 and {maximumPageBytes}; the upper bound preserves the existing JSON-RPC line boundary. Continue with additional pages for any remaining output.");
        }

        try
        {
            CommandOutputArtifactPage page = await _commandOutputArtifacts
                .ReadPageAsync(
                    args.Handle,
                    streamName,
                    args.Offset,
                    pageBytes,
                    cancellationToken,
                    requestingSessionId: diagnosticsOnly ? DiagnosticSessionId : null,
                    canReadDiagnostics: diagnosticsOnly ? CanReadDiagnostics : null)
                .ConfigureAwait(false);

            CommandOutputPageResultWire wire = new()
            {
                Handle = args.Handle,

                Stream = streamName,

                Text = page.Text,

                Offset = page.Offset,

                NextOffset = page.NextOffset,

                TotalBytes = page.TotalBytes,

                Complete = page.NextOffset is null,
            };

            string text = JsonSerializer.Serialize(
                wire,
                _json.CommandOutputPageResultWire);

            return new McpToolsCallResultWire
            {
                Content =
                [
                    new McpToolContentTextWire
                    {
                        Text = text,
                    },
                ],

                IsError = false,
            };
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            return ToolError(
                $"{toolName}: canceled.");
        }
        catch (Exception ex)
            when (ex is InvalidDataException
                  or ArgumentOutOfRangeException
                  or KeyNotFoundException)
        {
            _logger?.LogWarning(
                "{ToolName} could not read the requested page: {ExceptionType}",
                toolName, ex.GetType().Name);

            return ToolError(
                ex switch
                {
                    KeyNotFoundException => diagnosticsOnly
                        ? "read_tool_output: the requested diagnostic handle or stream is unavailable in this Session and connection."
                        : "read_command_output: the requested command-output handle or stream is unavailable. Use an active handle returned by execute_command.",
                    ArgumentOutOfRangeException => $"{toolName}: invalid page range. Use the returned page boundary and a supported byte limit.",
                    _ => $"{toolName}: the requested page could not be decoded. Use a page boundary returned by {toolName}.",
                });
        }
        catch (Exception ex)
            when (ex is IOException
                  or UnauthorizedAccessException
                  or ObjectDisposedException)
        {
            _logger?.LogWarning(
                "{ToolName} artifact access failed: {ExceptionType}",
                toolName, ex.GetType().Name);

            return ToolError(
                $"{toolName}: the private artifact could not be read.");
        }
    }

    // The diagnostic page must fit the normal model-facing result allocation after JSON escaping.
    private int GetMaxToolOutputPageBytes() => GetMaxCommandOutputPageBytes(IntelligenceSettings.DefaultToolOutputCapBytes);

    private int GetMaxCommandOutputPageBytes(long modelOutputBoundary = long.MaxValue)
    {
        const int envelopeReserveBytes = 4096;

        const int worstCaseNestedJsonExpansion = 8;

        int payloadBoundary = Math.Max(
            32,
            _maxJsonRpcLineBytes - envelopeReserveBytes);

        long inProcessOutputBoundary =
            Math.Min(
                modelOutputBoundary,
                ArcanumSettingClamps.EffectiveInProcessToolOutputCapBytes(
                    _settings.ToolOutputCapBytes,
                    _maxJsonRpcLineBytes));

        int nestedJsonBoundary = (int)Math.Max(
            32L,
            inProcessOutputBoundary - 1024L);

        return Math.Max(
            4,
            Math.Min(
                payloadBoundary,
                nestedJsonBoundary)
            / worstCaseNestedJsonExpansion);
    }

    private static IReadOnlyList<string> ResolveCommandArgumentTokens(string[]? argumentList, string? argumentsString)
    {
        if (argumentList is { Length: > 0 })
        {
            List<string> direct = new(argumentList.Length);

            foreach (string token in argumentList)
            {
                if (token is null)
                {
                    continue;
                }

                direct.Add(token);
            }

            return direct;
        }

        if (string.IsNullOrEmpty(argumentsString))
        {
            return Array.Empty<string>();
        }

        return TokenizeArgumentsString(argumentsString);
    }

    private static IReadOnlyList<string> TokenizeArgumentsString(string line)
    {
        List<string> tokens = [];

        StringBuilder current = new();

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
                    tokens.Add(current.ToString());

                    current.Clear();
                }

                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }
}
