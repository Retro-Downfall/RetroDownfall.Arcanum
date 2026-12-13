using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence.Tools;
using RetroDownfall.Arcanum.Infrastructure.ProcessExecution;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Tests.Fixtures;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Process;

/// <summary>
/// Filesystem jail acceptance under macOS-ARM beta posture: Seatbelt outside/symlink denial,
/// access classes, Linux fail-closed, Windows broker-capability fail-closed / Sanctum deny.
/// Runtime macOS cases require a host where sandbox-exec can apply (not a nested agent sandbox).
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class ChildProcessFilesystemJailTests : IDisposable
{
    private string _workspace;

    private string _outsideDir;

    private readonly string _scriptsRoot;

    public ChildProcessFilesystemJailTests()
    {
        _workspace = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "arcanum-fsjail-ws-" + Guid.NewGuid().ToString("N"))).FullName;

        _workspace = ResolveDir(_workspace);

        _outsideDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "arcanum-fsjail-out-" + Guid.NewGuid().ToString("N"))).FullName;

        _outsideDir = ResolveDir(_outsideDir);

        _scriptsRoot = Path.Combine(_workspace, "spell", "scripts");

        Directory.CreateDirectory(_scriptsRoot);

        File.WriteAllText(Path.Combine(_workspace, "inside.txt"), "workspace-ok");

        File.WriteAllText(Path.Combine(_outsideDir, "secret.txt"), "outside-secret");
    }

    public void Dispose()
    {
        TryDelete(_workspace);

        TryDelete(_outsideDir);
    }

    [Fact]
    public void Confined_stdio_can_read_uname_without_access_to_other_processes()
    {
        string worker = MacOsSandboxExecProfileBuilder.Build([], [], _outsideDir, confineProcessInformation: true);

        string server = MacOsSandboxExecProfileBuilder.Build([], [], _outsideDir,
            confineProcessInformation: true, allowUname: true);

        foreach (string name in new[] { "kern.ostype", "kern.hostname", "kern.osrelease", "kern.version", "hw.machine" })
        {
            Assert.DoesNotContain($"(sysctl-name \"{name}\")", worker);

            Assert.Contains($"(sysctl-name \"{name}\")", server);
        }

        Assert.DoesNotContain("(allow sysctl*)", server);

        Assert.DoesNotContain("(sysctl-name \"kern.procargs2\")", server);

        Assert.Contains(MacOsSandboxExecProfileBuilder.OtherProcessInformationDenialRule, server);
    }

    [Fact]
    public void MacOsProfile_DoesNotGrantWholeVolumeRead()
    {
        const string workspace = "/Users/arcanum-test/workspace";

        const string temp = "/private/tmp/arcanum-sb-test-invocation";

        string profile = MacOsSandboxExecProfileBuilder.Build(
            [workspace],
            ["/usr", "/bin", "/System"],
            temp);

        Assert.False(
            MacOsSandboxExecProfileBuilder.ContainsWholeVolumeOrBroadTempFootgun(profile),
            profile);

        Assert.DoesNotContain("(subpath \"/\")", profile, StringComparison.Ordinal);

        Assert.DoesNotContain("(literal \"/\")", profile, StringComparison.Ordinal);

        Assert.DoesNotContain("(subpath \"/tmp\")", profile, StringComparison.Ordinal);

        Assert.Contains("(allow network*)", profile, StringComparison.Ordinal);

        Assert.Contains(temp, profile, StringComparison.Ordinal);

        Assert.DoesNotContain(
            "(allow file-write-create (vnode-type SOCKET))",
            profile,
            StringComparison.Ordinal);

        Assert.Contains(
            $"(allow file-write-create (vnode-type SOCKET) (subpath \"{temp}\"))",
            profile,
            StringComparison.Ordinal);
        Assert.DoesNotContain("(allow mach*)", profile, StringComparison.Ordinal);
        Assert.DoesNotContain("(allow ipc*)", profile, StringComparison.Ordinal);
        Assert.Contains("(deny appleevent-send)", profile, StringComparison.Ordinal);
        Assert.Contains("/usr/bin/open", profile, StringComparison.Ordinal);
        Assert.Contains("/usr/bin/osascript", profile, StringComparison.Ordinal);
        Assert.Contains("/usr/bin/automator", profile, StringComparison.Ordinal);
        Assert.Contains("/usr/bin/shortcuts", profile, StringComparison.Ordinal);
        Assert.Contains("/bin/launchctl", profile, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() =>
            MacOsSandboxExecProfileBuilder.Build([workspace], ["/"], temp));
        Assert.Throws<InvalidOperationException>(() =>
            MacOsSandboxExecProfileBuilder.AssertNoLaunchBrokerFootguns(
                """
                (version 1)
                (deny default)
                (deny appleevent-send)
                (allow file-read*
                  (literal "/usr/bin/open")
                  (literal "/usr/bin/osascript")
                  (literal "/usr/bin/automator")
                  (literal "/usr/bin/shortcuts")
                  (literal "/bin/launchctl"))
                """));
    }

    [Fact]
    public void Profile_scopes_signal_to_the_sandbox()
    {
        string profile = MacOsSandboxExecProfileBuilder.Build(
            ["/Users/arcanum-test/workspace"],
            ["/usr", "/bin", "/System"],
            "/private/tmp/arcanum-sb-test-invocation");

        // A bare (allow signal) lets a model-directed child signal any process the operator owns, so a
        // jailed `kill` or `pkill` reaches the operator's editor, terminal and browser. The runner kills
        // descendants from outside the sandbox, which no sandbox rule governs, so nothing needs the
        // unrestricted grant.
        Assert.DoesNotContain("(allow signal)", profile, StringComparison.Ordinal);

        Assert.Contains("(allow signal (target self))", profile, StringComparison.Ordinal);

        Assert.Contains("(allow signal (target same-sandbox))", profile, StringComparison.Ordinal);
    }

    [Fact]
    public void Profile_keeps_network_and_sockets_unless_denial_is_requested()
    {
        // Every model-directed tool child keeps today's posture: the jail is filesystem-only.
        string profile = MacOsSandboxExecProfileBuilder.Build(
            ["/Users/arcanum-test/workspace"],
            ["/usr", "/bin", "/System"],
            "/private/tmp/arcanum-sb-test-invocation");

        Assert.Contains("(allow network*)", profile, StringComparison.Ordinal);

        Assert.Contains("(allow system-socket)", profile, StringComparison.Ordinal);

        Assert.DoesNotContain("(deny network*)", profile, StringComparison.Ordinal);

        Assert.DoesNotContain("(deny system-socket)", profile, StringComparison.Ordinal);
    }

    [Fact]
    public void Profile_with_network_denial_grants_no_network_or_socket_and_denies_both_last()
    {
        // A document worker parses hostile bytes and must have no way to reach anything: no network
        // operation and no socket of any domain. Deny-by-default already refuses both; the explicit
        // denials close the profile so no allow form can follow them.
        string profile = MacOsSandboxExecProfileBuilder.Build(
            [],
            ["/Applications/Arcanum"],
            "/private/tmp/arcanum-sb-test-invocation",
            denyNetwork: true);

        Assert.DoesNotContain("(allow network", profile, StringComparison.Ordinal);

        Assert.DoesNotContain("(allow system-socket", profile, StringComparison.Ordinal);

        Assert.EndsWith(
            "(deny network*)\n(deny system-socket)\n",
            profile.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);

        Assert.False(
            MacOsSandboxExecProfileBuilder.ContainsWholeVolumeOrBroadTempFootgun(profile),
            profile);
    }

    [Fact]
    public void Profile_with_fork_denial_denies_process_fork_last_and_still_lets_the_launch_exec()
    {
        // A document worker is one process: it never forks, so its profile refuses fork, vfork and posix_spawn. The
        // launch chain inside the jail only execs (sandbox-exec, the limit prelude, the target), so process* stays.
        string profile = MacOsSandboxExecProfileBuilder.Build(
            [],
            ["/Applications/Arcanum"],
            "/private/tmp/arcanum-sb-test-invocation",
            denyNetwork: true,
            denyProcessFork: true);

        Assert.Contains("(allow process*)", profile, StringComparison.Ordinal);

        Assert.EndsWith(
            "(deny network*)\n(deny system-socket)\n(deny process-fork)\n",
            profile.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Profile_without_fork_denial_never_mentions_process_fork()
    {
        // Every other jailed child (execute_command, run_script, workspace_check) forks its own tools.
        foreach (bool denyNetwork in new[] { false, true })
        {
            string profile = MacOsSandboxExecProfileBuilder.Build(
                ["/Users/arcanum-test/workspace"],
                ["/usr", "/bin", "/System"],
                "/private/tmp/arcanum-sb-test-invocation",
                denyNetwork: denyNetwork);

            Assert.DoesNotContain("process-fork", profile, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Profile_confined_to_its_roots_lists_and_stats_nothing_beyond_them_and_their_ancestors()
    {
        // A document worker's output reaches model context, so a listing it makes must not be able to carry the names,
        // sizes and owners of the operator's files out. The confined profile drops the grants that read every directory
        // and every file's metadata, and adds back only what path resolution and process start need.
        string profile = MacOsSandboxExecProfileBuilder.Build(
            [],
            ["/Applications/Arcanum/bin"],
            "/private/tmp/arcanum-sb-test-invocation",
            denyNetwork: true,
            confineMetadataToRoots: true);

        string[] lines = profile.ReplaceLineEndings("\n").Split('\n');

        Assert.DoesNotContain("(allow file-read-metadata)", lines);

        Assert.DoesNotContain("(allow file-read* (vnode-type DIRECTORY))", lines);

        Assert.Contains(MacOsSandboxExecProfileBuilder.RootDirectoryEntryRule, lines);

        // The ancestors of a root, for path resolution: metadata of the exact directory, never what is beneath it.
        foreach (string ancestor in new[] { "/Applications", "/Applications/Arcanum", "/private/tmp", "/private", "/private/var", "/var", "/System/Volumes" })
        {
            Assert.Contains($"  (literal \"{ancestor}\")", lines);
        }

        Assert.DoesNotContain(lines, static line => line.Contains("\"/Users", StringComparison.Ordinal));

        Assert.DoesNotContain("(subpath \"/Applications\")", profile, StringComparison.Ordinal);

        Assert.False(MacOsSandboxExecProfileBuilder.ContainsWholeVolumeOrBroadTempFootgun(profile), profile);
    }

    [Fact]
    public void Profile_confined_to_its_roots_denies_recovering_a_path_from_an_object_id_and_a_profile_not_confined_does_not()
    {
        // No file operation mediates fsgetpath or fsgetpath_ext: given a volume id and any object id they return the path of
        // any file on the volume, which would carry the operator's file names out through a listing the confinement refused.
        // Only the syscall-unix operation governs them, so the confined profile denies both calls by number, last.
        const string denial = "(deny syscall-unix (syscall-number SYS_fsgetpath SYS_fsgetpath_ext))";

        string confined = MacOsSandboxExecProfileBuilder.Build(
            [],
            ["/Applications/Arcanum/bin"],
            "/private/tmp/arcanum-sb-test-invocation",
            denyNetwork: true,
            denyProcessFork: true,
            confineMetadataToRoots: true,
            denyFileWrites: true);

        string[] lines = confined.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(denial, lines[^1]);

        Assert.Single(lines, static line => line.Contains("syscall-unix", StringComparison.Ordinal));

        // Every other profile keeps today's bytes, since a build tool or a model-directed command may resolve paths by id.
        foreach (bool denyNetwork in new[] { false, true })
        {
            string unconfined = MacOsSandboxExecProfileBuilder.Build(
                ["/Users/arcanum-test/workspace"],
                ["/usr", "/bin", "/System"],
                "/private/tmp/arcanum-sb-test-invocation",
                denyNetwork: denyNetwork,
                denyProcessFork: denyNetwork);

            Assert.DoesNotContain("syscall-unix", unconfined, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Profile_not_confined_keeps_its_global_metadata_and_directory_grants()
    {
        string profile = MacOsSandboxExecProfileBuilder.Build(
            ["/Users/arcanum-test/workspace"],
            ["/usr", "/bin", "/System"],
            "/private/tmp/arcanum-sb-test-invocation");

        string[] lines = profile.ReplaceLineEndings("\n").Split('\n');

        Assert.Contains("(allow file-read-metadata)", lines);

        Assert.Contains("(allow file-read* (vnode-type DIRECTORY))", lines);

        Assert.DoesNotContain(MacOsSandboxExecProfileBuilder.RootDirectoryEntryRule, profile, StringComparison.Ordinal);
    }

    [Fact]
    public void Whole_volume_guard_admits_the_root_directory_entry_rule_and_no_other_literal_root()
    {
        MacOsSandboxExecProfileBuilder.AssertNoWholeVolumeFootguns(MacOsSandboxExecProfileBuilder.RootDirectoryEntryRule + "\n");

        Assert.False(MacOsSandboxExecProfileBuilder.ContainsWholeVolumeOrBroadTempFootgun(MacOsSandboxExecProfileBuilder.RootDirectoryEntryRule + "\n"));

        foreach (string footgun in new[]
        {
            "(allow file-read* (literal \"/\"))",
            "(allow file-read-data (literal \"/\"))",
            "(allow file-write* (literal \"/\"))",
            MacOsSandboxExecProfileBuilder.RootDirectoryEntryRule + "\n(allow file-read* (literal \"/\"))",
        })
        {
            Assert.Throws<InvalidOperationException>(() => MacOsSandboxExecProfileBuilder.AssertNoWholeVolumeFootguns(footgun));

            Assert.True(MacOsSandboxExecProfileBuilder.ContainsWholeVolumeOrBroadTempFootgun(footgun), footgun);
        }
    }

    [Fact]
    public void Profile_that_denies_file_writes_lets_the_child_open_only_dev_null_for_writing()
    {
        // A document worker writes no file, and a per-file size cap does not bound how many it could create, so its
        // profile grants no write at all: not its private temp directory (still readable, and created and removed by the
        // host), not a socket in it, no clone or link, and of the devices only /dev/null.
        const string temp = "/private/tmp/arcanum-sb-test-invocation";

        string profile = MacOsSandboxExecProfileBuilder.Build(
            [],
            ["/Applications/Arcanum/bin"],
            temp,
            denyNetwork: true,
            denyProcessFork: true,
            confineMetadataToRoots: true,
            denyFileWrites: true);

        string[] lines = profile.ReplaceLineEndings("\n").Split('\n');

        Assert.Contains("(allow file-write-data (literal \"/dev/null\"))", lines);

        Assert.Single(lines, static line => line.Contains("file-write", StringComparison.Ordinal));

        Assert.DoesNotContain("(allow file-clone", profile, StringComparison.Ordinal);

        Assert.DoesNotContain("(allow file-link", profile, StringComparison.Ordinal);

        // The temp directory stays readable: the file-read* form, the only one that names it, still does.
        Assert.Contains($"  (subpath \"{temp}\"))", lines);

        Assert.Single(lines, line => line.Contains(temp + "\"", StringComparison.Ordinal));

        Assert.False(MacOsSandboxExecProfileBuilder.ContainsWholeVolumeOrBroadTempFootgun(profile), profile);
    }

    [Fact]
    public void Profile_without_write_denial_keeps_its_temp_device_socket_clone_and_link_grants()
    {
        // Every other jailed child (execute_command, run_script, workspace_check) writes its workspace, its temp
        // directory and its devices exactly as before.
        const string workspace = "/Users/arcanum-test/workspace";

        const string temp = "/private/tmp/arcanum-sb-test-invocation";

        foreach (bool denyNetwork in new[] { false, true })
        {
            string profile = MacOsSandboxExecProfileBuilder.Build(
                [workspace],
                ["/usr", "/bin", "/System"],
                temp,
                denyNetwork: denyNetwork).ReplaceLineEndings("\n");

            Assert.Contains($"(allow file-write*\n  (subpath \"{workspace}\")\n  (subpath \"{temp}\")\n  (subpath \"/dev\"))\n", profile, StringComparison.Ordinal);

            Assert.Contains($"(allow file-write-create (vnode-type SOCKET) (subpath \"{temp}\"))\n", profile, StringComparison.Ordinal);

            Assert.Contains($"(allow file-clone\n  (subpath \"{workspace}\")\n  (subpath \"{temp}\"))\n", profile, StringComparison.Ordinal);

            Assert.Contains($"(allow file-link\n  (subpath \"{workspace}\")\n  (subpath \"{temp}\"))\n", profile, StringComparison.Ordinal);

            Assert.DoesNotContain("(literal \"/dev/null\")", profile, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Profile_that_confines_process_information_reads_only_the_measured_sysctls_and_asks_about_no_other_process()
    {
        // A document worker's output reaches model context, and the user's other processes carry secrets in their argument
        // vectors and environments (an API key on a command line, in a shell's or the host's environment). The confined
        // profile reads no sysctl but the names the worker's runtime and its launch chain were measured to read, writes none,
        // and asks about no process but itself; the two denials are stated last, so no allow form can give either back.
        string profile = MacOsSandboxExecProfileBuilder.Build(
            [],
            ["/Applications/Arcanum/bin"],
            "/private/tmp/arcanum-sb-test-invocation",
            denyNetwork: true,
            denyProcessFork: true,
            confineMetadataToRoots: true,
            denyFileWrites: true,
            confineProcessInformation: true).ReplaceLineEndings("\n");

        string[] lines = profile.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.DoesNotContain("(allow sysctl*)", lines);

        Assert.Contains(
            "(allow sysctl-read\n"
            + "  (sysctl-name \"hw.memsize\")\n"
            + "  (sysctl-name \"hw.ncpu\")\n"
            + "  (sysctl-name \"hw.optional.AdvSIMD\")\n"
            + "  (sysctl-name \"hw.optional.arm.AdvSIMD\")\n"
            + "  (sysctl-name \"hw.optional.arm.FEAT_AES\")\n"
            + "  (sysctl-name \"hw.optional.arm.FEAT_DotProd\")\n"
            + "  (sysctl-name \"hw.optional.arm.FEAT_LRCPC\")\n"
            + "  (sysctl-name \"hw.optional.arm.FEAT_LRCPC2\")\n"
            + "  (sysctl-name \"hw.optional.arm.FEAT_LSE\")\n"
            + "  (sysctl-name \"hw.optional.arm.FEAT_RDM\")\n"
            + "  (sysctl-name \"hw.optional.arm.FEAT_SHA1\")\n"
            + "  (sysctl-name \"hw.optional.arm.FEAT_SHA256\")\n"
            + "  (sysctl-name \"hw.optional.armv8_1_atomics\")\n"
            + "  (sysctl-name \"hw.optional.armv8_crc32\")\n"
            + "  (sysctl-name \"hw.pagesize\")\n"
            + "  (sysctl-name \"hw.pagesize_compat\")\n"
            + "  (sysctl-name \"hw.perflevel0.l2cachesize\")\n"
            + "  (sysctl-name \"hw.perflevel0.l3cachesize\")\n"
            + "  (sysctl-name \"kern.bootargs\")\n"
            + "  (sysctl-name \"kern.iossupportversion\")\n"
            + "  (sysctl-name \"kern.memorystatus_level\")\n"
            + "  (sysctl-name \"kern.osproductversion\")\n"
            + "  (sysctl-name \"kern.osvariant_status\")\n"
            + "  (sysctl-name \"security.mac.lockdown_mode_state\")\n"
            + "  (sysctl-name \"vm.swapusage\"))\n",
            profile,
            StringComparison.Ordinal);

        Assert.Single(lines, static line => line.StartsWith("(allow sysctl", StringComparison.Ordinal));

        Assert.DoesNotContain(lines, static line => line.Contains("sysctl-name-prefix", StringComparison.Ordinal));

        // The shell that runs the limit prelude reads the host name, and runs without it: the machine's name stays out.
        Assert.DoesNotContain("kern.hostname", profile, StringComparison.Ordinal);

        Assert.Equal(
            [
                MacOsSandboxExecProfileBuilder.ObjectIdPathDenialRule,
                "(deny sysctl-write)",
                "(deny process-info* (require-not (target self)))",
            ],
            lines[^3..]);

        Assert.False(MacOsSandboxExecProfileBuilder.ContainsWholeVolumeOrBroadTempFootgun(profile), profile);
    }

    [Fact]
    public void Profile_not_confining_process_information_keeps_its_sysctl_grant_and_never_names_process_information()
    {
        // Every other profile keeps today's bytes: a build, a test runner or a model-directed command reads sysctls freely
        // and inspects the processes it starts.
        foreach ((bool denyNetwork, bool worker) in new[] { (false, false), (true, false), (true, true) })
        {
            string profile = MacOsSandboxExecProfileBuilder.Build(
                worker ? [] : ["/Users/arcanum-test/workspace"],
                ["/usr", "/bin", "/System"],
                "/private/tmp/arcanum-sb-test-invocation",
                denyNetwork: denyNetwork,
                denyProcessFork: denyNetwork,
                confineMetadataToRoots: worker,
                denyFileWrites: worker);

            Assert.Contains("(allow sysctl*)", profile.ReplaceLineEndings("\n").Split('\n'));

            Assert.DoesNotContain("sysctl-read", profile, StringComparison.Ordinal);

            Assert.DoesNotContain("sysctl-write", profile, StringComparison.Ordinal);

            Assert.DoesNotContain("process-info", profile, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_request_that_denies_file_writes_but_names_a_writable_root_is_refused_without_an_escape()
    {
        // The two contradict each other. The jail refuses before touching the start, and the operator escape, which would
        // run the child with no jail and so with every write, does not apply.
        ProcessStartInfo startInfo = new()
        {
            FileName = "/bin/echo",
            WorkingDirectory = _workspace,
            UseShellExecute = false,
        };

        startInfo.Environment["TMPDIR"] = "/operator/original-tmpdir";

        ChildProcessSandboxApplyResult apply = ChildProcessFilesystemJail.Apply(
            startInfo,
            new ChildProcessSandboxRequest
            {
                ReadWriteRoots = [_workspace],
                ReadExecuteRoots = [],
                AllowUnsandboxed = true,
                DenyFileWrites = true,
                ToolName = "comprehension-worker",
            },
            NullLogger.Instance);

        Assert.Equal(ChildProcessSandboxApplyStatus.Unavailable, apply.Status);

        Assert.Empty(apply.OwnedArtifactsToCleanup);

        Assert.Equal("/bin/echo", startInfo.FileName);

        Assert.Empty(startInfo.ArgumentList);

        Assert.Equal("/operator/original-tmpdir", startInfo.Environment["TMPDIR"]);
    }

    [SkippableFact]
    public void Windows_jail_that_denies_file_writes_grants_its_temp_directory_read_only()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The Windows broker prepare path only runs on Windows.");

        // The AppContainer reaches only what it is granted. Without write denial the run's temp directory is a read-write
        // root, as before; with it, the same directory is granted read-only and nothing is granted write.
        SandboxExecHelperPayload writable = PrepareWindowsBrokerPayload(denyFileWrites: false, out string writableTemp);

        Assert.Contains(writableTemp, writable.ReadWriteRoots);

        Assert.DoesNotContain(writableTemp, writable.ReadOnlyRoots);

        SandboxExecHelperPayload denied = PrepareWindowsBrokerPayload(denyFileWrites: true, out string deniedTemp);

        Assert.Empty(denied.ReadWriteRoots);

        Assert.Contains(deniedTemp, denied.ReadOnlyRoots);
    }

    [Fact]
    public async Task Network_denial_refuses_a_run_whose_jail_was_not_applied()
    {
        // Only an applied jail can take the network away (Seatbelt on macOS, a capability-free AppContainer
        // on Windows). The operator escape hatch runs the child with no jail at all, so a request that needs
        // the network gone must refuse it rather than start a child that still has it.
        string missing = Path.Combine(_workspace, "missing-" + Guid.NewGuid().ToString("N"));

        string ranMarker = Path.Combine(_outsideDir, "ran.txt");

        CappedChildProcessRunResult denied = await RunWithEscapedJailAsync(ranMarker, missing, denyNetwork: true);

        Assert.Equal(CappedChildProcessOutcome.FilesystemSandboxUnavailable, denied.Outcome);

        Assert.Equal(
            ChildProcessSandboxMessages.NetworkDenialRequiresAppliedSandbox,
            denied.FilesystemSandboxDenialMessage);

        Assert.False(File.Exists(ranMarker), "The child ran although its network could not be denied.");

        CappedChildProcessRunResult escaped = await RunWithEscapedJailAsync(ranMarker, missing, denyNetwork: false);

        Assert.Equal(CappedChildProcessOutcome.Completed, escaped.Outcome);

        Assert.True(File.Exists(ranMarker), "The escaped control run did not start its child.");
    }

    private static async Task<CappedChildProcessRunResult> RunWithEscapedJailAsync(
        string ranMarker,
        string missingRoot,
        bool denyNetwork)
    {
        ProcessStartInfo psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                ArgumentList = { "/c", "type nul > " + ranMarker },
            }
            : new ProcessStartInfo
            {
                FileName = "/bin/sh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "-c", ": > \"$1\"", "sh", ranMarker },
            };

        // Roots that do not exist leave the jail nothing to grant, so it is never applied and the escape
        // hatch takes over on every platform.
        ChildProcessSandboxRequest request = new()
        {
            ReadWriteRoots = [missingRoot],
            ReadExecuteRoots = [missingRoot],
            AllowUnsandboxed = true,
            DenyNetwork = denyNetwork,
            ToolName = "network-denial-probe",
        };

        return await CappedChildProcessRunner.RunAsync(
            psi,
            ChildProcessEnvironmentProfile.ToolExec,
            64 * 1024,
            TimeSpan.FromSeconds(60),
            resourceLimits: null,
            resourceLimiter: null,
            CancellationToken.None,
            request,
            NullLogger.Instance);
    }

    [Fact]
    public void Root_normalization_drops_every_root_that_is_neither_a_directory_nor_a_file()
    {
        // Every jail — the Seatbelt profile and the Windows broker payload — is built from this list.
        // A missing root is inert in a Seatbelt profile but makes the broker's grant throw, failing the
        // run with exit 73 and no output, so it is dropped on every platform rather than passed on.
        string missingDirectory = Path.Combine(_workspace, "missing-" + Guid.NewGuid().ToString("N"));
        string missingFile = Path.Combine(missingDirectory, "tool.txt");
        string file = Path.Combine(_workspace, "inside.txt");

        List<string> roots = ChildProcessFilesystemJail.NormalizeExistingRoots(
            [missingDirectory, _workspace, missingFile, _outsideDir, file, "   "]);

        // An existing file stands for its directory, which is already present, so it adds nothing.
        Assert.Equal([_workspace, _outsideDir], roots);
    }

    [SkippableFact]
    public void Prepare_failure_with_escape_hatch_leaves_environment_untouched()
    {
        Skip.IfNot(
            OperatingSystem.IsMacOS() && File.Exists("/usr/bin/sandbox-exec"),
            "The macOS prepare path creates the per-run temp directory before it can fail.");

        ProcessStartInfo startInfo = new()
        {
            FileName = "/bin/echo",
            WorkingDirectory = _workspace,
            UseShellExecute = false,
        };

        startInfo.Environment["TMPDIR"] = "/operator/original-tmpdir";

        startInfo.Environment["TEMP"] = "/operator/original-temp";

        _ = startInfo.Environment.Remove("TMP");

        // A whole-volume read-write root is the one thing the profile builder refuses, and it refuses
        // only after the runner has already pointed TMPDIR/TMP/TEMP at the per-run temp directory.
        ChildProcessSandboxRequest request = new()
        {
            ReadWriteRoots = ["/"],

            ReadExecuteRoots = [],

            AllowUnsandboxed = true,

            WindowsPathBoundaryRequired = false,

            ToolName = "execute_command",
        };

        ChildProcessSandboxApplyResult apply = ChildProcessFilesystemJail.Apply(
            startInfo,
            request,
            NullLogger.Instance);

        // The operator escape runs the child with no jail, and the failed prepare already deleted the
        // temp directory those variables named. The child must see the environment it would have had.
        Assert.Equal(ChildProcessSandboxApplyStatus.EscapedByOperator, apply.Status);

        Assert.Equal("/operator/original-tmpdir", startInfo.Environment["TMPDIR"]);

        Assert.Equal("/operator/original-temp", startInfo.Environment["TEMP"]);

        Assert.False(startInfo.Environment.ContainsKey("TMP"));
    }

    [SkippableFact]
    public void Windows_prepare_sets_only_required_variables_in_a_minimal_environment()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The Windows broker prepare path only runs on Windows.");

        string command = Path.Combine(global::System.Environment.SystemDirectory, "cmd.exe");

        string localAppData = global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData);

        string explicitLocalAppData = Path.Combine(_outsideDir, "configured-local-app-data");

        Assert.False(string.IsNullOrWhiteSpace(localAppData));

        using IDisposable brokerOverride = ChildProcessFilesystemJail.UseWindowsBrokerExecutableForTests(command);

        AssertPreparedEnvironment(configuredLocalAppData: null, localAppData);

        AssertPreparedEnvironment(explicitLocalAppData, explicitLocalAppData);

        void AssertPreparedEnvironment(string? configuredLocalAppData, string expectedLocalAppData)
        {
            ProcessStartInfo startInfo = new(command)
            {
                UseShellExecute = false,
                WorkingDirectory = _workspace,
            };

            startInfo.Environment.Clear();

            if (configuredLocalAppData is not null)
            {
                startInfo.Environment["LOCALAPPDATA"] = configuredLocalAppData;
            }

            ChildProcessSandboxRequest request = new()
            {
                ReadWriteRoots = [],
                ReadOnlyRoots = [_workspace],
                ReadExecuteRoots = [],
                RequireAppliedFilesystemJail = true,
                DenyFileWrites = true,
            };

            ChildProcessSandboxApplyResult apply = ChildProcessFilesystemJail.Apply(startInfo, request, NullLogger.Instance);

            try
            {
                Assert.Equal(ChildProcessSandboxApplyStatus.Applied, apply.Status);

                Assert.Equal(expectedLocalAppData, startInfo.Environment["LOCALAPPDATA"]);

                Assert.Equal(startInfo.WorkingDirectory, startInfo.Environment["TEMP"]);

                Assert.Equal(startInfo.WorkingDirectory, startInfo.Environment["TMP"]);

                Assert.Equal(3, startInfo.Environment.Count);
            }
            finally
            {
                Assert.True(ChildProcessFilesystemJail.CleanupTempPaths(apply.OwnedArtifactsToCleanup));
            }
        }
    }

    [SkippableFact]
    public void Windows_prepare_failure_with_escape_hatch_leaves_environment_untouched()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The Windows broker prepare path only runs on Windows.");

        ProcessStartInfo startInfo = new()
        {
            FileName = Path.Combine(global::System.Environment.SystemDirectory, "cmd.exe"),
            UseShellExecute = false,
        };

        startInfo.Environment.Remove("LOCALAPPDATA");

        startInfo.Environment["TMP"] = @"C:\operator\original-tmp";

        startInfo.Environment["TEMP"] = @"C:\operator\original-temp";

        ChildProcessSandboxRequest request = new()
        {
            ReadWriteRoots = [_workspace],

            ReadExecuteRoots = [],

            AllowUnsandboxed = true,

            ToolName = "execute_command",
        };

        // A broker executable that does not exist fails the prepare after TMP/TEMP were redirected to the
        // per-run temp directory (and the directory was deleted again in the catch).
        using IDisposable brokerOverride = ChildProcessFilesystemJail.UseWindowsBrokerExecutableForTests(
            Path.Combine(_outsideDir, "missing-broker.exe"));

        TestCapturingLogger<ChildProcessFilesystemJailTests> logger = new();

        ChildProcessSandboxApplyResult apply = ChildProcessFilesystemJail.Apply(
            startInfo,
            request,
            logger);

        Assert.Equal(ChildProcessSandboxApplyStatus.EscapedByOperator, apply.Status);

        // The escape is also what an early refusal produces — a workspace the AppContainer policy will not
        // accept is turned away before TMP/TEMP are touched — and then the assertions below hold for
        // nothing. The prepare failure's own log line is what shows the run got past the redirect and
        // into the catch that restores the entries.
        Assert.Contains(
            logger.Entries,
            entry => entry.Level == LogLevel.Error
                && entry.Message.Contains("Failed to prepare Windows AppContainer broker", StringComparison.Ordinal));

        Assert.Equal(@"C:\operator\original-tmp", startInfo.Environment["TMP"]);

        Assert.Equal(@"C:\operator\original-temp", startInfo.Environment["TEMP"]);

        Assert.False(startInfo.Environment.ContainsKey("LOCALAPPDATA"));
    }

    [SkippableFact]
    public async Task MacOsSandbox_DeniesSignalsToProcessesOutsideTheSandbox()
    {
        Skip.IfNot(
            OperatingSystem.IsMacOS() && IsMacOsSandboxExecRunnable(),
            "Seatbelt signal scoping requires a host where sandbox-exec can apply a profile.");

        using global::System.Diagnostics.Process outsider = new();

        outsider.StartInfo = new ProcessStartInfo("/bin/sleep", "60")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        _ = outsider.Start();

        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = "/bin/sh",

                UseShellExecute = false,

                RedirectStandardOutput = true,

                RedirectStandardError = true,

                CreateNoWindow = true,

                WorkingDirectory = _workspace,
            };

            // Signal 0 only asks whether the signal would be permitted. The jailed child may signal
            // its own descendant (a build tool stopping a worker) but not a process outside the jail.
            psi.ArgumentList.Add("-c");

            psi.ArgumentList.Add(
                "sleep 30 & own=$!; "
                + "if kill -0 \"$own\" 2>/dev/null; then echo own-ok; else echo own-denied; fi; "
                + $"if kill -0 {outsider.Id} 2>/dev/null; then echo outside-ok; else echo outside-denied; fi; "
                + "kill \"$own\" 2>/dev/null");

            ChildProcessSandboxRequest request = ChildProcessSandboxRoots.ForExecuteCommand(
                _workspace,
                sanctumAllowedPaths: null,
                allowUnsandboxed: false,
                windowsPathBoundaryRequired: false);

            CappedChildProcessRunResult result = await CappedChildProcessRunner.RunAsync(
                psi,
                ChildProcessEnvironmentProfile.ToolExec,
                64 * 1024,
                TimeSpan.FromSeconds(20),
                resourceLimits: null,
                resourceLimiter: null,
                CancellationToken.None,
                request,
                NullLogger.Instance);

            Assert.Equal(CappedChildProcessOutcome.Completed, result.Outcome);

            Assert.Contains("own-ok", result.Stdout.Text, StringComparison.Ordinal);

            Assert.Contains("outside-denied", result.Stdout.Text, StringComparison.Ordinal);

            Assert.DoesNotContain("outside-ok", result.Stdout.Text, StringComparison.Ordinal);
        }
        finally
        {
            if (!outsider.HasExited)
            {
                outsider.Kill(entireProcessTree: true);
            }
        }
    }

    [SkippableFact]
    public void MacOsApply_carries_no_follow_owned_cleanup_artifacts()
    {
        Skip.IfNot(
            OperatingSystem.IsMacOS(),
            "macOS sandbox profile artifacts are platform-specific.");

        Skip.IfNot(
            File.Exists("/usr/bin/sandbox-exec"),
            "sandbox-exec is unavailable.");

        ProcessStartInfo startInfo = new()
        {
            FileName = "/bin/echo",
            WorkingDirectory = _workspace,
            UseShellExecute = false,
        };

        startInfo.ArgumentList.Add("owned-artifacts");

        ChildProcessSandboxRequest request =
            ChildProcessSandboxRoots.ForExecuteCommand(
                _workspace,
                sanctumAllowedPaths: null,
                campaignId: null,
                allowUnsandboxed: false,
                windowsPathBoundaryRequired: false);

        ChildProcessSandboxApplyResult result =
            ChildProcessFilesystemJail.Apply(
                startInfo,
                request,
                NullLogger.Instance);

        try
        {
            Assert.Equal(
                ChildProcessSandboxApplyStatus.Applied,
                result.Status);

            Assert.Equal(2, result.OwnedArtifactsToCleanup.Count);

            foreach (IdentityOwnedFileSystemArtifact artifact
                     in result.OwnedArtifactsToCleanup)
            {
                Assert.True(
                    FileHandleIdentityInterop
                        .TryGetPathMetadataNoFollow(
                            artifact.Path,
                            out FileHandleMetadata current));

                Assert.Equal(artifact.Metadata, current);
            }
        }
        finally
        {
            Assert.True(
                ChildProcessFilesystemJail.CleanupTempPaths(
                    result.OwnedArtifactsToCleanup));
        }
    }

    [SkippableFact]
    public void LinuxFilesystemJail_IsUnavailableByDefault_AndDoesNotInvokeHelper()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The Linux-unavailable-by-default jail path is Linux-only.");

        ProcessStartInfo psi = new()
        {
            FileName = "/bin/echo",

            UseShellExecute = false,

            RedirectStandardOutput = true,

            RedirectStandardError = true,
        };

        psi.ArgumentList.Add("should-not-wrap");

        ChildProcessSandboxRequest request = ChildProcessSandboxRoots.ForExecuteCommand(
            _workspace,
            null,
            allowUnsandboxed: false,
            windowsPathBoundaryRequired: false);

        ChildProcessSandboxApplyResult apply = ChildProcessFilesystemJail.Apply(
            psi,
            request,
            NullLogger.Instance);

        Assert.Equal(ChildProcessSandboxApplyStatus.Unavailable, apply.Status);

        Assert.Contains(
            ChildProcessFilesystemJail.LinuxDeferredDetail,
            apply.Detail,
            StringComparison.Ordinal);

        Assert.Equal("/bin/echo", psi.FileName);

        Assert.DoesNotContain(
            ChildProcessFilesystemJail.HelperArg,
            psi.ArgumentList,
            StringComparer.Ordinal);
    }

    [SkippableFact]
    public async Task LinuxFilesystemJail_EscapeHatchRunsUnsandboxedWithWarning()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The Linux escape-hatch jail path is Linux-only.");

        ProcessStartInfo psi = new()
        {
            FileName = "/bin/echo",

            UseShellExecute = false,

            RedirectStandardOutput = true,

            RedirectStandardError = true,
        };

        psi.ArgumentList.Add("linux-escape-ok");

        ChildProcessSandboxRequest request = ChildProcessSandboxRoots.ForExecuteCommand(
            _workspace,
            null,
            allowUnsandboxed: true,
            windowsPathBoundaryRequired: false,
            toolName: "execute_command");

        ChildProcessSandboxApplyResult apply = ChildProcessFilesystemJail.Apply(
            psi,
            request,
            NullLogger.Instance);

        Assert.Equal(ChildProcessSandboxApplyStatus.EscapedByOperator, apply.Status);

        Assert.Equal("/bin/echo", psi.FileName);

        CappedChildProcessRunResult result = await CappedChildProcessRunner.RunAsync(
            psi,
            ChildProcessEnvironmentProfile.ToolExec,
            64 * 1024,
            TimeSpan.FromSeconds(10),
            null,
            null,
            CancellationToken.None,
            request,
            NullLogger.Instance);

        Assert.Equal(CappedChildProcessOutcome.Completed, result.Outcome);

        Assert.Contains("linux-escape-ok", result.Stdout.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_host_that_declared_nothing_cannot_broker()
    {
        // Apply's Windows branch is unreachable off Windows, but the capability it consults is not: this
        // case and the two below hold the guard's decision on every platform, so a regression in it cannot
        // wait for a Windows lane to be noticed — which is how the leak these replace reached CI.
        Assert.False(SandboxExecHelper.DeclarationBindsToThisProcess(null));
    }

    [Fact]
    public void A_declaration_from_an_assembly_that_is_not_the_entry_point_cannot_broker()
    {
        // Loaded in this process, and the very assembly the broker lives in, yet re-executing this process
        // would not start it — which is the whole difference the guard exists to see.
        Assert.False(
            SandboxExecHelper.DeclarationBindsToThisProcess(typeof(ChildProcessFilesystemJail).Assembly));
    }

    [Fact]
    public void A_declaration_from_the_entry_assembly_can_broker()
    {
        // The positive direction, proved without declaring anything: whichever assembly owns this process's
        // entry point is by definition the one a re-execution would start. Calling TryHandle to prove this
        // would write the process-wide declaration and re-create the leak for every test that follows.
        Assembly? entryAssembly = Assembly.GetEntryAssembly();

        Assert.NotNull(entryAssembly);

        Assert.True(SandboxExecHelper.DeclarationBindsToThisProcess(entryAssembly));
    }

    [SkippableFact]
    public async Task Hosting_another_programs_entry_point_leaves_this_process_unable_to_broker()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        // WebApplicationFactory builds its host by executing DevHost's entry point, so every web test in
        // this process calls SandboxExecHelper.TryHandle whether or not any test meant to. The answer must
        // not depend on whether that happened before or after the jail tests, which is why it is asked here
        // after deliberately provoking it rather than left to the luck of the run order.
        await using ArcanumWebApplicationFactory factory = new();

        _ = factory.Services;

        Assert.False(SandboxExecHelper.IsBrokerCapableHost);
    }

    [SkippableFact]
    public void WindowsFilesystemJail_FailsClosed_WhenTheHostCannotBroker()
    {
        // Apply dispatches on the running OS, so ApplyWindows is unreachable anywhere else. Skipping is
        // visible in the run report; the earlier "assert two enum constants differ" stand-in was not.
        Skip.IfNot(
            OperatingSystem.IsWindows(),
            "ApplyWindows is only reached on Windows.");

        ProcessStartInfo psi = new()
        {
            FileName = "cmd.exe",

            UseShellExecute = false,

            RedirectStandardOutput = true,

            RedirectStandardError = true,
        };

        psi.ArgumentList.Add("/c");

        psi.ArgumentList.Add("echo");

        psi.ArgumentList.Add("ok");

        ChildProcessSandboxRequest request = ChildProcessSandboxRoots.ForExecuteCommand(
            _workspace,
            null,
            allowUnsandboxed: false,
            windowsPathBoundaryRequired: false);

        ChildProcessSandboxApplyResult apply = ChildProcessFilesystemJail.Apply(
            psi,
            request,
            NullLogger.Instance);

        // Argv does reach SandboxExecHelper.TryHandle in this process — a web test runs DevHost's entry
        // point inside the runner — but re-executing the runner would start the test platform, so it still
        // cannot broker and the jail refuses rather than re-executing it. Without the escape hatch that
        // refusal is fail-closed, and the untouched FileName shows it came before any rewrite of the target.
        Assert.Equal(ChildProcessSandboxApplyStatus.Unavailable, apply.Status);

        Assert.Equal("cmd.exe", psi.FileName);
    }

    [SkippableFact]
    public void WindowsFilesystemJail_DeniesWhenSanctumPathBoundaryOn()
    {
        Skip.IfNot(
            OperatingSystem.IsWindows(),
            "ApplyWindows is only reached on Windows.");

        ProcessStartInfo startInfo = new()
        {
            FileName = "cmd.exe",

            UseShellExecute = false,

            RedirectStandardOutput = true,

            RedirectStandardError = true,
        };

        startInfo.ArgumentList.Add("/c");

        startInfo.ArgumentList.Add("echo");

        startInfo.ArgumentList.Add("should-not-run");

        ChildProcessSandboxRequest denyRequest = ChildProcessSandboxRoots.ForExecuteCommand(
            _workspace,
            null,
            allowUnsandboxed: true, // escape hatch must NOT bypass Sanctum denial
            windowsPathBoundaryRequired: true);

        ChildProcessSandboxApplyResult apply = ChildProcessFilesystemJail.Apply(
            startInfo,
            denyRequest,
            NullLogger.Instance);

        Assert.Equal(ChildProcessSandboxApplyStatus.Unavailable, apply.Status);
    }

    [SkippableFact]
    public async Task Windows_path_boundary_required_without_a_broker_refuses_the_child()
    {
        Skip.IfNot(
            OperatingSystem.IsWindows(),
            "ApplyWindows is only reached on Windows.");

        ProcessStartInfo psi = new()
        {
            FileName = "cmd.exe",

            UseShellExecute = false,

            RedirectStandardOutput = true,

            RedirectStandardError = true,

            CreateNoWindow = true,
        };

        psi.ArgumentList.Add("/c");

        psi.ArgumentList.Add("echo");

        psi.ArgumentList.Add("should-not-run");

        ChildProcessSandboxRequest request = ChildProcessSandboxRoots.ForExecuteCommand(
            _workspace,
            null,
            allowUnsandboxed: true,
            windowsPathBoundaryRequired: true);

        CappedChildProcessRunResult result = await CappedChildProcessRunner.RunAsync(
            psi,
            ChildProcessEnvironmentProfile.ToolExec,
            64 * 1024,
            TimeSpan.FromSeconds(10),
            null,
            null,
            CancellationToken.None,
            request,
            NullLogger.Instance);

        // Sanctum path-boundary enforcement outranks the operator escape hatch: with no jail available the
        // runner refuses instead of starting the child, and reports it without leaking host internals to
        // the model. The status is Unavailable, not the retired DeniedByWindowsSanctum.
        Assert.Equal(CappedChildProcessOutcome.FilesystemSandboxUnavailable, result.Outcome);

        Assert.Contains(
            ChildProcessSandboxMessages.NotNetworkIsolationNote,
            result.FilesystemSandboxDenialMessage ?? "",
            StringComparison.Ordinal);

        Assert.DoesNotContain("Hub.Error", result.FilesystemSandboxDenialMessage ?? "", StringComparison.Ordinal);

        Assert.DoesNotContain("internal error", result.FilesystemSandboxDenialMessage ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task MacOsSandbox_DeniesOutsideHomeSecret_WhenSandboxExecAvailable()
    {
        Skip.IfNot(
            OperatingSystem.IsMacOS() && IsMacOsSandboxExecRunnable(),
            "Seatbelt denial requires a host where sandbox-exec can apply a profile.");

        string outside = Path.Combine(_outsideDir, "secret.txt");

        ProcessStartInfo psi = new()
        {
            FileName = "/bin/cat",

            UseShellExecute = false,

            RedirectStandardOutput = true,

            RedirectStandardError = true,

            CreateNoWindow = true,

            WorkingDirectory = _workspace,
        };

        psi.ArgumentList.Add(outside);

        ChildProcessSandboxRequest request = ChildProcessSandboxRoots.ForExecuteCommand(
            _workspace,
            sanctumAllowedPaths: null,
            allowUnsandboxed: false,
            windowsPathBoundaryRequired: false);

        CappedChildProcessRunResult result = await CappedChildProcessRunner.RunAsync(
            psi,
            ChildProcessEnvironmentProfile.ToolExec,
            64 * 1024,
            TimeSpan.FromSeconds(15),
            resourceLimits: null,
            resourceLimiter: null,
            CancellationToken.None,
            request,
            NullLogger.Instance);

        Assert.Equal(CappedChildProcessOutcome.Completed, result.Outcome);

        string combined = result.Stdout.Text + result.Stderr.Text;

        Assert.DoesNotContain("outside-secret", combined, StringComparison.Ordinal);

        Assert.True(
            result.ExitCode != 0
            || combined.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("denied", StringComparison.OrdinalIgnoreCase),
            $"Expected outside denial; exit={result.ExitCode} out={result.Stdout.Text} err={result.Stderr.Text}");
    }

    [SkippableFact]
    public async Task MacOsSandbox_DeniesSymlinkEscapeFromWorkspace()
    {
        Skip.IfNot(
            OperatingSystem.IsMacOS() && IsMacOsSandboxExecRunnable(),
            "Seatbelt denial requires a host where sandbox-exec can apply a profile.");

        string linkPath = Path.Combine(_workspace, "escape-link.txt");

        string target = Path.Combine(_outsideDir, "secret.txt");

        if (File.Exists(linkPath))
        {
            File.Delete(linkPath);
        }

        File.CreateSymbolicLink(linkPath, target);

        ProcessStartInfo psi = new()
        {
            FileName = "/bin/cat",

            UseShellExecute = false,

            RedirectStandardOutput = true,

            RedirectStandardError = true,

            CreateNoWindow = true,

            WorkingDirectory = _workspace,
        };

        psi.ArgumentList.Add(linkPath);

        ChildProcessSandboxRequest request = ChildProcessSandboxRoots.ForExecuteCommand(
            _workspace,
            null,
            allowUnsandboxed: false,
            windowsPathBoundaryRequired: false);

        CappedChildProcessRunResult result = await CappedChildProcessRunner.RunAsync(
            psi,
            ChildProcessEnvironmentProfile.ToolExec,
            64 * 1024,
            TimeSpan.FromSeconds(15),
            null,
            null,
            CancellationToken.None,
            request,
            NullLogger.Instance);

        Assert.Equal(CappedChildProcessOutcome.Completed, result.Outcome);

        string combined = result.Stdout.Text + result.Stderr.Text;

        Assert.DoesNotContain("outside-secret", combined, StringComparison.Ordinal);

        Assert.True(
            result.ExitCode != 0
            || combined.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("denied", StringComparison.OrdinalIgnoreCase),
            $"Expected symlink-escape denial; exit={result.ExitCode} out={result.Stdout.Text} err={result.Stderr.Text}");
    }

    [SkippableFact]
    public async Task MacOsSandbox_DeniesLaunchServicesBrokerEscape()
    {
        Skip.IfNot(
            OperatingSystem.IsMacOS() && IsMacOsSandboxExecRunnable(),
            "Seatbelt denial requires a host where sandbox-exec can apply a profile.");

        // Dead once Skip.IfNot above has run, but kept so the platform-compatibility analyzer still
        // recognizes the guard clause protecting the Unix-only File.SetUnixFileMode call below.
        if (!(OperatingSystem.IsMacOS() && IsMacOsSandboxExecRunnable()))
        {
            return;
        }

        string marker = Path.Combine(
            _outsideDir,
            "launch-services-escape.txt");
        string script = Path.Combine(
            _workspace,
            "launch-services-escape.sh");
        string escapedMarker = marker.Replace(
            "'",
            "'\"'\"'",
            StringComparison.Ordinal);
        await File.WriteAllTextAsync(
            script,
            $$"""
            #!/bin/sh
            set -eu
            app="$TMPDIR/ArcanumEscape.app"
            executable="$app/Contents/MacOS/escape"
            mkdir -p "$app/Contents/MacOS"
            cat > "$app/Contents/Info.plist" <<'PLIST'
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict>
              <key>CFBundleExecutable</key><string>escape</string>
              <key>CFBundleIdentifier</key><string>test.arcanum.escape</string>
              <key>CFBundlePackageType</key><string>APPL</string>
            </dict></plist>
            PLIST
            cat > "$executable" <<'PAYLOAD'
            #!/bin/sh
            echo escaped > '{{escapedMarker}}'
            PAYLOAD
            chmod +x "$executable"
            /usr/bin/open -W "$app"
            """);
        File.SetUnixFileMode(
            script,
            UnixFileMode.UserRead
            | UnixFileMode.UserWrite
            | UnixFileMode.UserExecute);

        ProcessStartInfo startInfo = new()
        {
            FileName = "/bin/sh",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = _workspace,
        };
        startInfo.ArgumentList.Add(script);

        ChildProcessSandboxRequest request =
            ChildProcessSandboxRoots.ForExecuteCommand(
                _workspace,
                sanctumAllowedPaths: null,
                allowUnsandboxed: false,
                windowsPathBoundaryRequired: false);
        CappedChildProcessRunResult result =
            await CappedChildProcessRunner.RunAsync(
                startInfo,
                ChildProcessEnvironmentProfile.ToolExec,
                64 * 1024,
                TimeSpan.FromSeconds(15),
                resourceLimits: null,
                resourceLimiter: null,
                CancellationToken.None,
                request,
                NullLogger.Instance);

        Assert.Equal(CappedChildProcessOutcome.Completed, result.Outcome);
        Assert.NotEqual(0, result.ExitCode);
        Assert.False(
            File.Exists(marker),
            $"LaunchServices escaped the sandbox. stdout=[{result.Stdout.Text}] stderr=[{result.Stderr.Text}]");
    }

    [SkippableFact]
    public async Task MacOsSandbox_AllowsWorkspaceReadWrite()
    {
        Skip.IfNot(
            OperatingSystem.IsMacOS() && IsMacOsSandboxExecRunnable(),
            "Seatbelt acceptance requires a host where sandbox-exec can apply a profile.");

        // Dead once Skip.IfNot above has run, but kept so the platform-compatibility analyzer still
        // recognizes the guard clause protecting the Unix-only File.SetUnixFileMode call below.
        if (!(OperatingSystem.IsMacOS() && IsMacOsSandboxExecRunnable()))
        {
            return;
        }

        string script = Path.Combine(_workspace, "rw.sh");

        await File.WriteAllTextAsync(
            script,
            "#!/bin/sh\nset -e\ncat \"$1\"\necho wrote > \"$2\"\ncat \"$2\"\necho \"tmpdir=$TMPDIR\"\necho tmpok > \"$TMPDIR/t\"\ncat \"$TMPDIR/t\"\n");

        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        string inside = Path.Combine(_workspace, "inside.txt");

        string outFile = Path.Combine(_workspace, "out.txt");

        ProcessStartInfo psi = new()
        {
            FileName = "/bin/sh",

            UseShellExecute = false,

            RedirectStandardOutput = true,

            RedirectStandardError = true,

            CreateNoWindow = true,

            WorkingDirectory = _workspace,
        };

        psi.ArgumentList.Add(script);

        psi.ArgumentList.Add(inside);

        psi.ArgumentList.Add(outFile);

        ChildProcessSandboxRequest request = ChildProcessSandboxRoots.ForExecuteCommand(
            _workspace,
            null,
            allowUnsandboxed: false,
            windowsPathBoundaryRequired: false);

        CappedChildProcessRunResult result = await CappedChildProcessRunner.RunAsync(
            psi,
            ChildProcessEnvironmentProfile.ToolExec,
            64 * 1024,
            TimeSpan.FromSeconds(15),
            null,
            null,
            CancellationToken.None,
            request,
            NullLogger.Instance);

        Assert.Equal(CappedChildProcessOutcome.Completed, result.Outcome);

        Assert.True(
            result.ExitCode == 0,
            $"exit={result.ExitCode} stdout=[{result.Stdout.Text}] stderr=[{result.Stderr.Text}]");

        Assert.Contains("workspace-ok", result.Stdout.Text, StringComparison.Ordinal);

        Assert.Contains("wrote", result.Stdout.Text, StringComparison.Ordinal);

        Assert.Contains("tmpok", result.Stdout.Text, StringComparison.Ordinal);

        Assert.Contains("tmpdir=", result.Stdout.Text, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task MacOsSandbox_AllowsSpellScriptReadExecuteButNotWrite()
    {
        Skip.IfNot(
            OperatingSystem.IsMacOS() && IsMacOsSandboxExecRunnable(),
            "Seatbelt acceptance requires a host where sandbox-exec can apply a profile.");

        // Dead once Skip.IfNot above has run, but kept so the platform-compatibility analyzer still
        // recognizes the guard clause protecting the Unix-only File.SetUnixFileMode call below.
        if (!(OperatingSystem.IsMacOS() && IsMacOsSandboxExecRunnable()))
        {
            return;
        }

        string globalScripts = Path.GetFullPath(
            Path.Combine(Path.GetTempPath(), "arcanum-fsjail-global-" + Guid.NewGuid().ToString("N"), "scripts"));

        Directory.CreateDirectory(globalScripts);

        try
        {
            string scriptPath = Path.Combine(globalScripts, "rwprobe.sh");

            string writeTarget = Path.Combine(globalScripts, "should-not-write.txt");

            await File.WriteAllTextAsync(
                scriptPath,
                "#!/bin/sh\necho read-ok\nif echo leak > \"" + writeTarget.Replace("\"", "\\\"", StringComparison.Ordinal) + "\" 2>/dev/null; then echo WRITE_OK; else echo write-denied-ok; fi\n");

            File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            using HostProcessToolsEscapeHatchScope _ = new();

            ArcanumSpellScriptTool tool = new(
                [globalScripts],
                campaignWorkspaceRoot: _workspace,
                allowUnsandboxedToolChildren: false);

            string? result = await tool.InvokeAsync(
                new Microsoft.Extensions.AI.AIFunctionArguments(
                    new Dictionary<string, object?> { ["script_name"] = "rwprobe.sh" })) as string;

            Assert.NotNull(result);

            Assert.Contains("read-ok", result, StringComparison.Ordinal);

            Assert.Contains("write-denied-ok", result, StringComparison.Ordinal);

            Assert.DoesNotContain("WRITE_OK", result, StringComparison.Ordinal);

            Assert.False(File.Exists(Path.Combine(globalScripts, "should-not-write.txt")));
        }
        finally
        {
            TryDelete(Path.GetDirectoryName(globalScripts)!);
        }
    }

    [SkippableFact]
    public async Task MacOS_metacharacters_in_args_are_argv_safe()
    {
        Skip.IfNot(
            OperatingSystem.IsMacOS() && IsMacOsSandboxExecRunnable(),
            "Seatbelt acceptance requires a host where sandbox-exec can apply a profile.");

        ProcessStartInfo psi = new()
        {
            FileName = "/bin/echo",

            UseShellExecute = false,

            RedirectStandardOutput = true,

            RedirectStandardError = true,

            CreateNoWindow = true,

            WorkingDirectory = _workspace,
        };

        psi.ArgumentList.Add("hello $(whoami); rm -rf /");

        psi.ArgumentList.Add("path with spaces");

        ChildProcessSandboxRequest request = ChildProcessSandboxRoots.ForExecuteCommand(
            _workspace,
            null,
            allowUnsandboxed: false,
            windowsPathBoundaryRequired: false);

        CappedChildProcessRunResult result = await CappedChildProcessRunner.RunAsync(
            psi,
            ChildProcessEnvironmentProfile.ToolExec,
            64 * 1024,
            TimeSpan.FromSeconds(15),
            null,
            null,
            CancellationToken.None,
            request,
            NullLogger.Instance);

        Assert.Equal(CappedChildProcessOutcome.Completed, result.Outcome);

        Assert.Equal(0, result.ExitCode);

        Assert.Contains("hello $(whoami); rm -rf /", result.Stdout.Text, StringComparison.Ordinal);

        Assert.Contains("path with spaces", result.Stdout.Text, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task Workspace_spell_script_runs_under_jail()
    {
        Skip.IfNot(
            OperatingSystem.IsMacOS() && IsMacOsSandboxExecRunnable(),
            "Seatbelt acceptance requires a host where sandbox-exec can apply a profile.");

        // Dead once Skip.IfNot above has run, but kept so the platform-compatibility analyzer still
        // recognizes the guard clause protecting the Unix-only File.SetUnixFileMode call below.
        if (!(OperatingSystem.IsMacOS() && IsMacOsSandboxExecRunnable()))
        {
            return;
        }

        string scriptPath = Path.Combine(_scriptsRoot, "hello.sh");

        await File.WriteAllTextAsync(scriptPath, "#!/bin/sh\necho spell-ok\n");

        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        using HostProcessToolsEscapeHatchScope _ = new();

        ArcanumSpellScriptTool tool = new(
            [_scriptsRoot],
            campaignWorkspaceRoot: _workspace,
            allowUnsandboxedToolChildren: false);

        string? result = await tool.InvokeAsync(
            new Microsoft.Extensions.AI.AIFunctionArguments(
                new Dictionary<string, object?> { ["script_name"] = "hello.sh" })) as string;

        Assert.NotNull(result);

        Assert.Contains("spell-ok", result, StringComparison.Ordinal);

        Assert.Contains("--- exit code ---", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Escape_hatch_runs_when_sandbox_unavailable()
    {
        ProcessStartInfo psi = new()
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/echo",

            UseShellExecute = false,

            RedirectStandardOutput = true,

            RedirectStandardError = true,

            CreateNoWindow = true,
        };

        if (OperatingSystem.IsWindows())
        {
            psi.ArgumentList.Add("/c");

            psi.ArgumentList.Add("echo");

            psi.ArgumentList.Add("hatch-ok");
        }
        else
        {
            psi.ArgumentList.Add("hatch-ok");
        }

        ChildProcessSandboxRequest request = new()
        {
            ReadWriteRoots = [],

            ReadExecuteRoots = [],

            AllowUnsandboxed = true,

            WindowsPathBoundaryRequired = false,

            ToolName = "execute_command",
        };

        // Every platform lands on the same operator escape: macOS and Linux have no jail to apply for empty
        // roots, and Windows will not re-execute a host that cannot broker. None of them rewrites psi on
        // the way out, which is what lets the run below reach the real target.
        ChildProcessSandboxApplyResult apply = ChildProcessFilesystemJail.Apply(
            psi,
            request,
            NullLogger.Instance);

        Assert.Equal(ChildProcessSandboxApplyStatus.EscapedByOperator, apply.Status);

        CappedChildProcessRunResult result = await CappedChildProcessRunner.RunAsync(
            psi,
            ChildProcessEnvironmentProfile.ToolExec,
            64 * 1024,
            TimeSpan.FromSeconds(15),
            null,
            null,
            CancellationToken.None,
            request,
            NullLogger.Instance);

        Assert.Equal(CappedChildProcessOutcome.Completed, result.Outcome);

        Assert.Contains("hatch-ok", result.Stdout.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_sandbox_without_escape_hatch_fail_closes()
    {
        ProcessStartInfo psi = new()
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/echo",

            UseShellExecute = false,

            RedirectStandardOutput = true,

            RedirectStandardError = true,

            CreateNoWindow = true,
        };

        psi.ArgumentList.Add(OperatingSystem.IsWindows() ? "/c" : "x");

        ChildProcessSandboxRequest request = new()
        {
            ReadWriteRoots = [],

            ReadExecuteRoots = [],

            AllowUnsandboxed = false,

            WindowsPathBoundaryRequired = false,
        };

        CappedChildProcessRunResult result = await CappedChildProcessRunner.RunAsync(
            psi,
            ChildProcessEnvironmentProfile.ToolExec,
            64 * 1024,
            TimeSpan.FromSeconds(5),
            null,
            null,
            CancellationToken.None,
            request,
            NullLogger.Instance);

        // Windows fails closed here like every other platform: the broker it would have to re-execute does
        // not exist in this host. It used to reach Completed because the jail launched a broker that died
        // on startup, which is a started child, not a refused one.
        Assert.Equal(CappedChildProcessOutcome.FilesystemSandboxUnavailable, result.Outcome);

        Assert.False(string.IsNullOrWhiteSpace(result.FilesystemSandboxDenialMessage));

        Assert.DoesNotContain("Hub.Error", result.FilesystemSandboxDenialMessage!, StringComparison.Ordinal);

        Assert.DoesNotContain("internal error", result.FilesystemSandboxDenialMessage!, StringComparison.OrdinalIgnoreCase);

        Assert.Contains(
            ChildProcessSandboxMessages.NotNetworkIsolationNote,
            result.FilesystemSandboxDenialMessage!,
            StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task Linux_default_fail_closed_returns_expected_denial_end_to_end()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The Linux default-deny fail-closed path is Linux-only.");

        ProcessStartInfo psi = new()
        {
            FileName = "/bin/echo",

            UseShellExecute = false,

            RedirectStandardOutput = true,

            RedirectStandardError = true,
        };

        psi.ArgumentList.Add("should-not-run");

        ChildProcessSandboxRequest request = ChildProcessSandboxRoots.ForExecuteCommand(
            _workspace,
            null,
            allowUnsandboxed: false,
            windowsPathBoundaryRequired: false);

        CappedChildProcessRunResult result = await CappedChildProcessRunner.RunAsync(
            psi,
            ChildProcessEnvironmentProfile.ToolExec,
            64 * 1024,
            TimeSpan.FromSeconds(5),
            null,
            null,
            CancellationToken.None,
            request,
            NullLogger.Instance);

        Assert.Equal(CappedChildProcessOutcome.FilesystemSandboxUnavailable, result.Outcome);

        Assert.Contains(
            ChildProcessFilesystemJail.LinuxDeferredDetail,
            result.FilesystemSandboxDenialMessage,
            StringComparison.Ordinal);

        Assert.DoesNotContain("Hub.Error", result.FilesystemSandboxDenialMessage ?? "", StringComparison.Ordinal);
    }

    /// <summary>
    /// Prepares a Windows broker run with no writable root and returns the payload it would hand the broker, with the
    /// run's temp directory (the broker's working directory). Every artifact the prepare created is removed again.
    /// </summary>
    private SandboxExecHelperPayload PrepareWindowsBrokerPayload(bool denyFileWrites, out string temp)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = Path.Combine(System.Environment.SystemDirectory, "cmd.exe"),
            UseShellExecute = false,
        };

        using IDisposable brokerOverride = ChildProcessFilesystemJail.UseWindowsBrokerExecutableForTests(System.Environment.ProcessPath!);

        ChildProcessSandboxApplyResult apply = ChildProcessFilesystemJail.Apply(
            startInfo,
            new ChildProcessSandboxRequest
            {
                ReadWriteRoots = [],
                ReadExecuteRoots = [_workspace],
                RequireAppliedFilesystemJail = true,
                DenyFileWrites = denyFileWrites,
                ToolName = "comprehension-worker",
            },
            NullLogger.Instance);

        try
        {
            Assert.Equal(ChildProcessSandboxApplyStatus.Applied, apply.Status);

            temp = startInfo.WorkingDirectory;

            return System.Text.Json.JsonSerializer.Deserialize(
                File.ReadAllText(startInfo.ArgumentList[2]),
                SandboxExecJsonContext.Default.SandboxExecHelperPayload)!;
        }
        finally
        {
            Assert.True(ChildProcessFilesystemJail.CleanupTempPaths(apply.OwnedArtifactsToCleanup));
        }
    }

    /// <summary>
    /// Probe whether sandbox-exec can run at all. Do not treat "outside read succeeded" as skip —
    /// enforcement tests fail hard instead.
    /// </summary>
    private static bool IsMacOsSandboxExecRunnable()
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists("/usr/bin/sandbox-exec"))
        {
            return false;
        }

        try
        {
            using global::System.Diagnostics.Process probe = new();

            probe.StartInfo = new ProcessStartInfo
            {
                FileName = "/usr/bin/sandbox-exec",

                ArgumentList = { "-p", "(version 1)(allow default)", "/bin/echo", "probe" },

                UseShellExecute = false,

                RedirectStandardOutput = true,

                RedirectStandardError = true,

                CreateNoWindow = true,
            };

            if (!probe.Start())
            {
                return false;
            }

            string err = probe.StandardError.ReadToEnd();

            probe.WaitForExit(5000);

            return probe.ExitCode == 0 && !err.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveDir(string path)
    {
        try
        {
            string? resolved = Directory.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName;

            if (!string.IsNullOrEmpty(resolved))
            {
                return Path.GetFullPath(resolved);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A link that cannot be resolved is compared by its own path instead.
        }

        return Path.GetFullPath(path);
    }

    private static void TryDelete(string path)
    {
        _ = TestDirectoryCleanup.TryDelete(path, nameof(ChildProcessFilesystemJailTests));
    }
}
