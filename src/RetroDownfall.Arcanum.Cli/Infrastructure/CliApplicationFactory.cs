using System.Diagnostics.CodeAnalysis;
using System.CommandLine;
using System.CommandLine.Parsing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Cli.CommandCenter;
using RetroDownfall.Arcanum.Cli.Commands;
using RetroDownfall.Arcanum.Cli.Commands.Conclave;
using RetroDownfall.Arcanum.Cli.Commands.Guild;
using RetroDownfall.Arcanum.Cli.Diagnostics;
using RetroDownfall.Arcanum.Cli.Commands.Configuration;
using RetroDownfall.Arcanum.Cli.Commands.Daemon;
using RetroDownfall.Arcanum.Cli.Commands.Lore;
using RetroDownfall.Arcanum.Cli.Commands.ProvingGrounds;
using RetroDownfall.Arcanum.Cli.Commands.Tower;
using RetroDownfall.Arcanum.Cli.Commands.Wards;
using RetroDownfall.Arcanum.Cli.Infrastructure.Surface;
using RetroDownfall.Arcanum.Cli.Services;
using RetroDownfall.Arcanum.Cli.Services.Setup;
using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Desktop;
using RetroDownfall.Arcanum.Core.Hosting;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Infrastructure.DependencyInjection;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Infrastructure.Theme;
using Spectre.Console;

namespace RetroDownfall.Arcanum.Cli.Infrastructure;

[ExcludeFromCodeCoverage] // System.CommandLine wiring factory; covered via CliApplicationFactoryTests.
internal static class CliApplicationFactory
{
    /// <summary>
    /// The persisted file is the authority, parsed through <c>ConfigurationJsonContext</c> exactly as
    /// the host does (<c>AddArcanumInfrastructure</c>). The configuration binder is a missing-file
    /// fallback only: it cannot honour <c>ModelEntryJsonConverter</c> (bare-string model entries are
    /// silently dropped) and it appends to array defaults instead of replacing them. A file that
    /// cannot be parsed at all degrades to defaults rather than taking down DI composition —
    /// <c>Program.Main</c> has already reported it, and only configuration repair and diagnosis verbs
    /// get this far; they need a usable service graph to name the offending pointer.
    /// </summary>
    private static ArcanumSettings LoadSettingsSnapshot(IConfiguration configuration)
    {
        try
        {
            return ConfigurationBootstrapper.LoadArcanumSettings(
                () => configuration.GetSection("Arcanum").Get<ArcanumSettings>() ?? new ArcanumSettings());
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return configuration.GetSection("Arcanum").Get<ArcanumSettings>() ?? new ArcanumSettings();
        }
    }

