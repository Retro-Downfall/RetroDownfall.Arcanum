using System.Security.Cryptography;
using System.Text;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Sanctum;
using RetroDownfall.Arcanum.Infrastructure.ProcessExecution;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Infrastructure.Workspaces.CodingTools;

namespace RetroDownfall.Arcanum.Infrastructure.Mcp;

internal sealed record NativeCheckBinding(
    string Snapshot, string Restore, string Policy, ResourceLimits Limits,
    WorkspaceCheckExecutableSnapshot Host, WorkspaceCheckSdkSnapshot Sdk,
    WorkspaceCheckPackageRootSnapshot Packages, WorkspaceCheckLaunchChainSnapshot Chain);

internal sealed record NativeCheckEvidence(
    Guid Receipt, NativeCheckBinding Binding, Guid Run, string Profile, string Status, int Exit,
    int Total, int Passed, int Failed, int Skipped, string Identity)
{
    internal Guid DecisionId { get; init; }

    private static readonly string RequiredTest = Convert.ToHexStringLower(
        SHA256.HashData("CheckedTest.Required|Passed"u8));

    internal string Configuration { get; init; } = "release";

    internal bool CompleteOutput { get; init; }

    internal bool AllowsVerification(NativeCheckEvidence build) =>
        build.AllowsTest(DecisionId, Binding.Snapshot) && build.CompleteOutput && build.Configuration == "release"
        && build.Binding == Binding && build.Receipt != Receipt && build.Run != Run
        && Receipt != Guid.Empty && Run != Guid.Empty && Profile == "dotnet-test" && Configuration == "release"
        && CompleteOutput && Status == "ok" && Exit == 0 && Total == 1 && Passed == 1 && Failed == 0 && Skipped == 0
        && Identity == RequiredTest;

    internal bool AllowsTest(Guid decisionId, string snapshot) =>
        decisionId != Guid.Empty && DecisionId == decisionId && Receipt != Guid.Empty
        && Profile == "dotnet-build" && Status == "ok" && Exit == 0 && Binding.Snapshot == snapshot;

    internal static NativeCheckEvidence? Capture(Guid receipt, NativeCheckBinding binding, Guid runId,
        CappedChildProcessRunResult run, WorkspaceCheckToolResultEnvelope result, string identity)
    {
        // The normal runner is the only source of ObservedCompletion. Neither a default
        // result object nor a diagnostic string is evidence that a process exited.
        if (receipt == Guid.Empty || runId == Guid.Empty || !run.ObservedCompletion
            || run.Outcome != CappedChildProcessOutcome.Completed || run.FaultException is not null
            || result.ProfileId is not ("dotnet-build" or "dotnet-test")
            || result.SelectedSdkVersion != binding.Sdk.Version || result.ExitCode != run.ExitCode
            || result.Status != (run.ExitCode == 0 ? "ok" : "failed")
            || (run.ExitCode == 0 && result.Code is not null)) return null;

        return new(receipt, binding, runId, result.ProfileId!, result.Status, run.ExitCode,
            result.TotalTestCount ?? 0, result.PassedTestCount ?? 0,
            result.FailedTestCount ?? 0, result.SkippedTestCount ?? 0, identity)
        {
            CompleteOutput = !result.Truncated && result.EvidenceComplete != false && result.OmittedDiagnosticCount == 0
                && !run.Stdout.Truncated && !run.Stderr.Truncated
                && (result.ProfileId == "dotnet-build" || result is
                    { TotalTestCount: not null, PassedTestCount: not null, FailedTestCount: not null, SkippedTestCount: not null }),
        };
    }
}

internal sealed class NativeCheckObservation(string snapshot, NativeCheckBinding? expected)
{
    internal const string Target = "CheckedTests.csproj";

    private sealed record Caller(CancellationToken Token);

    private Caller? _caller;

    private int _admitted;

    internal CancellationToken CallerCancellation => Volatile.Read(ref _caller)?.Token ?? default;

    internal bool TryBindCaller(CancellationToken token) =>
        Interlocked.CompareExchange(ref _caller, new Caller(token), null) is null;

    internal string Source => snapshot;

    internal string Configuration { get; init; } = "release";

