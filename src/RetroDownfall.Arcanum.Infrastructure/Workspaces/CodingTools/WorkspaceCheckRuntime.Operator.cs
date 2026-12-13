using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Platform;
using RetroDownfall.Arcanum.Core.Sanctum;
using RetroDownfall.Arcanum.Infrastructure.ProcessExecution;
using RetroDownfall.Arcanum.Infrastructure.Security;

namespace RetroDownfall.Arcanum.Infrastructure.Workspaces.CodingTools;

internal sealed partial class WorkspaceCheckRuntime
{
    internal static bool HasEligibleOperatorCheck(WorkspaceCheckProfileCatalog catalog, string workspace)
    {
        foreach (string profileId in catalog.ProfileIds)
        {
            WorkspaceCheckOperatorSettings? declaration = catalog.Resolve(profileId, options: null).Profile?.Operator;

            if (declaration is not null
                && ResolveOperatorWorkingDirectory(workspace, declaration.WorkingDirectory) is not null
                && CaptureOperatorExecutable(declaration, workspace).Success)
            {
                return WorkspaceCheckLaunchChainPolicy.Capture() is not null;
            }
        }

        return false;
    }

    private static WorkspaceCheckExecutableCapture CaptureOperatorExecutable(
        WorkspaceCheckOperatorSettings declaration, string workspace) =>
        WorkspaceCheckExecutableRuntimePolicy.ForOperatorRoot(declaration.TrustedRoot, declaration.Sha256)
            .Capture(declaration.ExecutablePath, workspace);