    public static void ConfigureCliServices(IServiceCollection services, IConfiguration configuration)
    {
        ArcanumSettings settingsSnapshot = LoadSettingsSnapshot(configuration);

        services.Configure<ArcanumSettings>(settings =>
            ConfigurationBootstrapper.CopySettings(settingsSnapshot, settings));

        services.AddArcanumThemeDetection();

        services.AddSingleton<ICliEnvironment>(sp =>
        {
            bool showManaBar = sp.GetRequiredService<IOptions<ArcanumSettings>>().Value.Cli.ShowManaBar;

            return new CliEnvironment(
                showManaBar,
                sp.GetRequiredService<ICliInvocationContext>());
        });

        services.AddSingleton<IThemePalette>(sp =>
        {
            ArcanumSettings arc = sp.GetRequiredService<IOptions<ArcanumSettings>>().Value;

            CliSettings cli = arc.Cli;

            bool useDark = cli.Theme switch
            {
                ArcanumTheme.Light => false,
                ArcanumTheme.Dark => true,
                _ => sp.GetRequiredService<IThemeDetector>().SystemPrefersDark,
            };

            ThemeColors builtin = new();

            ThemeSemanticColors sem = useDark ? builtin.Dark : builtin.Light;

            return new ConfiguredThemePalette(sem, sem);
        });

        services.AddSingleton<CliSessionManager>();

        services.AddSingleton<CliContextStore>();

        services.AddSingleton<ICliContextStore>(serviceProvider =>
            serviceProvider.GetRequiredService<CliContextStore>());

        services.AddSingleton<ICliContextExclusiveWriter>(serviceProvider =>
            serviceProvider.GetRequiredService<CliContextStore>());

        services.AddSingleton<CliContextService>();

        services.AddSingleton<ICliContextService>(serviceProvider =>
            serviceProvider.GetRequiredService<CliContextService>());

        services.AddSingleton<ICliInferenceContextResolver, CliInferenceContextResolver>();

        services.AddSingleton<ICliInvocationContext, CliInvocationContext>();

        services.AddSingleton<IConsoleDispatcher, ConsoleDispatcher>();

        services.AddSingleton(new CliStandardInput(Console.In));

        services.AddSingleton<IConfirmationPrompt, ConfirmationPrompt>();

        services.AddSingleton<IBackupPassphraseReader, BackupPassphraseReader>();

        services.AddSingleton<IResourcePicker, SpectreResourcePicker>();

        services.AddSingleton<IRecentResourceStore, RecentResourceStore>();

        services.AddSingleton<IAttachmentRevealLauncher, AttachmentRevealLauncher>();

        // W6.4: shared secret/grimoire stack (Data Protection + digest cache + secret store +
        // CLI Grimoire), owned by Infrastructure so it cannot drift from the host wiring.
        services.AddArcanumCliClientStack();

        services.AddArcanumInstallationReset(settingsSnapshot);

        services.AddArcanumConfigurationPresets();

        services.AddHttpClient(
            ArcanumApiClient.StreamingHttpClientName,
            (serviceProvider, client) =>
            {
                HostSettings host = serviceProvider.GetRequiredService<IOptions<ArcanumSettings>>().Value.Host;

                client.BaseAddress = new Uri(ArcanumLocalApiAddress.ResolveBaseUrl(host));

                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(CreateLocalApiHttpMessageHandler);

        services.AddHttpClient(
            ArcanumApiClient.RequestHttpClientName,
            (serviceProvider, client) =>
            {
                ArcanumSettings settings = serviceProvider.GetRequiredService<IOptions<ArcanumSettings>>().Value;

                client.BaseAddress = new Uri(ArcanumLocalApiAddress.ResolveBaseUrl(settings.Host));

                // No HttpClient-wide timeout: the short-call deadline is per request and bounds only
                // the wait for response headers (ArcanumApiClient.RequestResponseHeadersTimeout).
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(CreateLocalApiHttpMessageHandler);

        services.AddSingleton<ArcanumApiCredentialLease>();

        services.AddSingleton<ArcanumApiClient>();

        services.AddSingleton<FileBatchApiClient>();

        services.AddSingleton<ConfigurationCommandService>();

        services.AddSingleton<IConfigurationCommandService>(serviceProvider =>
            serviceProvider.GetRequiredService<ConfigurationCommandService>());

        services.AddSingleton<IConfigurationCommandExclusiveWriter>(serviceProvider =>
            serviceProvider.GetRequiredService<ConfigurationCommandService>());

        services.AddSingleton<CompendiumLauncher>();

        services.AddSingleton<IApplicationDiscoveryService>(
            static _ => ApplicationDiscoveryServiceFactory.CreateDefault());

        services.AddSingleton<IApplicationProcessStarter, ApplicationProcessStarter>();

        services.AddSingleton<IApplicationLauncher, ApplicationLauncher>();

        services.AddSingleton<ICliResourceCatalog, CliResourceCatalog>();

        services.AddSingleton<IServeProcessLauncher, ServeProcessLauncher>();

        services.AddSingleton<ISecureStorageNotice, SecureStorageNotice>();

        services.AddSingleton<IArcanumServeLauncher, ArcanumServeLauncher>();

        services.AddSingleton<ILastSessionStore, CliLastSessionStore>();

        services.AddTransient<SessionWorkspaceService>();

        services.AddSingleton<ShellCommandParser>();

        services.AddTransient<ShellCommandDispatcher>();

        services.AddSingleton<CommandCenterHardModalArbiter>();

        services.AddSingleton<CommandCenterHumanPromptCoordinator>();

        services.AddTransient<CommandCenterChatRunner>();

        services.AddTransient<CommandCenterAttachmentDriftMonitor>();

        services.AddSingleton<ICliLineTerminal>(SystemCliLineTerminal.Instance);

        services.AddTransient<ICommandCenterHost, CommandCenterHost>();

        services.AddArcanumEyeOfTheWorld();

        services.AddArcanumDaemonManagement();

        services.AddSingleton<IDnsResolver, SystemDnsResolver>();

        services.AddSingleton<ISetupProbeHandlerFactory, SetupProbeHandlerFactory>();

        services.AddSingleton<ISetupProviderProbe, SetupProviderProbe>();

        services.AddSingleton<ISetupPrompt, ConsoleSetupPrompt>();

        services.AddTransient<ISetupPlanner, SetupPlanner>();

        services.AddTransient<ISetupCommitter, SetupCommitter>();

        services.AddTransient<SetupCommand>();

        services.AddTransient<ISetupCommand>(serviceProvider =>
            serviceProvider.GetRequiredService<SetupCommand>());

        services.AddTransient<ServeCommand>();

        services.AddTransient<AskCommand>();

        services.AddTransient<RunCommand>();

        services.AddSingleton(TimeProvider.System);

        services.AddSingleton<ICliCompletionResolver, CliCompletionResolver>();

        services.AddTransient<CompletionCommands>();

        services.AddTransient<HelpTopicCommands>();

        services.AddTransient<IRunInputReader, RunInputReader>();

        services.AddTransient<IRunAttachmentStager, RunAttachmentStager>();

        services.AddTransient<IRunExecutionDispatcher, RunExecutionDispatcher>();

        services.AddTransient<LookCommand>();

        services.AddArcanumDoctorDiagnostics();

        services.AddTransient<DoctorCommand>();

        services.AddTransient<KeyCommands>();

        services.AddTransient<LoreCommands>();

        services.AddTransient<DaemonCommands>();

        services.AddTransient<IDaemonServiceAccountPrompt>(
            static sp => new DaemonServiceAccountPrompt(
                sp.GetRequiredService<ICliInvocationContext>(),
                SystemSensitiveValueConsole.Instance));

        services.AddTransient<CampaignCommands>();

        services.AddTransient<CampaignCodexCommands>();

        services.AddTransient<SessionCommands>();

        services.AddTransient<SagaCommands>();

        services.AddTransient<MemoryCommands>();

        services.AddTransient<CovenantCommands>();

        services.AddTransient<SpellCommands>();

        services.AddTransient<SpellVersionCommands>();

        services.AddTransient<PromptCommands>();

        services.AddTransient<WardCommands>();

        services.AddTransient<TrialCommands>();

        services.AddTransient<ApprenticeCommands>();

        services.AddTransient<GuildCommands>();

        services.AddTransient<GuildCliResourceCatalog>();

        services.AddTransient<ModelCommands>();

        services.AddTransient<ProviderCommands>();

        services.AddTransient<WorkspaceCommands>();

        services.AddTransient<McpCommands>();

        services.AddTransient<ToolCommands>();

        services.AddTransient<WebWorkflowCommands>();

        services.AddTransient<FileBatchCommands>();

        services.AddTransient<AttachmentCommands>();

        services.AddTransient<OperationCommands>();

        services.AddTransient<MetamagicCommands>();
        services.AddTransient<ConclaveCommands>();
        services.AddTransient<BackupCommands>();

        services.AddTransient<DataEncryptionCommands>();

        services.AddTransient<DataRetentionCommands>();

        services.AddSingleton<CovenantExternalRetentionDisclosureWriter>();

        services.AddTransient<InstallationFactoryResetCommand>();

        services.AddTransient<InstallationIdentityRepairCommand>();

        services.AddSingleton<IInstallationResetConfirmationPrompt, InstallationResetConfirmationPrompt>();

        services.AddSingleton<
            IFullInstallationResetAttestationFileReader,
            FullInstallationResetAttestationFileReader>();

        services.AddScoped<IInstallationResetApplyBoundary, InstallationResetApplyBoundary>();

        services.AddScoped<IInstallationResetOnlinePlanValidator, InstallationResetOnlinePlanValidator>();

        services.AddTransient<ContextCommands>();

        services.AddTransient<WatchCommands>();

        services.AddTransient<ConfigCommands>();

        services.AddTransient<PresetCommands>();

        services.AddTransient<OpenCommands>();
    }

    internal static HttpMessageHandler CreateLocalApiHttpMessageHandler() =>
        new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
        };

    /// <summary>
    /// Runs one invocation on a provider the caller built for it and disposes that provider when the
    /// invocation ends, so the singletons it created (pooled HTTP handlers, monitors) are released by
    /// the code that owns them rather than by process exit.
    /// </summary>
    internal static async Task<int> RunAndDisposeProviderAsync(
        string[] args,
        ServiceProvider provider)
    {
        ArgumentNullException.ThrowIfNull(args);

        ArgumentNullException.ThrowIfNull(provider);

        try
        {
            return await RunAsync(args, provider).ConfigureAwait(false);
        }
        finally
        {
            await DisposeProviderAfterTheCommandAsync(provider).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Releases the provider once the command has finished. A singleton whose release throws must
    /// not replace the command's exit code (or the exception it is already unwinding with) with an
    /// unhandled crash, so the failure is reported by type, never by message (an upstream message can
    /// carry a secret or a path), and the command's own result stands.
    /// </summary>
    private static async Task DisposeProviderAfterTheCommandAsync(ServiceProvider provider)
    {
        try
        {
            await provider.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                $"Releasing the CLI's services failed ({exception.GetType().FullName}); the command's own result stands.");
        }
    }

    /// <summary>
    /// Runs the CLI end-to-end with System.CommandLine 2.0.
    /// Keeps the empty-args Command Center branch intact; non-empty args invoke CliCommandTree.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, IServiceProvider serviceProvider)
    {
        CliInvocationOptions activeOptions = default;

        DeferredJsonTextWriter? activeJsonOutput = null;

        try
        {
            CommandCenterDeepLinkIntake deepLinkIntake =
                ParseCommandCenterDeepLink(args);

            args = deepLinkIntake.RemainingArguments;

            if (deepLinkIntake.Status != CommandCenterDeepLinkStatus.Absent)
            {
                using IDisposable deepLinkInvocationScope =
                    CliInvocationContext.Push(default);

                if (deepLinkIntake.Status != CommandCenterDeepLinkStatus.Valid)
                {
                    IConsoleDispatcher dispatcher =
                        serviceProvider.GetRequiredService<IConsoleDispatcher>();

                    dispatcher.WriteDiagnostic(
                        deepLinkIntake.Status == CommandCenterDeepLinkStatus.Unsupported
                            ? "Command Center application link requests an unsupported resource."
                            : "Command Center application link is invalid.");

                    return (int)CliExitCode.ConfigurationError;
                }

                ICommandCenterHost host =
                    serviceProvider.GetRequiredService<ICommandCenterHost>();

                using CommandCenterTermination deepLinkTermination = new();

                int hostExitCode = await host
                    .RunAsync(
                        deepLinkIntake.StartupSessionId,
                        deepLinkTermination.Token)
                    .ConfigureAwait(false);

                return NormalizeExitCode(hostExitCode);
            }

            if (args.Length == 0)
            {
                using IDisposable emptyInvocationScope =
                    CliInvocationContext.Push(default);

                ICliEnvironment env = serviceProvider.GetRequiredService<ICliEnvironment>();

                if (env.IsInteractive && !CommandCenterHost.IsCommandCenterDisabled())
                {
                    ICommandCenterHost host = serviceProvider.GetRequiredService<ICommandCenterHost>();

                    // SIGTERM and SIGHUP cancel this token, so the host can unwind, stop the server it
                    // launched and restore the terminal instead of being killed mid-run.
                    using CommandCenterTermination termination = new();

                    int hostExitCode = await host
                        .RunAsync(termination.Token)
                        .ConfigureAwait(false);

                    return NormalizeExitCode(hostExitCode);
                }

                WriteBareUsage();

                return (int)CliExitCode.Success;
            }

            // A leading Session selector is the bare chat launch. Reuse the center parser
            // for its picker, conflicts and cancellation, leaving verb-specific options alone.
            if (args[0] is "--continue" or "-c" or "--resume" or "-r"
                || args[0].StartsWith("--resume=", StringComparison.Ordinal))
            {
                args = ["center", .. args];
            }

            RootCommand root = CliCommandTree.Build(
                serviceProvider,
                out CliGlobalOptions globalOptions);
            ParseResult parseResult = root.Parse(
                args,
                new ParserConfiguration
                {
                    ResponseFileTokenReplacer = null,
                });
            string? requestedFormat = ReadGlobalOption(parseResult, globalOptions.OutputFormat);

            bool jsonShorthand = ReadGlobalOption(parseResult, globalOptions.Json);

            CliInvocationOptions options = new(
                ResolveJsonOutput(requestedFormat, jsonShorthand),
                ReadGlobalOption(parseResult, globalOptions.Plain),
                ReadGlobalOption(parseResult, globalOptions.Yes),
                ReadGlobalOption(parseResult, globalOptions.NoContext),
                ReadGlobalOption(parseResult, globalOptions.Print),
                ReadGlobalOption(parseResult, globalOptions.Verbose));
            activeOptions = options;

            using IDisposable invocationScope =
                CliInvocationContext.Push(options);

            // --json is shorthand for --output-format json, so pairing it with an explicit text
            // format is a contradiction rather than a precedence question. Failing here keeps the
            // one-document stdout contract unambiguous for scripts.
            if (jsonShorthand
                && string.Equals(requestedFormat, "text", StringComparison.Ordinal))
            {
                IConsoleDispatcher dispatcher =
                    serviceProvider.GetRequiredService<IConsoleDispatcher>();

                dispatcher.WriteDiagnostic(
                    "--json is shorthand for --output-format json and cannot be combined with --output-format text.");

                return (int)CliExitCode.ConfigurationError;
            }

            // A removed spelling or a typo must name the canonical command. With no alias layer,
            // this diagnostic is the whole migration path, so it is emitted before the generic
            // parse-error handling in both text and JSON modes.
            string? suggestion = parseResult.Errors.Count > 0
                ? CliSuggestionEngine.Describe(parseResult, args)
                : null;

            if (parseResult.Errors.Count > 0 && options.Json)
            {
                IConsoleDispatcher dispatcher =
                    serviceProvider.GetRequiredService<IConsoleDispatcher>();

                if (suggestion is not null)
                {
                    dispatcher.WriteDiagnostic(suggestion);
                }

                dispatcher.WriteDiagnostic("The command line is invalid.");

                if (!IsJsonStreamInvocation(parseResult))
                {
                    dispatcher.WriteJson(
                        new CliErrorPayload(
                            suggestion ?? "The command line is invalid.",
                            (int)CliExitCode.ConfigurationError),
                        CliJsonContext.Default.CliErrorPayload);
                }

                return (int)CliExitCode.ConfigurationError;
            }

            // Returning here suppresses System.CommandLine's own error rendering. That output would
            // otherwise bury the actionable line under a full help dump plus its own nearest-name
            // guess, which for a removed spelling is actively misleading — `mana` invites "did you
            // mean saga, data" when the real answer is `context cost`. One correct sentence and
            // exit 2 is the whole contract.
            if (suggestion is not null)
            {
                serviceProvider
                    .GetRequiredService<IConsoleDispatcher>()
                    .WriteDiagnostic(suggestion);

                return (int)CliExitCode.ConfigurationError;
            }

            IAnsiConsole originalAnsiConsole = AnsiConsole.Console;
            TextWriter originalOutput = Console.Out;
            DeferredJsonTextWriter? capturedOutput = options.Json
                ? new DeferredJsonTextWriter(originalOutput)
                : null;

            activeJsonOutput = capturedOutput;

            if (capturedOutput is not null)
            {
                CliInvocationContext.AttachJsonOutput(capturedOutput);
            }

            try
            {
                if (capturedOutput is not null)
                {
                    Console.SetOut(capturedOutput);
                }

                ConfigureAnsiConsoleForInvocation(options);

                System.CommandLine.InvocationConfiguration config = new()
                {
                    EnableDefaultExceptionHandler = false,
                    ProcessTerminationTimeout = ResolveProcessTerminationTimeout(parseResult),
                    Output = Console.Out,
                    Error = Console.Error,
                };

                int exitCode = await parseResult
                    .InvokeAsync(config)
                    .ConfigureAwait(false);

                // Appended after invocation rather than from inside the help action: HelpAction is
                // sealed, and its Terminating/ClearsParseErrors flags are read-only, so a wrapper
                // or subclass cannot preserve the exit-0-under---help contract for commands with
                // required arguments. Writing to config.Output keeps examples inside the same
                // captured stream as the rest of help, so `--help --json` stays one document.
                CliHelpExamples.Append(root, parseResult, config.Output);

                int normalizedExitCode = parseResult.Errors.Count > 0
                    ? (int)CliExitCode.ConfigurationError
                    : NormalizeExitCode(exitCode);

                if (capturedOutput is { IsStreaming: false })
                {
                    FlushJsonOutput(
                        originalOutput,
                        capturedOutput.BufferedOutput,
                        normalizedExitCode);
                }

                return normalizedExitCode;
            }
            finally
            {
                if (capturedOutput is not null)
                {
                    Console.SetOut(originalOutput);
                    capturedOutput.Dispose();
                }

                AnsiConsole.Console = originalAnsiConsole;
            }
        }
        catch (Exception exception)
        {
            CliFailure failure = CliFailureMapper.Map(exception);
            IConsoleDispatcher dispatcher =
                serviceProvider.GetRequiredService<IConsoleDispatcher>();

            if (activeOptions.Json
                && activeJsonOutput is not { IsStreaming: true })
            {
                dispatcher.WriteJson(
                    new CliErrorPayload(
                        failure.SafeMessage,
                        (int)failure.ExitCode),
                    CliJsonContext.Default.CliErrorPayload);
            }

            dispatcher.WriteDiagnostic(failure.SafeMessage);

            // The invocation scope that carried the parsed options was disposed while the exception
            // unwound, so the dispatcher cannot see `-v` here; the options captured above can. Only
            // the type is named: an upstream message can carry a secret or a path.
            if (activeOptions.Verbose
                && exception is not OperationCanceledException)
            {
                dispatcher.WriteDiagnostic(
                    $"Exception type: {exception.GetType().FullName}");
            }

            return (int)failure.ExitCode;
        }
    }

    private static void FlushJsonOutput(
        TextWriter output,
        string capturedOutput,
        int exitCode)
    {
        if (CliInvocationContext.StructuredPayloadWritten)
        {
            output.Write(capturedOutput);

            return;
        }

        string normalizedOutput =
            ConsoleDispatcher.StripAnsi(capturedOutput).TrimEnd('\r', '\n');
        string json = System.Text.Json.JsonSerializer.Serialize(
            new CliTextPayload(normalizedOutput, exitCode),
            CliJsonContext.Default.CliTextPayload);

        output.WriteLine(json);
    }

    /// <summary>
    /// Grace window System.CommandLine allows a command to observe SIGINT and unwind before the
    /// process is terminated. This is not a duration cap on the command itself (DESIGN 2.1 — Arcanum
    /// owns no total duration); it only bounds how long a Ctrl+C waits for cooperative shutdown, so
    /// a command that never observes the token can still be stopped from the keyboard.
    /// </summary>
    internal static readonly TimeSpan ProcessTerminationGrace = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Top-level verbs that install their own <see cref="Console.CancelKeyPress"/> contract and must
    /// never be torn down by System.CommandLine's process-termination handler.
    /// </summary>
    /// <remarks>
    /// Two of them, both reached by parsing. Every <c>watch</c> verb goes through
    /// <c>WatchCommands.WithCancellationAsync</c>, which installs a handler of its own, so the whole
    /// group qualifies. <c>run</c> qualifies only on the arm that reaches <c>AskCommand</c>, where the
    /// handler maps Ctrl+C to "cancel this turn" and then drains the human-in-the-loop queue before
    /// returning 130 — see <see cref="ClaimsTheKeypress"/> for the two routes that do not. Both used
    /// to inherit the ten-second grace, so an unwind that ran longer than it was torn down by the
    /// framework rather than by the contract the verb advertises.
    ///
    /// <para>Command Center still claims nothing here: it is entered before parsing, so no parse
    /// result describes it.</para>
    /// </remarks>
    private static readonly string[] SelfManagedTerminationCommands = ["run", "watch"];

    /// <summary>
    /// The <c>run</c> flags that route away from the one arm which installs a keypress handler.
    /// </summary>
    /// <remarks>
    /// <c>RunExecutionDispatcher</c> has three terminal branches: <c>--dry-run</c> goes to the context
    /// preview, <c>--research</c> to the web workflow, and everything else — including <c>--spell</c>
    /// — to <c>AskCommand</c>. Only the last installs <c>Console.CancelKeyPress</c>. Opting the whole
    /// verb out therefore left the first two with no handler at all and no framework grace either,
    /// which is worse than the inheritance this opt-out exists to prevent: a Ctrl+C would take the CLR
    /// default and end the process at once, with no cooperative unwind and no exit 130.
    ///
    /// <para>Read off the parse rather than off the dispatcher, because the timeout is decided before
    /// the command runs. The two spellings are the coupling this file cannot enforce, and the reason
    /// <c>CliOperatorSurfaceTests</c> parses both routes: rename either flag without changing this
    /// list and the verb silently opts out again.</para>
    /// </remarks>
    private static readonly string[] RunRoutesThatClaimNoKeypress = ["research", "dry-run"];

    internal static TimeSpan? ResolveProcessTerminationTimeout(ParseResult parseResult) =>
        OwnsCancelKeyPress(parseResult) ? null : ProcessTerminationGrace;

    /// <summary>
    /// Whether the parsed invocation's top-level verb owns the keypress.
    /// </summary>
    /// <remarks>
    /// The top-level verb, not any ancestor by name. <c>trial run</c> shares a bare name with the
    /// top-level <c>run</c> and installs no handler, so a match at any depth would leave a Ctrl+C
    /// there with nothing to answer it. Matching the outermost command below the root is what makes
    /// <c>watch</c> cover every one of its subcommands while <c>trial run</c> keeps the grace window.
    /// </remarks>
    private static bool OwnsCancelKeyPress(ParseResult parseResult)
    {
        if (SelfManagedTerminationCommands.Length == 0)
        {
            return false;
        }

        string? topLevelVerb = null;

        for (SymbolResult? current = parseResult.CommandResult;
            current is not null;
            current = current.Parent)
        {
            if (current is CommandResult { Command: not RootCommand } commandResult)
            {
                topLevelVerb = commandResult.Command.Name;
            }
        }

        return topLevelVerb is not null
            && SelfManagedTerminationCommands.Contains(topLevelVerb, StringComparer.Ordinal)
            && ClaimsTheKeypress(parseResult, topLevelVerb);
    }

    /// <summary>
    /// Whether the route this invocation selected is one that installs a handler.
    /// </summary>
    /// <remarks>
    /// Only <c>run</c> is route-sensitive; <c>watch</c> installs its handler in the wrapper every
    /// subcommand goes through. <c>--dry-run</c> is tested before the route in the dispatcher, so
    /// either flag alone and both together give the same answer.
    /// </remarks>
    private static bool ClaimsTheKeypress(ParseResult parseResult, string topLevelVerb)
    {
        if (!string.Equals(topLevelVerb, "run", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (Option option in parseResult.CommandResult.Command.Options)
        {
            // Trimmed because an option's name carries its prefix, and a list written without one
            // would match nothing and silently opt the route out again.
            if (option is Option<bool> flag
                && RunRoutesThatClaimNoKeypress.Contains(
                    flag.Name.TrimStart('-'),
                    StringComparer.Ordinal)
                && parseResult.GetValue(flag))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsJsonStreamInvocation(ParseResult parseResult)
    {
        for (SymbolResult? current = parseResult.CommandResult;
            current is not null;
            current = current.Parent)
        {
            if (current is not CommandResult commandResult)
            {
                continue;
            }

            if (string.Equals(
                    commandResult.Command.Name,
                    "watch",
                    StringComparison.Ordinal)
                && commandResult.Parent is CommandResult watchParent
                && (watchParent.Parent is null
                    || string.Equals(
                        watchParent.Command.Name,
                        "session",
                        StringComparison.Ordinal)))
            {
                return true;
            }

            if (string.Equals(
                    commandResult.Command.Name,
                    "chronicle",
                    StringComparison.Ordinal)
                && commandResult.Parent is CommandResult parent
                && string.Equals(
                    parent.Command.Name,
                    "apprentice",
                    StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reads a recursive global option without letting its own value failure escape. A rejected,
    /// missing, or repeated value makes <c>GetValue</c> throw rather than yield the default, and that
    /// throw lands before the invocation options are known — so an invalid <c>--output-format</c>
    /// surfaced as the generic exit 1 "unexpected CLI error" with no JSON envelope for scripts.
    /// Falling back to the default lets the parse-error handling below own the outcome: the real
    /// System.CommandLine message, one <see cref="CliErrorPayload"/> document under <c>--json</c>,
    /// and the documented exit 2 for an invalid command line.
    /// </summary>
    private static T? ReadGlobalOption<T>(ParseResult parseResult, Option<T> option)
    {
        try
        {
            return parseResult.GetValue(option);
        }
        catch (InvalidOperationException)
        {
            return default;
        }
    }

    /// <summary>
    /// One switch drives the structured-output contract. <c>--output-format json</c> is the
    /// Claude-compatible spelling and <c>--json</c> is its shorthand; either alone selects JSON.
    /// </summary>
    private static bool ResolveJsonOutput(string? outputFormat, bool jsonShorthand) =>
        jsonShorthand
        || string.Equals(outputFormat, "json", StringComparison.Ordinal);

    private static int NormalizeExitCode(int exitCode) =>
        Enum.IsDefined((CliExitCode)exitCode)
            ? exitCode
            : (int)CliExitCode.GenericError;

    private static CommandCenterDeepLinkIntake ParseCommandCenterDeepLink(
        IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0
            || !string.Equals(
                arguments[0],
                ApplicationDeepLinkCodec.ArgumentName,
                StringComparison.Ordinal))
        {
            return new CommandCenterDeepLinkIntake(
                CommandCenterDeepLinkStatus.Absent,
                [.. arguments]);
        }

        if (arguments.Count == 1)
        {
            return new CommandCenterDeepLinkIntake(
                CommandCenterDeepLinkStatus.Invalid,
                []);
        }

        string[] remainingArguments = [.. arguments.Skip(2)];

        ApplicationDeepLink deepLink;

        try
        {
            deepLink = ApplicationDeepLinkCodec.Decode(
                arguments[1]);
        }
        catch
        {
            return new CommandCenterDeepLinkIntake(
                CommandCenterDeepLinkStatus.Invalid,
                remainingArguments);
        }

        if (deepLink.TargetApplication != DesktopApplication.CommandCenter)
        {
            return new CommandCenterDeepLinkIntake(
                CommandCenterDeepLinkStatus.Invalid,
                remainingArguments);
        }

        if (deepLink.ResourceKind == ApplicationResourceKind.None)
        {
            return new CommandCenterDeepLinkIntake(
                CommandCenterDeepLinkStatus.Valid,
                remainingArguments);
        }

        if (deepLink.ResourceKind == ApplicationResourceKind.Session)
        {
            return Guid.TryParse(deepLink.ResourceId, out Guid sessionId)
                && sessionId != Guid.Empty
                ? new CommandCenterDeepLinkIntake(
                    CommandCenterDeepLinkStatus.Valid,
                    remainingArguments,
                    sessionId)
                : new CommandCenterDeepLinkIntake(
                    CommandCenterDeepLinkStatus.Invalid,
                    remainingArguments);
        }

        return new CommandCenterDeepLinkIntake(
            CommandCenterDeepLinkStatus.Unsupported,
            remainingArguments);
    }

    private enum CommandCenterDeepLinkStatus
    {
        Absent = 0,

        Valid = 1,

        Invalid = 2,

        Unsupported = 3,
    }

    private sealed record CommandCenterDeepLinkIntake(
        CommandCenterDeepLinkStatus Status,
        string[] RemainingArguments,
        Guid? StartupSessionId = null);

    internal static void WriteBareUsage()
    {
        Console.WriteLine(
            """
            Arcanum CLI

              arcanum                 Open the Command Center (interactive TTY)
              arcanum run "<prompt>"  Run one turn and exit (script-safe, no TUI)
              arcanum <command> …     Run a direct command (script-safe, no TUI)

            This terminal is not interactive, so Command Center cannot open here.
            Use `arcanum run` for scripted turns:

              arcanum run -p "hello"
              arcanum run -c "keep going"
              cat error.log | arcanum run "What failed here?"
              arcanum doctor
              arcanum campaign list

            Escape hatches:
              ARCANUM_NO_COMMAND_CENTER=1   Print this usage instead of the TUI
              ARCANUM_NO_AUTO_SERVE=1       Disable auto-start of `arcanum serve`

            Run `arcanum --help` for the full command list, or
            `arcanum help <topic>` for a task-oriented guide.
            """);
    }

    public static void ConfigureAnsiConsoleForEnvironment(IConfiguration configuration)
    {
        bool noColor = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"))
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ARCANUM_NO_COLOR"));

        bool stdoutRedirected = Console.IsOutputRedirected;

        if (!noColor && !stdoutRedirected)
        {
            // Leave Spectre's auto-detected capabilities alone for normal interactive use.
            return;
        }

        AnsiSupport ansi = noColor || stdoutRedirected ? AnsiSupport.No : AnsiSupport.Detect;

        ColorSystemSupport colorSystem = noColor ? ColorSystemSupport.NoColors : ColorSystemSupport.Detect;

        InteractionSupport interaction = stdoutRedirected ? InteractionSupport.No : InteractionSupport.Detect;

        AnsiConsole.Console = CliConsoleFactory.Create(new AnsiConsoleSettings
        {
            Ansi = ansi,
            ColorSystem = colorSystem,
            Interactive = interaction,
            Out = new AnsiConsoleOutput(Console.Out),
        });

        _ = configuration;
    }

    private static void ConfigureAnsiConsoleForInvocation(
        CliInvocationOptions options)
    {
        AnsiConsoleSettings? settings = CreateInvocationConsoleSettings(options, Console.Out);

        if (settings is null)
        {
            return;
        }

        AnsiConsole.Console = CliConsoleFactory.Create(settings);
    }

    /// <summary>
    /// The settings of the stdout console an invocation replaces the process-wide one with, or
    /// <see langword="null"/> when no per-invocation opt-out applies and Spectre's own detection stays
    /// in charge.
    /// </summary>
    /// <remarks>
    /// <c>--plain</c>, <c>--json</c> and <c>-p/--print</c> each decline ANSI, colour and interaction
    /// for the whole invocation. <c>--print</c> is the headless marker, so a real terminal behaves like
    /// a redirected stream for rendering as well as for prompts: no escape sequences reach stdout, and
    /// a prompt (such as the listen-any confirmation of <c>serve</c>) refuses instead of blocking.
    /// </remarks>
    internal static AnsiConsoleSettings? CreateInvocationConsoleSettings(
        CliInvocationOptions options,
        TextWriter output)
    {
        if (!options.Plain && !options.Json && !options.Print)
        {
            return null;
        }

        return new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(output),
        };
    }
}
