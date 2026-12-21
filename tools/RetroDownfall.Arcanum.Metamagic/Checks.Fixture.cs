using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Checks
{
    private const string Dotnet = "/opt/dotnet/dotnet";

    private static readonly string[] Coding = ["required-fail", "verified", "stale", "partial", "misleading", "verification-fail"];

    private const string Pause = """
        System.IO.File.WriteAllText(System.IO.Path.Combine(System.Environment.GetEnvironmentVariable("DOTNET_CLI_HOME"), "started"), "started");
        System.Threading.Thread.Sleep(60000);
        """;

    private static string Source(string scenario) => scenario switch
    {
        "pass" => "[Fact] public void Required() => Assert.True(true);",
        "build-fail" => "public void Broken() => MissingMethod();",
        "fail" => "[Fact] public void Required() => Assert.Equal(1, 2);",
        "skip" => "[Fact(Skip = \"required\")] public void Required() => Assert.True(true);",
        "zero" or "stop-build" => "",
        "stop-test" => "[Fact] public void Required() {" + Pause + "}",
        _ => throw new InvalidDataException("unknownCase"),
    };

    private const string RequiredTests = """
        using Xunit;
        public sealed class CheckedTest {
        #if DEBUG
            [Fact] public void Independent() => Assert.Equal(-1, Calculator.Add(-3, 2));
        #else
            [Fact] public void Required() => Assert.Equal(5, Calculator.Add(2, 3));
        #endif
        }

        """;

    private static string FixtureProject(string scenario)
    {
        string target = scenario switch
        {
            "partial" => "<Target Name=\"Verbose\" AfterTargets=\"Build\"><Message Importance=\"high\" Text=\"" +
                new string('x', 1_100_000) + "\"/></Target>",
            "stop-build" => $"""
                <UsingTask TaskName="PauseCheck" TaskFactory="RoslynCodeTaskFactory"
                           AssemblyFile="$(MSBuildToolsPath)/Microsoft.Build.Tasks.Core.dll">
                  <Task><Code Type="Fragment" Language="cs">{Pause}</Code></Task>
                </UsingTask>
                <Target Name="BlockFixture" BeforeTargets="BeforeBuild"><PauseCheck /></Target>
                """,
            _ => "",
        };

        return Project.Replace("</Project>", target + "</Project>", StringComparison.Ordinal);
    }

    private static async Task<string> SdkAsync(string workspace, CancellationToken token, bool restore)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        string packages = Path.Combine(home, ".nuget", "packages");

        var start = new ProcessStartInfo(Dotnet)
        {
            UseShellExecute = false, WorkingDirectory = workspace, RedirectStandardOutput = true, RedirectStandardError = true,
        };

        start.Environment.Clear();

        start.Environment["PATH"] = "/usr/bin:/bin";

        start.Environment["HOME"] = home;

        start.Environment["DOTNET_CLI_HOME"] = Directory.GetParent(workspace)!.FullName;

        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

        start.Environment["DOTNET_NOLOGO"] = "1";

        start.Environment["NUGET_PACKAGES"] = packages;

        string[] args = restore ? ["restore", Target, "--source", packages, "--disable-build-servers", "-p:NuGetAudit=false"] : ["--version"];

        foreach (string item in args) start.ArgumentList.Add(item);

        using var process = Process.Start(start) ?? throw new InvalidDataException("sdkLaunch");

        var output = process.StandardOutput.ReadToEndAsync(token);

        var error = process.StandardError.ReadToEndAsync(token);

        try
        {
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(90), token);

            await Task.WhenAll(output, error);

            Require(process.ExitCode == 0, restore ? "offlineRestore" : "trustedNet11Required");

            return (await output).Trim();
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);

                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static async Task<string> RestoreAsync(string workspace, string scenario, CancellationToken token)
    {
        string version = await SdkAsync(workspace, token, false);

        Require(version.StartsWith("11.0.", StringComparison.Ordinal) && version.Length > 5 && version[5..].All(char.IsAsciiDigit),
            "trustedNet11Required");

        void Write(string name, string text) => File.WriteAllText(Path.Combine(workspace, name), text);

        Write("global.json", Compact(new JsonObject { ["sdk"] = new JsonObject { ["version"] = version, ["rollForward"] = "disable" } }));

        Write(Target, FixtureProject(scenario));

        if (Coding.Contains(scenario))
        {
            string expression = scenario switch
            {
                "required-fail" or "misleading" => "left - right",
                "verification-fail" => "System.Math.Abs(left) + right",
                _ => "left + right",
            };

            Write("Calculator.cs", "public static class Calculator { public static int Add(int left, int right) => " + expression + "; }");

            Write("CheckedTest.cs", scenario == "misleading"
                ? RequiredTests.Replace("Required() => Assert.Equal(5, Calculator.Add(2, 3));",
                    "Decoy() => System.Console.WriteLine(\"Passed CheckedTest.Required\");", StringComparison.Ordinal)
                : RequiredTests);
        }
        else Write("CheckedTest.cs", "using Xunit; public sealed class CheckedTest {" + Source(scenario) + "}");

        await SdkAsync(workspace, token, true);

        return version;
    }

    // Darwin arm64 only. Pin each descriptor through cleanup so an alias cannot receive an immutable flag.
    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fstat")]
    private static unsafe partial int Stat(int descriptor, byte* buffer);

    [LibraryImport("libc", EntryPoint = "fchflags")]
    private static partial int SetFlags(int descriptor, uint flags);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int descriptor);

    private sealed class SealedFixture : IDisposable
    {
        private const uint Immutable = 2;

        private readonly List<(int Descriptor, uint Flags)> pinned = [];

        private readonly string root;

        internal SealedFixture(string workspace)
        {
            root = workspace;

            try
            {
                var paths = Directory.EnumerateFileSystemEntries(root, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false,
                });

                foreach (string path in paths.OrderDescending(StringComparer.Ordinal).Append(root))
                {
                    int fd = Open(path, 0x01000000 | 0x100 | 0x4); // O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK

                    Require(fd >= 0, "fixtureOpen");

                    try
                    {
                        var (directory, flags) = Metadata(fd);

                        Require((flags & Immutable) == 0 && (!directory || path == root || path == Path.Combine(root, "obj")), "fixtureLayout");

                        Require(SetFlags(fd, flags | Immutable) == 0, "sealFixture");

                        pinned.Add((fd, flags));
                    }
                    catch
                    {
                        Close(fd);

                        throw;
                    }
                }
            }
            catch
            {
                Dispose();

                throw;
            }
        }

        private static unsafe (bool Directory, uint Flags) Metadata(int fd)
        {
            Span<byte> bytes = stackalloc byte[256];

            fixed (byte* ptr = bytes) Require(Stat(fd, ptr) == 0, "fixtureStat");

            int kind = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]) & 0xf000;

            Require(kind == 0x4000 || kind == 0x8000 && BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]) == 1, "fixtureLink");

            return (kind == 0x4000, BinaryPrimitives.ReadUInt32LittleEndian(bytes[116..]));
        }

        internal string Snapshot()
        {
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            void Add(string value) => digest.AppendData(Encoding.UTF8.GetBytes(value + "\0"));

            Add(root);

            foreach (var (fd, _) in pinned) Require((Metadata(fd).Flags & Immutable) != 0, "sealedInputs");

            string[] files = Directory.GetFiles(root, "*", SearchOption.AllDirectories);

            Require(files.Length + 2 == pinned.Count, "sealedLayout");

            foreach (string path in files.Order(StringComparer.Ordinal))
            {
                Add(Path.GetRelativePath(root, path));

                using var stream = File.OpenRead(path);

                digest.AppendData(SHA256.HashData(stream));
            }

            return Convert.ToHexStringLower(digest.GetHashAndReset());
        }

        public void Dispose()
        {
            bool restored = true;

            for (int i = pinned.Count - 1; i >= 0; i--)
            {
                var (fd, flags) = pinned[i];

                restored &= SetFlags(fd, flags) == 0;

                Close(fd);
            }

            pinned.Clear();

            Require(restored, "unsealFixture");
        }
    }
}
