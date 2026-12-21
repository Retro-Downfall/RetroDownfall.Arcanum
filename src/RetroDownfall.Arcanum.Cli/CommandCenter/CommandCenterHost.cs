using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Cli.Infrastructure;
using RetroDownfall.Arcanum.Cli.Services;
using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Primitives;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

/// <summary>
/// Owns Command Center lifecycle: auto-serve, size gate, input dispatch, chat, exit codes.
/// </summary>
internal sealed class CommandCenterHost(
    IArcanumServeLauncher serveLauncher,
    ArcanumApiClient apiClient,
    ICliEnvironment cliEnvironment,
    IConsoleDispatcher consoleDispatcher,
    IOptionsMonitor<ArcanumSettings> settingsMonitor,
    ShellCommandDispatcher dispatcher,
    CommandCenterChatRunner chatRunner,
    ICliLineTerminal terminal,
    SessionWorkspaceService sessionWorkspace,
    CommandCenterHumanPromptCoordinator humanPromptCoordinator,

    CommandCenterAttachmentDriftMonitor attachmentDriftMonitor,

    TimeProvider timeProvider,

    ILogger<CommandCenterHost> logger) : ICommandCenterHost
{
    private readonly TimeProvider _clock = timeProvider;

    private readonly CommandCenterWorkControl _control = new(apiClient, settingsMonitor, timeProvider, logger);

    public const int MinCols = 80;

    public const int MinRows = 12;

    public const string NoCommandCenterEnvVar = "ARCANUM_NO_COMMAND_CENTER";

    /// <summary>
    /// Diagnostic for the viewport size gate. The recovery it names must be a spelling the CLI still
    /// parses, so it never points the operator at a removed command.
    /// </summary>
    internal static string DescribeTerminalTooSmall(int detectedCols, int detectedRows) =>
        "Terminal too small for Command Center. "
        + $"Detected {detectedCols}x{detectedRows}; "
        + $"need at least {MinCols}x{MinRows}. "
        + "Resize the terminal, or run a direct command (e.g. `arcanum run`).";

    /// <summary>Diagnostic for a Command Center that could not start at all.</summary>
    internal const string StartFailureMessage =
        "Command Center failed to start. Try `arcanum run` or another direct command.";

    /// <summary>
    /// Diagnostic for a Command Center that started and then failed while it was running, kept apart from
    /// <see cref="StartFailureMessage"/> so a session that was working is not reported as one that never opened.
    /// </summary>
    internal const string RuntimeFailureMessage =
        "Command Center stopped unexpectedly. Try `arcanum run` or another direct command.";

    public static bool IsCommandCenterDisabled()
    {
        string? value = Environment.GetEnvironmentVariable(NoCommandCenterEnvVar);
        return string.Equals(value, "1", StringComparison.Ordinal)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    public Task<int> RunAsync(CancellationToken cancellationToken) =>
        RunAsync(startupSessionId: null, cancellationToken);

    public async Task<int> RunAsync(Guid? startupSessionId, CancellationToken cancellationToken)
    {
        bool started = false;

        SessionLogBuffer log = new();
        CommandCenterState state = new(log)
        {
            MonochromeTheme = !cliEnvironment.ColorEnabled,
            WorkingDirectory = Environment.CurrentDirectory,
            Model = settingsMonitor.CurrentValue.DefaultModel,
        };

        // One token for the whole run. The caller's token (SIGTERM or SIGHUP through the launch, or an
        // `open` command) feeds it, and so does Ctrl+C while start-up is still running.
        using CancellationTokenSource runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken hostToken = runCancellation.Token;

        try
        {
            hostToken.ThrowIfCancellationRequested();

            if (!cliEnvironment.IsInteractive || !terminal.SupportsCursorMovement)
            {
                consoleDispatcher.WriteDiagnostic(
                    "Command Center needs an interactive terminal with ANSI cursor movement. Try `arcanum run` for direct output.");

                return 1;
            }

            // Warp can briefly report only the height of the command block at launch.
            for (int i = 0; i < 10 && (terminal.Width < MinCols || terminal.Height < MinRows); i++)
            {
                await Task.Delay(30, hostToken).ConfigureAwait(false);
            }

            if (terminal.Width < MinCols || terminal.Height < MinRows)
            {
                consoleDispatcher.WriteDiagnostic(DescribeTerminalTooSmall(terminal.Width, terminal.Height));

                return 1;
            }

            int? startupExitCode = await StartUpAsync(state, startupSessionId, runCancellation).ConfigureAwait(false);
            if (startupExitCode is { } earlyExitCode)
            {
                return earlyExitCode;
            }

            started = true;

            CommandCenterInlineChat chat = new(
                terminal, chatRunner, dispatcher, settingsMonitor, state, sessionWorkspace,
                _control, humanPromptCoordinator, apiClient, attachmentDriftMonitor);

            void OnInterrupt(object? sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;

                chat.Interrupt();
            }

            Console.CancelKeyPress += OnInterrupt;

            try
            {
                return await chat.RunAsync(hostToken).ConfigureAwait(false);
            }
            finally
            {
                Console.CancelKeyPress -= OnInterrupt;
            }
        }
        catch (OperationCanceledException) when (hostToken.IsCancellationRequested)
        {
            // Ctrl+C during startup (auto-serve readiness, MCP refresh, session restore) is a
            // cancellation, not a host failure: the CLI contract fixes it at 130 for every verb.
            logger.LogDebug("Command Center was cancelled.");
            return (int)CliExitCode.Cancelled;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Command Center host failed.");

            consoleDispatcher.WriteDiagnostic(started ? RuntimeFailureMessage : StartFailureMessage);

            return 1;
        }
        finally
        {
            await runCancellation.CancelAsync().ConfigureAwait(false);

            await attachmentDriftMonitor.DisposeAsync().ConfigureAwait(false);

            await StopHostIfWeStartedItAsync(state).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Everything that happens before the terminal UI opens: the auto-serve launch, the MCP refresh and
    /// the session restore. Returns an exit code when start-up ends the run (the server cannot be used),
    /// and <see langword="null"/> when the UI should open.
    /// </summary>
    /// <remarks>
    /// Until the terminal UI owns the console, Ctrl+C is a signal rather than a key, so it cancels the
    /// run and start-up unwinds to exit 130 with the usual cleanup. The handler is removed before the UI
    /// opens: from then on Ctrl+C is the UI's own cancel-turn key.
    /// </remarks>
    private async Task<int?> StartUpAsync(
        CommandCenterState state,
        Guid? startupSessionId,
        CancellationTokenSource runCancellation)
    {
        CancellationToken cancellationToken = runCancellation.Token;

        CommandCenterStartUpInterrupt interrupt = new(() => runCancellation.Cancel());

        // Cancel stays false for a later interrupt, so the default action ends a process whose start-up
        // never looks at its token.
        void OnInterrupt(object? sender, ConsoleCancelEventArgs e) => e.Cancel = interrupt.Absorb();

        Console.CancelKeyPress += OnInterrupt;

        try
        {
            ServeLaunchResult launch = await serveLauncher
                .EnsureRunningAsync(cancellationToken)
                .ConfigureAwait(false);
            state.ServeLaunch = launch;
            state.HealthSummary = launch.Guidance;

            if (!ServeOwnershipPolicy.CanProceed(launch))
            {
                consoleDispatcher.WriteDiagnostic(
                    launch.Guidance
                        ?? "Arcanum could not start or authenticate its local server.");

                return (int)ServeOwnershipPolicy.FailureExitCode(launch);
            }

            await dispatcher.RefreshMcpAsync(state, cancellationToken).ConfigureAwait(false);
            if (startupSessionId is { } sessionId)
            {
                _ = await sessionWorkspace
                    .ResumeSessionAsync(state, sessionId, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await sessionWorkspace
                    .RestoreStartupSessionAsync(state, cancellationToken)
                    .ConfigureAwait(false);
            }

            return null;
        }
        finally
        {
            Console.CancelKeyPress -= OnInterrupt;
        }
    }

    /// <summary>
    /// Stops the Arcanum host on exit, but only when this Command Center started it. A host that was
    /// already running belongs to whoever started it; they can stop it with <c>arcanum serve quit</c>
    /// or Ctrl+C in its own terminal. Runs on every exit path, including the terminal-too-small gate,
    /// so a host launched for a session that never opened is not left orphaned. Never throws: failing
    /// to stop the host must not change the CLI exit code.
    /// </summary>
    private async Task StopHostIfWeStartedItAsync(CommandCenterState state)
    {
        if (!ServeOwnershipPolicy.OwnsHost(state.ServeLaunch))
        {
            return;
        }

        // Normal UI exit has already cancelled the run token. Give owned-host cleanup its own
        // short budget, including authentication, response headers and the response body.
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5), _clock);

        try
        {
            Result<bool> quit = await apiClient
                .QuitServerAsync(deadline.Token)
                .ConfigureAwait(false);

            if (quit.IsFailure)
            {
                logger.LogWarning(
                    "Could not stop the auto-launched Arcanum host: {ErrorCode}.",
                    quit.Error.Code);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            logger.LogWarning(
                "Could not confirm the auto-launched Arcanum host stopped within 5 seconds; continuing Command Center exit.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "Could not stop the auto-launched Arcanum host; exception type {ExceptionType}.",
                ex.GetType().FullName);
        }
    }
}
