using Microsoft.Extensions.AI;

using Microsoft.Extensions.DependencyInjection;

using Microsoft.Extensions.Logging.Abstractions;

using Microsoft.Extensions.Options;

using System.Net;

using System.Net.Sockets;

using RetroDownfall.Arcanum.Api.Intelligence;

using RetroDownfall.Arcanum.Api.Intelligence.Tools;

using RetroDownfall.Arcanum.Core.Configuration;

using RetroDownfall.Arcanum.Core.Events;

using RetroDownfall.Arcanum.Core.Intelligence;

using RetroDownfall.Arcanum.Core.Intelligence.Spells;

using RetroDownfall.Arcanum.Core.Mcp;

using RetroDownfall.Arcanum.Core.Platform;

using RetroDownfall.Arcanum.Core.Primitives;

using RetroDownfall.Arcanum.Core.Sanctum;

using RetroDownfall.Arcanum.Core.Security;

using RetroDownfall.Arcanum.Core.Storage;

using RetroDownfall.Arcanum.Infrastructure.Data;

using RetroDownfall.Arcanum.Infrastructure.Hosting;

using RetroDownfall.Arcanum.Infrastructure.Intelligence;

using RetroDownfall.Arcanum.Infrastructure.Mcp;

using RetroDownfall.Arcanum.Infrastructure.Platform;

using RetroDownfall.Arcanum.Infrastructure.Security;

using RetroDownfall.Arcanum.Infrastructure.Workspaces;

using RetroDownfall.Arcanum.Secrets.Security;

using RetroDownfall.Arcanum.Tests.Support;

using RetroDownfall.Arcanum.Tests.Workspaces;

using SysEnv = System.Environment;

namespace RetroDownfall.Arcanum.Tests.Hosting;

/// <summary>
/// What the host advertises after the startup gate has classified this installation.
/// </summary>
/// <remarks>
/// A clean Development host offers a sandboxed command while keeping Covenant available. Spell
/// script execution still requires the durable legacy authorization.
///
/// <para>Both advertisement surfaces are the production ones. <c>execute_command</c> exists only
/// when <see cref="McpConnectionManager"/> builds the in-process tool server for a workspace, and
/// <c>run_script</c> only when a spell preview reports the tools a cast would have; a test
/// that asked the policy predicate directly would prove nothing about either.</para>
/// </remarks>
[Collection("ProcessEnvironment")]
public sealed class HostProcessToolsAdvertisementAfterStartupTests : IAsyncLifetime
{
    private const string SpellName = "escape-hatch-preview";

    private readonly TempWorkspace _workspace = new();

    private readonly InMemoryOsCredentialStore _credentials = new();

    private readonly RecordedSecretStore _secrets = new();

    private readonly GrimoireDbPassphraseSource _passphrase = new();

    private string _tempDir = string.Empty;

    private string _dbPath = string.Empty;

    public async Task InitializeAsync()
    {
        SqliteNativeRuntime.Instance.Initialize();

        await _workspace.InitializeAsync();

        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "arcanum-tests",
            $"host-tools-advert-{Guid.NewGuid():N}");

        Directory.CreateDirectory(_tempDir);

