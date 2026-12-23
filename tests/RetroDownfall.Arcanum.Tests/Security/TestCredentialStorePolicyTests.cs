using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using RetroDownfall.Arcanum.Infrastructure.DependencyInjection;
using RetroDownfall.Arcanum.Infrastructure.InstallationReset;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Secrets.Security;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Security;

[Collection("ProcessEnvironment")]
public sealed class TestCredentialStorePolicyTests
{
    private const string OptInVariable = "ARCANUM_TEST_IN_MEMORY_CREDENTIALS";

    private const string TestingEnvironment = "Testing";

    private const string DotnetEnvironmentVariable = "DOTNET_ENVIRONMENT";

    private const string AspNetCoreEnvironmentVariable = "ASPNETCORE_ENVIRONMENT";

    [Fact]
    public async Task Only_the_Mac_host_uses_the_startup_policy_and_it_ends_at_readiness()
    {
        string? optIn = global::System.Environment.GetEnvironmentVariable(OptInVariable);

        try
        {
            global::System.Environment.SetEnvironmentVariable(OptInVariable, null);

            HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(null);

            builder.Services.AddArcanumSecretStore();

            using IHost host = builder.Build();

            OsCredentialStore credentials = Assert.IsType<OsCredentialStore>(
                host.Services.GetRequiredService<IOsCredentialStore>());

            Assert.Equal(OperatingSystem.IsMacOS(), credentials.IsMacOsHostStarting);

            Assert.False(Assert.IsType<OsCredentialStore>(
                TestCredentialStorePolicy.CreateForCurrentProcess()).IsMacOsHostStarting);

            await host.StartAsync();

            Assert.False(credentials.IsMacOsHostStarting);

            await host.StopAsync();
        }
        finally
        {
            global::System.Environment.SetEnvironmentVariable(OptInVariable, optIn);
        }
    }

    [Fact]
    public async Task Api_test_factory_restores_the_in_memory_credential_opt_in()
    {
        string? originalOptIn =
            global::System.Environment.GetEnvironmentVariable(OptInVariable);

        try
        {
            global::System.Environment.SetEnvironmentVariable(
                OptInVariable,
                "pre-existing-test-value");

            await using (ArcanumWebApplicationFactory factory = new())
            {
                Assert.Equal(
                    "1",
                    global::System.Environment.GetEnvironmentVariable(OptInVariable));
            }

            Assert.Equal(
                "pre-existing-test-value",
                global::System.Environment.GetEnvironmentVariable(OptInVariable));
        }
        finally
        {
            global::System.Environment.SetEnvironmentVariable(OptInVariable, originalOptIn);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void In_memory_store_requires_every_test_isolation_gate(
        bool testingEnvironment,
        bool isolatedHome,
        bool exactOptIn)
    {
        string testHome = CreateTestHome();

        try
        {
            if (exactOptIn && (!testingEnvironment || !isolatedHome))
            {
                AssertRejected(() => ResolveCredentialStore(
                    testingEnvironment ? TestingEnvironment : Environments.Production,
                    isolatedHome ? testHome : null,
                    "1"));

                return;
            }

            Type selectedType = ResolveCredentialStoreType(
                testingEnvironment ? TestingEnvironment : Environments.Production,
                isolatedHome ? testHome : null,
                exactOptIn ? "1" : "true");

            Type expectedType = testingEnvironment && isolatedHome && exactOptIn
                ? typeof(InMemoryOsCredentialStore)
                : typeof(OsCredentialStore);

            Assert.Equal(expectedType, selectedType);
        }
        finally
        {
            Directory.Delete(testHome, recursive: true);
        }
    }

    [Theory]
    [InlineData("testing", "1")]
    [InlineData("Testing ", "1")]
    [InlineData("Testing", "true")]
    [InlineData("Testing", " 1")]
    public void Gate_values_are_exact(string environmentName, string optIn)
    {
        string testHome = CreateTestHome();

        try
        {
            if (optIn == "1")
            {
                AssertRejected(() => ResolveCredentialStore(environmentName, testHome, optIn));

                return;
            }

            Type selectedType = ResolveCredentialStoreType(environmentName, testHome, optIn);

            Assert.Equal(typeof(OsCredentialStore), selectedType);
        }
        finally
        {
            Directory.Delete(testHome, recursive: true);
        }
    }

    [Fact]
    public void Test_home_must_be_an_existing_isolated_child_of_the_test_temp_root()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), "arcanum-tests");
        string missingHome = Path.Combine(testRoot, $"missing-{Guid.NewGuid():N}");
        string outsideHome = Path.Combine(Path.GetTempPath(), $"arcanum-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideHome);

        try
        {
            AssertRejected(() => ResolveCredentialStore(TestingEnvironment, testRoot, "1"));

            AssertRejected(() => ResolveCredentialStore(TestingEnvironment, missingHome, "1"));

            AssertRejected(() => ResolveCredentialStore(TestingEnvironment, outsideHome, "1"));
        }
        finally
        {
            Directory.Delete(outsideHome, recursive: true);
        }
    }