    internal Func<bool>? BindingCurrent { get; init; }

    internal string TestIdentity { get; set; } = "none";

    internal Guid DecisionId { get; init; }

    internal Guid Receipt { get; set; }

    private NativeCheckEvidence? _completed;

    internal NativeCheckEvidence? Confirm(Guid receipt, bool confirmed, bool replayed)
    {
        NativeCheckEvidence? observed = Interlocked.Exchange(ref _completed, null);

        return confirmed && !replayed && observed?.Receipt == receipt ? observed : null;
    }

    internal bool Admit(NativeCheckBinding current, bool authority, bool jail, CancellationToken cancellation) =>
        Interlocked.Exchange(ref _admitted, 1) == 0 && !cancellation.IsCancellationRequested && authority && jail
        && BindingCurrent?.Invoke() != false && current.Host.ImmutableOwnershipValidated && current.Sdk.MajorVersion == 11
        && current.Snapshot == snapshot && (expected is null || current == expected);

    internal bool Matches(WorkspaceCheckRuntimeRequest request, WorkspaceCheckResolvedProfile profile, string? target)
    {
        string? verb = request.ProfileId switch
        {
            "dotnet-build" when expected is null => "build",
            "dotnet-test" => "test",
            _ => null,
        };

        return verb is not null && profile.Operator is null && profile.ProfileId == request.ProfileId
            && (Configuration == "release" || Configuration == "debug" && verb == "test")
            && profile.Arguments.SequenceEqual([verb, "--no-restore", "--configuration", Configuration == "debug" ? "Debug" : "Release"])
            && target == Path.Combine(request.WorkspaceRoot, Target)
            && request.Options.Count == 1 && request.Options.TryGetValue("configuration", out var value)
            && value == Configuration && IsCurrent(request.WorkspaceRoot);
    }

    internal bool IsCurrent(string workspace) => Snapshot(workspace) == snapshot;

    internal void Complete(NativeCheckBinding binding, Guid runId, CappedChildProcessRunResult run,
        WorkspaceCheckToolResultEnvelope result, string identity)
    {
        if (NativeCheckEvidence.Capture(Receipt, binding, runId, run, result, identity) is { } evidence)
            _completed = evidence with { DecisionId = DecisionId, Configuration = Configuration };
    }

    // Only the disposable qualification fixture is supported. The fixture owner seals
    // every inode, including both directories, before sending the initial request.
    internal static string? Snapshot(string root)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows()) return null;

        try
        {
            string obj = Path.Combine(root, "obj");

            if (!Locked(root, FileSystemObjectKind.Directory) || !Locked(obj, FileSystemObjectKind.Directory)) return null;

            string[] files = Directory.EnumerateFileSystemEntries(root).Where(path => path != obj)
                .Concat(Directory.EnumerateFileSystemEntries(obj)).Take(33).Order(StringComparer.Ordinal).ToArray();

            if (files.Length > 32 || !files.Contains(Path.Combine(root, Target))
                || !files.Contains(Path.Combine(root, "global.json"))
                || !files.Contains(Path.Combine(obj, "project.assets.json"))) return null;

            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            hash.AppendData(Encoding.UTF8.GetBytes(root + "\0"));

            long budget = 16 * 1024 * 1024;

            foreach (string path in files)
            {
                if (!Locked(path, FileSystemObjectKind.RegularFile)
                    || !SandboxedFileIo.TryOpenForRead(root, path, out FileStream? file, out _)) return null;

                using (file)
                {
                    budget -= file.Length;

                    if (budget < 0) return null;

                    hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(root, path) + "\0"));

                    hash.AppendData(SHA256.HashData(file));
                }
            }

            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static bool Locked(string path, FileSystemObjectKind kind) =>
        FileHandleIdentityInterop.TryGetPathMetadataNoFollowIgnoringTestSeam(path, out var metadata)
        && metadata.Kind == kind && (kind == FileSystemObjectKind.Directory || metadata.HardLinkCount == 1)
        && (OperatingSystem.IsWindows() ? WorkspaceCheckWindows.Protected(path, installation: false)
            : FileHandleIdentityInterop.IsUserImmutable(path));
}