    private async Task<WorkspaceCheckToolResultEnvelope> RunOperatorCheckAsync(
        WorkspaceCheckRuntimeRequest request,
        WorkspaceCheckOperatorSettings declaration,
        CancellationToken cancellationToken)
    {
        string workspace = request.WorkspaceRoot;

        string? workingDirectory = ResolveOperatorWorkingDirectory(workspace, declaration.WorkingDirectory);

        if (workingDirectory is null
            || !FileHandleIdentityInterop.TryGetPathMetadata(workingDirectory, out FileHandleMetadata directoryMetadata))
        {
            return Outcome("unavailable", "invalid_working_directory", "The operator check requires an existing working directory inside the workspace.", request.ProfileId);
        }

        WorkspaceCheckExecutableCapture capture = CaptureOperatorExecutable(declaration, workspace);

        if (capture.Snapshot is not { } executable)
        {
            return Outcome("unavailable", capture.Code, capture.Message, request.ProfileId);
        }

        WorkspaceCheckLaunchChainSnapshot? launchChain = WorkspaceCheckLaunchChainPolicy.Capture();

        if (launchChain is null)
        {
            return Outcome("unavailable", "untrusted_launch_chain", "The workspace-check sandbox or process-group launch chain is unavailable or untrusted.", request.ProfileId);
        }

        WorkspaceCheckRunDirectories directories;

        try
        {
            directories = WorkspaceCheckRunDirectories.CreateForOperator();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Outcome("unavailable", "output_root_unavailable", "A server-owned run root could not be allocated.", request.ProfileId);
        }

        try
        {
            ChildProcessSandboxRequest sandbox;

            try
            {
                sandbox = ChildProcessSandboxRoots.ForWorkspaceCheck(
                    workspace, [executable.DotNetRoot], directories.WritableRoots, directories.Root, operatorCheck: true);
            }
            catch (InvalidOperationException)
            {
                return Outcome("unavailable", "sandbox_roots_unavailable", "The operator check could not allocate isolated writable roots.", request.ProfileId);
            }

            ProcessStartInfo startInfo = new(executable.CanonicalPath)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            startInfo.Environment.Clear();
            startInfo.Environment["PATH"] = "/usr/bin:/bin";
            startInfo.Environment["HOME"] = directories.Home;
            startInfo.Environment["TMPDIR"] = directories.Temp;

            foreach (string argument in declaration.FixedArguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();

            ResourceLimits limits = await scope.ServiceProvider.GetRequiredService<ISanctumGuard>()
                .GetEffectiveResourceLimitsForWorkspaceAsync(workspace, cancellationToken).ConfigureAwait(false);

            IProcessResourceLimiter limiter = scope.ServiceProvider.GetRequiredService<IProcessResourceLimiter>();

            CappedChildProcessRunResult run = await CappedChildProcessRunner.RunAsync(
                startInfo,
                ChildProcessEnvironmentProfile.WorkspaceCheck,
                ArcanumSettingClamps.WorkspaceCheckMaxOutputBytes(_settings.MaxOutputBytes),
                _processTimeoutOverride ?? Timeout.InfiniteTimeSpan,
                ApplyMemoryCeiling(limits),
                limiter,
                cancellationToken,
                sandbox,
                _logger,
                preStartValidation: () =>
                {
                    WorkspaceCheckExecutableCapture current = CaptureOperatorExecutable(declaration, workspace);

                    bool trusted = current.Snapshot == executable
                        && string.Equals(workingDirectory, ResolveOperatorWorkingDirectory(workspace, declaration.WorkingDirectory), StringComparison.Ordinal)
                        && FileHandleIdentityInterop.TryGetPathMetadata(workingDirectory, out FileHandleMetadata currentDirectory)
                        && FileHandleIdentity.IdentitiesMatch(directoryMetadata.Identity, currentDirectory.Identity)
                        && WorkspaceCheckLaunchChainPolicy.Revalidate(launchChain)
                        && HasCurrentConfiguration();

                    return new CappedChildProcessPreStartValidationResult(
                        trusted, "The operator check executable, working directory, or launch chain changed.", "trusted_identity_changed");
                },
                getCleanupTimeRemaining: static () => TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            return OperatorOutcome(request.ProfileId, declaration.ExpectedExitCode, run);
        }
        finally
        {
            await TryDeleteRunDirectoriesAsync(directories).ConfigureAwait(false);
        }
    }

    private static string? ResolveOperatorWorkingDirectory(string workspace, string relative)
    {
        if (!WorkspaceCheckExecutableRuntimePolicy.TryCanonicalizeExistingPath(workspace, expectDirectory: true, out string? root)
            || root is null)
        {
            return null;
        }

        string candidate = relative.Length == 0 ? root : Path.Combine(root, relative.Replace('\\', '/'));

        return WorkspaceCheckExecutableRuntimePolicy.TryCanonicalizeExistingPath(candidate, expectDirectory: true, out string? canonical)
            && canonical is not null && WorkspaceRootPath.IsWithinOrEqual(canonical, root)
                ? canonical
                : null;
    }

    private static WorkspaceCheckToolResultEnvelope OperatorOutcome(
        string profileId, int expectedExitCode, CappedChildProcessRunResult result)
    {
        bool completed = result.Outcome == CappedChildProcessOutcome.Completed;

        bool truncated = result.Stdout.Truncated || result.Stdout.ReadAbandoned || result.Stderr.Truncated || result.Stderr.ReadAbandoned;

        (string status, string? code, string? message) = result.Outcome switch
        {
            CappedChildProcessOutcome.Completed when truncated =>
                ("incomplete", "output_incomplete", "The operator check completed but output evidence was incomplete."),
            CappedChildProcessOutcome.Completed when result.ExitCode == expectedExitCode =>
                ("ok", null, null),
            CappedChildProcessOutcome.Completed =>
                ("failed", "check_failed", "The operator check returned a different exit code than the configured expectation."),
            CappedChildProcessOutcome.CanceledBeforeStart =>
                ("canceled", "workspace_check_canceled_before_start", "The operator check was cancelled before launch."),
            CappedChildProcessOutcome.Canceled or CappedChildProcessOutcome.CanceledWhileReadingOutput =>
                ("canceled", "workspace_check_canceled", "The operator check was cancelled."),
            CappedChildProcessOutcome.PreStartValidationFailed =>
                ("unavailable", result.PreStartValidationCode, result.PreStartValidationError),
            CappedChildProcessOutcome.FilesystemSandboxUnavailable or CappedChildProcessOutcome.FilesystemSandboxDeniedByWindowsSanctum =>
                ("unavailable", "capability_unavailable", "The mandatory filesystem jail was unavailable."),
            CappedChildProcessOutcome.FailedToStart when result.FaultException is null =>
                ("unavailable", "process_unavailable", "The operator check could not start."),
            _ => ("incomplete", "evidence_unavailable", "The operator check did not produce complete process evidence."),
        };

        return new WorkspaceCheckToolResultEnvelope
        {
            ProfileId = profileId,
            Status = status,
            Code = code,
            Message = message,
            ExitCode = completed ? result.ExitCode : null,
            EvidenceComplete = completed && !truncated,
            StandardOutput = result.Stdout.Text,
            StandardError = result.Stderr.Text,
            Truncated = truncated,
        };
    }
}