    [Fact]
    public void In_memory_store_never_persists_credential_plaintext()
    {
        string testHome = CreateTestHome();

        try
        {
            IOsCredentialStore store = ResolveCredentialStore(
                TestingEnvironment,
                testHome,
                "1");

            const string secret = "published-smoke-secret";

            Assert.Equal(
                OsCredentialStoreStatus.Ok,
                store.Set("arcanum-test", "smoke", secret).Status);

            Assert.Empty(Directory.EnumerateFiles(testHome, "*", SearchOption.AllDirectories));
        }
        finally
        {
            Directory.Delete(testHome, recursive: true);
        }
    }

    [Fact]
    public void Pre_di_startup_probe_honors_the_same_isolated_test_credential_boundary()
    {
        string testHome = CreateTestHome();
        string? originalTestHome = global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_HOME");
        string? originalOptIn = global::System.Environment.GetEnvironmentVariable(OptInVariable);
        string? originalDotnetEnvironment = global::System.Environment.GetEnvironmentVariable(
            DotnetEnvironmentVariable);
        string? originalAspNetCoreEnvironment = global::System.Environment.GetEnvironmentVariable(
            AspNetCoreEnvironmentVariable);

        try
        {
            global::System.Environment.SetEnvironmentVariable("ARCANUM_TEST_HOME", testHome);
            global::System.Environment.SetEnvironmentVariable(OptInVariable, "1");
            global::System.Environment.SetEnvironmentVariable(
                DotnetEnvironmentVariable,
                TestingEnvironment);
            global::System.Environment.SetEnvironmentVariable(
                AspNetCoreEnvironmentVariable,
                TestingEnvironment);

            InstallationStartupProbe probe = InstallationStartupProbe.CreateDefault();

            Assert.IsType<InMemoryOsCredentialStore>(probe.CredentialStore);
        }
        finally
        {
            global::System.Environment.SetEnvironmentVariable("ARCANUM_TEST_HOME", originalTestHome);
            global::System.Environment.SetEnvironmentVariable(OptInVariable, originalOptIn);
            global::System.Environment.SetEnvironmentVariable(
                DotnetEnvironmentVariable,
                originalDotnetEnvironment);
            global::System.Environment.SetEnvironmentVariable(
                AspNetCoreEnvironmentVariable,
                originalAspNetCoreEnvironment);
            Directory.Delete(testHome, recursive: true);
        }
    }