        _dbPath = Path.Combine(_tempDir, "grimoire.db");
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unrestricted_development_executes_at_an_absolute_directory_without_Sanctum_process_limits(bool configureWorkspace)
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "This foreground command probe uses the macOS system shell.");

        using HostProcessToolsEscapeHatchScope hatch = new();

        HostProcessToolsRuntimePolicy policy = new();

        Assert.True(policy.Publish(new HostProcessToolsStartupDecision(
            HostProcessToolsMarkerPairDisposition.Clean,
            CovenantPermitted: false,
            HostProcessToolsPermitted: false,
            UnrestrictedToolsPermitted: true)).IsSuccess);

        HostProcessToolPolicy.BindStartupDecision(policy);

        using ArcanumTestHomeScope home = new("arcanum-unrestricted-command");

        using IDisposable history = WorkspaceMutationFence.IsolateProcessHistoryForTests();

        await using McpConnectionManager manager = CreateConnectionManager(
            resourceLimits: new ResourceLimits(ProcessTimeoutSeconds: 1),
            allowUnsandboxedToolChildren: false);

        IReadOnlyList<AITool> tools = await manager.GetAvailableToolsAsync(configureWorkspace ? _workspace.Root : null);

        AIFunction command = (AIFunction)Assert.Single(tools, tool => tool.Name == HostProcessToolPolicy.ExecuteCommandToolName);

        AIFunctionArguments args = new()
        {
            ["command"] = "/bin/sh",
            ["argumentList"] = new[] { "-c", "/bin/sleep 2; printf unrestricted > result.txt; printf '%s' \"${ARCANUM_PROBE_SECRET:-scrubbed}\"" },
            ["workingDirectory"] = _tempDir,
        };

        string? previousSecret = SysEnv.GetEnvironmentVariable("ARCANUM_PROBE_SECRET");

        string result;

        try
        {
            SysEnv.SetEnvironmentVariable("ARCANUM_PROBE_SECRET", "secret-environment-fixture");

            result = Assert.IsType<string>(await command.InvokeAsync(args));
        }
        finally
        {
            SysEnv.SetEnvironmentVariable("ARCANUM_PROBE_SECRET", previousSecret);
        }

        Assert.Contains("scrubbed", result, StringComparison.Ordinal);

        Assert.EndsWith("--- exit code ---\n0", result.TrimEnd(), StringComparison.Ordinal);

        Assert.Equal("unrestricted", File.ReadAllText(Path.Combine(_tempDir, "result.txt")));

        if (configureWorkspace)
        {
            await VerifyUnrestrictedSpellScriptAsync(manager);
        }
    }

    private async Task VerifyUnrestrictedSpellScriptAsync(McpConnectionManager manager)
    {
        WriteSpellWithScript();

        string scripts = $"spells/{SpellName}/scripts";

        _workspace.WriteFile($"{scripts}/run.sh", "#!/bin/sh\n/bin/sleep 2\nprintf spell > \"$1\"\n");

        SpellCastPreviewService preview = new(
            manager,
            new TestOptionsMonitor<ArcanumSettings>(new ArcanumSettings()),
            NullLogger<SpellCastPreviewService>.Instance);

        Result<SpellCastResult> cast = await preview.CastAsync(SpellName, _workspace.Root, CancellationToken.None);

        Assert.True(cast.IsSuccess, cast.IsFailure ? cast.Error.Message : string.Empty);

        Assert.Contains(HostProcessToolPolicy.RunSpellScriptToolName, cast.Value.AvailableTools, StringComparer.Ordinal);

        ArcanumSpellScriptTool script = new(
            Path.Combine(_workspace.Root, scripts),
            sanctumGuard: new PermissiveSanctumGuard(new ResourceLimits(ProcessTimeoutSeconds: 1)),
            resourceLimiter: new ProcessResourceLimiter(),
            campaignWorkspaceRoot: _workspace.Root,
            configuredEdition: ArcanumEdition.Development);

        string output = Path.Combine(_tempDir, "spell-output.txt");

        object? result = await script.InvokeAsync(new AIFunctionArguments
        {
            ["script_name"] = "run.sh",
            ["arguments"] = $"\"{output}\"",
        });

        Assert.EndsWith("--- exit code ---\n0", Assert.IsType<string>(result).TrimEnd(), StringComparison.Ordinal);

        Assert.Equal("spell", File.ReadAllText(output));
    }

    public async Task DisposeAsync()
    {
        await _workspace.DisposeAsync();

        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of a temporary directory.
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clean_development_advertises_the_read_only_command_with_or_without_Guild_protection(bool guildProtected)
    {
        using HostProcessToolsEscapeHatchScope hatch = new();

        using IDisposable history = WorkspaceMutationFence.IsolateProcessHistoryForTests();

        using IDisposable? fence = guildProtected
            ? WorkspaceMutationFence.Install(new WorkspaceMutationFenceProcessTests.ProtectedFence())
            : null;

        string? previousTestHome = SysEnv.GetEnvironmentVariable("ARCANUM_TEST_HOME");

        string? previousDotnetEnvironment = SysEnv.GetEnvironmentVariable("DOTNET_ENVIRONMENT");

        string? previousAspNetCoreEnvironment =
            SysEnv.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");

        try
        {
            // Keeps the connection manager's configuration reads inside this test's temporary tree
            // instead of the operator's real profile, where a configured server would be started.
            SysEnv.SetEnvironmentVariable("DOTNET_ENVIRONMENT", "Testing");

            SysEnv.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Testing");

            SysEnv.SetEnvironmentVariable("ARCANUM_TEST_HOME", _tempDir);

            Assert.StartsWith(
                Path.GetFullPath(_tempDir),
                Path.GetFullPath(ArcanumPaths.GlobalMcpConfigFile),
                StringComparison.Ordinal);

            _secrets.SetApiKey("test-api-key");

            WriteSpellWithScript();

            IServiceScopeFactory scopes =
                GrimoireDatabaseBootstrapperTests.CreateCovenantAuthorityScopeFactory(
                    _credentials,
                    covenantEnabled: true);

            await GrimoireDatabaseBootstrapper.EnsureInitializedWithoutInstallationLockForTestsAsync(
                _secrets,
                _passphrase,
                scopes,
                _dbPath,
                _tempDir,
                CancellationToken.None);

            using IServiceScope scope = scopes.CreateScope();

            HostProcessToolsRuntimePolicy policy = scope.ServiceProvider
                .GetRequiredService<HostProcessToolsRuntimePolicy>();

            // The premise of the scenario, asserted before the advertisement so a failure below is
            // about what the host handed out and not about a host that never reached this state.
            Assert.True(policy.IsPublished);

            Assert.Equal(
                HostProcessToolsStartupBlocker.None,
                policy.Blocker);

            Assert.True(policy.CovenantPermitted);

            Assert.False(policy.HostProcessToolsPermitted);

            await using McpConnectionManager mcp = CreateConnectionManager();

            IReadOnlyList<AITool> advertised = await mcp.GetAvailableToolsAsync(_workspace.Root);

            string[] advertisedNames = [.. advertised.Select(static tool => tool.Name)];

            SpellCastPreviewService preview = new(
                mcp,
                new TestOptionsMonitor<ArcanumSettings>(new ArcanumSettings()),
                NullLogger<SpellCastPreviewService>.Instance);

            Result<SpellCastResult> cast = await preview.CastAsync(
                SpellName,
                _workspace.Root,
                CancellationToken.None);

            Assert.True(cast.IsSuccess, cast.IsFailure ? cast.Error.Message : string.Empty);

            // The control: the preview only reaches the host-tool decision when the spell carries a
            // script, so an empty script set would make the assertion below pass for the wrong reason.
            Assert.NotEmpty(cast.Value.AvailableSpellScripts);

            Assert.Contains(
                HostProcessToolPolicy.ExecuteCommandToolName,
                advertisedNames,
                StringComparer.Ordinal);

            Assert.Contains(ToolRiskClassifier.ReadCommandOutputToolName, advertisedNames, StringComparer.Ordinal);

            Assert.DoesNotContain(
                HostProcessToolPolicy.RunSpellScriptToolName,
                advertisedNames,
                StringComparer.Ordinal);

            Assert.Contains(
                HostProcessToolPolicy.ExecuteCommandToolName,
                cast.Value.AvailableTools,
                StringComparer.Ordinal);

            Assert.DoesNotContain(
                HostProcessToolPolicy.RunSpellScriptToolName,
                cast.Value.AvailableTools,
                StringComparer.Ordinal);

            if (OperatingSystem.IsMacOS())
            {
                AIFunction command = (AIFunction)Assert.Single(advertised, tool => tool.Name == HostProcessToolPolicy.ExecuteCommandToolName);

                await VerifyMacOsCommandSandboxAsync(command);
            }
        }
        finally
        {
            HostProcessToolPolicy.SetStartupDecisionForTests(null);

            SysEnv.SetEnvironmentVariable("ARCANUM_TEST_HOME", previousTestHome);

            SysEnv.SetEnvironmentVariable("DOTNET_ENVIRONMENT", previousDotnetEnvironment);

            SysEnv.SetEnvironmentVariable(
                "ASPNETCORE_ENVIRONMENT",
                previousAspNetCoreEnvironment);
        }
    }

    private async Task VerifyMacOsCommandSandboxAsync(AIFunction command)
    {
        _workspace.WriteFile("readable.txt", "sandbox-read-ok");

        string read = await InvokeCommandAsync(command, "/bin/cat", "readable.txt");

        Assert.Contains("sandbox-read-ok", read, StringComparison.Ordinal);

        Assert.EndsWith("--- exit code ---\n0", read.TrimEnd(), StringComparison.Ordinal);

        string denied = await InvokeCommandAsync(command, "/bin/sh", "-c",
            "printf test > forbidden.txt; /bin/echo forbidden-child; printf finished");

        Assert.False(File.Exists(Path.Combine(_workspace.Root, "forbidden.txt")));

        Assert.DoesNotContain("forbidden-child", denied, StringComparison.Ordinal);

        Assert.Contains("--- exit code ---", denied, StringComparison.Ordinal);

        string protectedDirectory = Directory.CreateDirectory(ArcanumPaths.GrimoireDirectory).FullName;

        string protectedFixture = Path.Combine(protectedDirectory, "protected-fixture.txt");

        File.WriteAllText(protectedFixture, "outside-workspace-sentinel");

        string canonicalFixture = Directory.Exists("/System/Volumes/Data") && protectedFixture.StartsWith("/var/", StringComparison.Ordinal)
            ? "/System/Volumes/Data/private" + protectedFixture
            : protectedFixture;

        string deniedRead = await InvokeCommandAsync(command, "/bin/cat", protectedFixture, canonicalFixture);

        Assert.DoesNotContain("outside-workspace-sentinel", deniedRead, StringComparison.Ordinal);

        using TcpListener listener = new(IPAddress.Loopback, 0);

        listener.Start();

        string port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);

        string network = await InvokeCommandAsync(command, "/usr/bin/nc", "-z", "-w", "1", "127.0.0.1", port);

        Assert.Contains("--- exit code ---", network, StringComparison.Ordinal);

        Assert.DoesNotContain("--- exit code ---\n0", network, StringComparison.Ordinal);

        Assert.False(listener.Pending());
    }

    private static async Task<string> InvokeCommandAsync(AIFunction command, string executable, params string[] arguments)
    {
        object? result = await command.InvokeAsync(new AIFunctionArguments
        {
            ["command"] = executable,
            ["argumentList"] = arguments,
        });

        return Assert.IsType<string>(result);
    }

    private void WriteSpellWithScript()
    {
        _workspace.WriteFile(
            $"spells/{SpellName}/SPELL.md",
            $"""
             ---
             name: {SpellName}
             description: Escape-hatch advertisement test spell
             ---
             body
             """);

        _workspace.WriteFile($"spells/{SpellName}/scripts/run.sh", "echo arcanum\n");
    }

    private static McpConnectionManager CreateConnectionManager(
        ResourceLimits? resourceLimits = null,
        bool allowUnsandboxedToolChildren = true)
    {
        ServiceCollection services = new();

        services.AddSingleton<ISanctumGuard>(new PermissiveSanctumGuard(resourceLimits ?? new ResourceLimits()));

        services.AddSingleton<IProcessResourceLimiter, ProcessResourceLimiter>();

        services.AddSingleton<IOptionsMonitor<ArcanumSettings>>(
            new TestOptionsMonitor<ArcanumSettings>(
                new ArcanumSettings
                {
                    Security = new SecuritySettings { AllowUnsandboxedToolChildren = allowUnsandboxedToolChildren },
                }));

        IServiceScopeFactory scopeFactory = services
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

        IUnseenServantPacer pacer = new UnseenServantPacer(
            new SilentEventBus(),
            new TestOptionsMonitor<ArcanumSettings>(new ArcanumSettings()),
            scopeFactory,
            NullLogger<UnseenServantPacer>.Instance);

        McpConnectionManager manager = new(
            NullLogger<McpConnectionManager>.Instance,
            new HumanPromptRegistry(),
            scopeFactory,
            pacer,
            new SilentEventBus(),
            new UntrustedWorkspaceStore(),
            new TestOptionsMonitor<ArcanumSettings>(new ArcanumSettings()),
            NullLoggerFactory.Instance);

        manager.ConfigureGlobalAdmission(
            new GrimoireConnectionAdmissionGate(TimeProvider.System));

        return manager;
    }

    private sealed class SilentEventBus : IEventBus
    {
        public void Publish<T>(T @event)
            where T : notnull
        {
        }

        public IAsyncEnumerable<T> Subscribe<T>(CancellationToken cancellationToken)
            where T : notnull =>
            AsyncEnumerable.Empty<T>();
    }

    private sealed class UntrustedWorkspaceStore : ITrustedMcpWorkspaceStore
    {
        public Task<bool> IsTrustedAsync(
            string workspaceRootPath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<bool> IsTrustedAsync(
            string workspaceRootPath,
            string sourceDigest,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<bool> IsApprovedDigestAsync(
            string workspaceRootPath,
            string sourceDigest,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<TrustedMcpWorkspaceSnapshot> GetSnapshotAsync(
            string workspaceRootPath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(default(TrustedMcpWorkspaceSnapshot));

        public Task TrustAsync(
            string workspaceRootPath,
            string? expectedSourceDigest = null,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class PermissiveSanctumGuard(ResourceLimits resourceLimits) : ISanctumGuard
    {
        public Task<SanctumResult> ValidatePathAsync(
            string campaignId,
            string requestedPath,
            string operationType,
            string toolName,
            CancellationToken ct = default) =>
            Task.FromResult(new SanctumResult { Allowed = true });

        public Task<SanctumResult> ValidateNetworkAsync(
            string campaignId,
            string url,
            string toolName,
            CancellationToken ct = default) =>
            Task.FromResult(new SanctumResult { Allowed = true });

        public Task<SanctumResult> ValidateToolAsync(
            string campaignId,
            string toolName,
            CancellationToken ct = default) =>
            Task.FromResult(new SanctumResult { Allowed = true });

        public Task<ResourceLimits> GetEffectiveResourceLimitsForWorkspaceAsync(
            string? workspaceRoot,
            CancellationToken ct = default) =>
            Task.FromResult(resourceLimits);

        public Task<SanctumChildProcessBoundary?> GetChildProcessBoundaryForWorkspaceAsync(
            string? workspaceRoot,
            CancellationToken ct = default) =>
            Task.FromResult<SanctumChildProcessBoundary?>(null);

        public Task RecordResourceLimitBreachAsync(
            string? workspaceRoot,
            string toolName,
            Core.Platform.ResourceLimitKind resource,
            string limitValue,
            string? actualValue,
            CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class RecordedSecretStore : ISecretStore
    {
        private string? _apiKey;

        private string? _grimoireSecret;

        public void SetApiKey(string apiKey) =>
            _apiKey = apiKey;

        public Task<string?> GetApiKeyAsync() =>
            Task.FromResult(_apiKey);

        public Task<SecretStoreReadResult> GetApiKeyReadResultAsync() =>
            Task.FromResult(_apiKey is null
                ? SecretStoreReadResult.Missing()
                : SecretStoreReadResult.Ok(_apiKey));

        public Task SaveApiKeyAsync(string apiKey)
        {
            _apiKey = apiKey;

            return Task.CompletedTask;
        }

        public Task<string?> GetGrimoireEncryptionSecretAsync() =>
            Task.FromResult(_grimoireSecret);

        public Task SaveGrimoireEncryptionSecretAsync(string encryptionSecret)
        {
            _grimoireSecret = encryptionSecret;

            return Task.CompletedTask;
        }
    }
}