    [Theory]
    [InlineData("Testing", null)]
    [InlineData(null, "Testing")]
    [InlineData("Testing", "Production")]
    [InlineData("Production", "Testing")]
    public void Pre_di_test_credential_boundary_requires_matching_explicit_environments(
        string? dotnetEnvironment,
        string? aspNetCoreEnvironment)
    {
        string testHome = CreateTestHome();
        string? originalTestHome = global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_HOME");
        string? originalOptIn = global::System.Environment.GetEnvironmentVariable(OptInVariable);
        string? originalDotnetEnvironment = global::System.Environment.GetEnvironmentVariable(
            DotnetEnvironmentVariable);
        string? originalAspNetCoreEnvironment = global::System.Environment.GetEnvironmentVariable(
            AspNetCoreEnvironmentVariable);

        try
        {
            global::System.Environment.SetEnvironmentVariable("ARCANUM_TEST_HOME", testHome);
            global::System.Environment.SetEnvironmentVariable(OptInVariable, "1");
            global::System.Environment.SetEnvironmentVariable(
                DotnetEnvironmentVariable,
                dotnetEnvironment);
            global::System.Environment.SetEnvironmentVariable(
                AspNetCoreEnvironmentVariable,
                aspNetCoreEnvironment);

            AssertRejected(() => InstallationStartupProbe.CreateDefault());
        }
        finally
        {
            global::System.Environment.SetEnvironmentVariable("ARCANUM_TEST_HOME", originalTestHome);
            global::System.Environment.SetEnvironmentVariable(OptInVariable, originalOptIn);
            global::System.Environment.SetEnvironmentVariable(
                DotnetEnvironmentVariable,
                originalDotnetEnvironment);
            global::System.Environment.SetEnvironmentVariable(
                AspNetCoreEnvironmentVariable,
                originalAspNetCoreEnvironment);
            Directory.Delete(testHome, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, "Testing", "Testing", true, true, true)]
    [InlineData(null, "Testing", null, true, true, false)]
    [InlineData(null, null, "Testing", true, true, false)]
    [InlineData(null, "Testing", "Production", true, true, false)]
    [InlineData(null, "Production", "Testing", true, true, false)]
    [InlineData(null, "Production", "Production", true, true, false)]
    [InlineData(null, "Testing", "Testing", false, true, false)]
    [InlineData(null, "Testing", "Testing", true, false, false)]
    [InlineData("Production", "Testing", "Testing", true, true, false)]
    [InlineData("", "Testing", "Testing", true, true, false)]
    [InlineData("Testing", "Production", "Production", true, true, true)]
    public void Client_mutation_di_uses_the_host_environment_or_the_strict_process_boundary(
        string? hostEnvironment,
        string? dotnetEnvironment,
        string? aspNetCoreEnvironment,
        bool exactOptIn,
        bool isolatedHome,
        bool expectedInMemory)
    {
        string testHome = CreateTestHome();

        Dictionary<string, string?> desired = new()
        {
            ["ARCANUM_TEST_HOME"] = isolatedHome ? testHome : Path.GetTempPath(),
            [OptInVariable] = exactOptIn ? "1" : null,
            [DotnetEnvironmentVariable] = dotnetEnvironment,
            [AspNetCoreEnvironmentVariable] = aspNetCoreEnvironment,
        };

        Dictionary<string, string?> original = desired.Keys.ToDictionary(
            key => key,
            global::System.Environment.GetEnvironmentVariable);

        try
        {
            foreach ((string key, string? value) in desired)
            {
                global::System.Environment.SetEnvironmentVariable(key, value);
            }

            ServiceCollection services = new();

            if (hostEnvironment is not null)
            {
                services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(hostEnvironment));
            }

            services.AddArcanumClientMutationCoordination();

            using ServiceProvider provider = services.BuildServiceProvider();

            if (exactOptIn && !expectedInMemory)
            {
                AssertRejected(() => provider.GetRequiredService<IOsCredentialStore>());

                return;
            }

            IOsCredentialStore credentials = provider.GetRequiredService<IOsCredentialStore>();

            if (!expectedInMemory)
            {
                // Selection alone is observed: never probe or read the real OS backend.
                Assert.IsType<OsCredentialStore>(credentials);

                return;
            }

            InMemoryOsCredentialStore memory = Assert.IsType<InMemoryOsCredentialStore>(credentials);

            InstallationStartupProbe startup = Assert.IsType<InstallationStartupProbe>(
                provider.GetRequiredService<Core.DataLifecycle.IInstallationStartupProbe>());

            Assert.Same(memory, startup.CredentialStore);

            Assert.Equal(OsCredentialStoreStatus.NotFound, memory.ProbePresence("synthetic", "missing"));

            Assert.Empty(Directory.EnumerateFiles(testHome, "*", SearchOption.AllDirectories));
        }
        finally
        {
            foreach ((string key, string? value) in original)
            {
                global::System.Environment.SetEnvironmentVariable(key, value);
            }

            Directory.Delete(testHome, recursive: true);
        }
    }

    private static void AssertRejected(Action resolve)
    {
        InvalidTestCredentialIsolationException rejection = Assert.Throws<InvalidTestCredentialIsolationException>(resolve);

        Assert.Contains("ARCANUM_TEST_HOME", rejection.Message, StringComparison.Ordinal);

        Assert.Contains("arcanum-tests", rejection.Message, StringComparison.Ordinal);
    }

    private static Type ResolveCredentialStoreType(
        string environmentName,
        string? testHome,
        string? optIn) =>
        ResolveCredentialStore(environmentName, testHome, optIn).GetType();

    private static IOsCredentialStore ResolveCredentialStore(
        string environmentName,
        string? testHome,
        string? optIn)
    {
        string? originalTestHome = global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_HOME");
        string? originalOptIn = global::System.Environment.GetEnvironmentVariable(OptInVariable);

        try
        {
            global::System.Environment.SetEnvironmentVariable("ARCANUM_TEST_HOME", testHome);
            global::System.Environment.SetEnvironmentVariable(OptInVariable, optIn);

            ServiceCollection services = new();
            services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(environmentName));
            services.AddArcanumSecretStore();

            using ServiceProvider provider = services.BuildServiceProvider();

            return provider.GetRequiredService<IOsCredentialStore>();
        }
        finally
        {
            global::System.Environment.SetEnvironmentVariable("ARCANUM_TEST_HOME", originalTestHome);
            global::System.Environment.SetEnvironmentVariable(OptInVariable, originalOptIn);
        }
    }

    private static string CreateTestHome()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "arcanum-tests",
            $"credential-policy-{Guid.NewGuid():N}");

        Directory.CreateDirectory(path);

        return path;
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "ArcanumCredentialPolicyTests";

        public string ContentRootPath { get; set; } = Path.GetTempPath();

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
