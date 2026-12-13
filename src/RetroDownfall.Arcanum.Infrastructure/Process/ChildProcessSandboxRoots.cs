using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Infrastructure.Workspaces.CodingTools;

namespace RetroDownfall.Arcanum.Infrastructure.ProcessExecution;

/// <summary>
/// Builds <see cref="ChildProcessSandboxRequest"/> roots for tool children.
/// </summary>
internal static class ChildProcessSandboxRoots
{
    /// <summary>
    /// Workspace checks always require an active jail. The source workspace and immutable package
    /// caches are read-only; only server-created per-run roots are writable.
    /// </summary>
    internal static ChildProcessSandboxRequest ForWorkspaceCheck(
        string workspaceRoot,
        IReadOnlyList<string> trustedReadOnlyRoots,
        IReadOnlyList<string> perRunWritableRoots,
        string? perRunControlRoot = null,
        bool operatorCheck = false)
    {
        List<string> readOnly = [];
        List<string> readExecute = SystemRuntimeRoots();
        List<string> readWrite = [];

        string workspace = CanonicalRequiredDirectory(
            workspaceRoot,
            "workspace source root");

        AddRoot(readOnly, workspace);
        string? controlRoot = perRunControlRoot is null
            ? null
            : CanonicalRequiredDirectory(
                perRunControlRoot,
                "per-run control root");

        foreach (string root in trustedReadOnlyRoots)
        {
            string canonical = CanonicalRequiredDirectory(
                root,
                "trusted read-only root");

            AddRoot(readOnly, canonical);

            string leaf = Path.GetFileName(
                Path.TrimEndingDirectorySeparator(canonical));

            if (operatorCheck || leaf.Contains("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                AddRoot(readExecute, canonical);
            }
        }

        foreach (string root in perRunWritableRoots)
        {
            string canonical = CanonicalRequiredDirectory(
                root,
                "per-run writable root");

            if (readOnly.Any(protectedRoot =>
                    PathsOverlap(canonical, protectedRoot)))
            {
                throw new InvalidOperationException(
                    "A workspace-check writable root overlaps the source, package cache, or SDK roots.");
            }

            AddRoot(readWrite, canonical);
        }

        AddRoot(readOnly, controlRoot);

        return new ChildProcessSandboxRequest
        {
            ReadWriteRoots = readWrite,
            ReadOnlyRoots = readOnly,
            ReadExecuteRoots = readExecute,
            AllowUnsandboxed = false,
            WindowsPathBoundaryRequired = true,
            RequireAppliedFilesystemJail = true,
            ToolName = ToolRiskClassifier.WorkspaceCheckToolName,
            WorkspaceRootForLog = workspaceRoot,
            SourceReadOnlyRoot = workspace,
            PackageReadOnlyRoot = !operatorCheck && trustedReadOnlyRoots.Count > 0
                ? CanonicalRequiredDirectory(
                    trustedReadOnlyRoots[0],
                    "package read-only root")
                : null,
        };
    }

    internal static bool TryForReadOnlyExecuteCommand(
        string workspaceRoot,
        [NotNullWhen(true)] out ChildProcessSandboxRequest? request)
    {
        request = null;

        if (!TryResolveReadOnlyToolRoot(workspaceRoot, out string? workspace))
        {
            return false;
        }

        request = new ChildProcessSandboxRequest
        {
            ReadWriteRoots = [],
            ReadOnlyRoots = [workspace],
            ReadExecuteRoots = [],
            RequireAppliedFilesystemJail = true,
            DenyFileWrites = true,
            DenyNetwork = true,
            DenyProcessFork = true,
            ConfineMetadataToRoots = true,
            ConfineProcessInformation = true,
            ToolName = ToolRiskClassifier.ExecuteCommandToolName,
            WorkspaceRootForLog = workspaceRoot,
        };

        return true;
    }

    internal static bool TryResolveReadOnlyToolRoot(string path, [NotNullWhen(true)] out string? root)
    {
        root = null;

        if (!TryResolveDirectoryPath(path, mustExist: true, out string? workspace))
        {
            return false;
        }

        workspace = NormalizeMacDataPath(workspace);

        if (Directory.GetParent(workspace) is null
            || !IsDisjointFrom(workspace, ArcanumPaths.GrimoireDirectory)
            || !IsDisjointFrom(workspace, ArcanumPaths.SecretStoreDirectory)
            || (OperatingSystem.IsMacOS() && !IsDisjointFrom(workspace, MacKeychainsDirectory())))
        {
            return false;
        }

        root = workspace;

        return true;
    }

    private static bool IsDisjointFrom(string workspace, string installationPath)
    {
        if (!TryResolveDirectoryPath(installationPath, mustExist: false, out string? installation))
        {
            return false;
        }

        workspace = NormalizeMacDataPath(workspace);

        installation = NormalizeMacDataPath(installation);

        return !workspace.Equals(installation, StringComparison.OrdinalIgnoreCase)
            && !installation.StartsWith(Path.TrimEndingDirectorySeparator(workspace) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !workspace.StartsWith(Path.TrimEndingDirectorySeparator(installation) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryResolveDirectoryPath(string path, bool mustExist, [NotNullWhen(true)] out string? resolved)
    {
        resolved = null;

        if (!SymlinkPathResolver.TryResolveCanonicalPath(path, out string? canonical) || canonical is null)
        {
            return false;
        }

        if (!Directory.Exists(canonical) && !mustExist)
        {
            resolved = canonical;

            return true;
        }

        if (!FileHandleIdentityInterop.TryOpenDirectoryMetadata(canonical, out SafeFileHandle handle, out _))
        {
            return false;
        }

        using (handle)
        {
            return FileHandleIdentityInterop.TryGetHandleKernelPath(handle, out resolved);
        }
    }

    private static string NormalizeMacDataPath(string path)
    {
        const string dataPrefix = "/System/Volumes/Data";

        return OperatingSystem.IsMacOS() && path.StartsWith(dataPrefix + "/", StringComparison.OrdinalIgnoreCase)
            ? path[dataPrefix.Length..]
            : OperatingSystem.IsMacOS() && string.Equals(path, dataPrefix, StringComparison.OrdinalIgnoreCase)
                ? "/"
                : path;
    }

    private static string MacKeychainsDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Keychains");

    internal static ChildProcessSandboxRequest ForExecuteCommand(
        string workspaceRoot,
        IReadOnlyList<string>? sanctumAllowedPaths,
        bool allowUnsandboxed,
        bool windowsPathBoundaryRequired,
        string? toolName = null,
        string? campaignId = null)
    {
        List<string> readWrite = [];

        AddRoot(readWrite, workspaceRoot);

        if (sanctumAllowedPaths is not null)
        {
            foreach (string path in sanctumAllowedPaths)
            {
                AddRoot(readWrite, path);
            }
        }

        return new ChildProcessSandboxRequest
        {
            ReadWriteRoots = readWrite,

            ReadExecuteRoots = SystemRuntimeRoots(),

            AllowUnsandboxed = allowUnsandboxed,

            WindowsPathBoundaryRequired = windowsPathBoundaryRequired,

            ToolName = toolName ?? ToolRiskClassifier.ExecuteCommandToolName,

            CampaignIdForLog = campaignId,

            WorkspaceRootForLog = workspaceRoot,
        };
    }

    /// <summary>
    /// Spell scripts: script roots are read+execute only; workspace / AllowedPaths remain read+write.
    /// Global spell roots are not writable unless also listed as an AllowedPath / workspace.
    /// </summary>
    internal static ChildProcessSandboxRequest ForSpellScript(
        IReadOnlyList<string> scriptRoots,
        string? workspaceRoot,
        IReadOnlyList<string>? sanctumAllowedPaths,
        bool allowUnsandboxed,
        bool windowsPathBoundaryRequired,
        string? toolName = null,
        string? campaignId = null)
    {
        List<string> readWrite = [];

        List<string> readExecute = SystemRuntimeRoots();

        foreach (string root in scriptRoots)
        {
            AddRoot(readExecute, root);

            // Parent of scripts/ is often the spell dir; include for relative asset reads (R+X).
            try
            {
                string? parent = Path.GetDirectoryName(Path.GetFullPath(root.Trim()));

                AddRoot(readExecute, parent);
            }
            catch (Exception)
            {
                // Invalid/unresolvable path — skip this root candidate.
                System.Diagnostics.Debug.WriteLine("ChildProcessSandboxRoots: skipped unresolvable script parent path.");
            }
        }

        AddRoot(readWrite, workspaceRoot);

        if (sanctumAllowedPaths is not null)
        {
            foreach (string path in sanctumAllowedPaths)
            {
                AddRoot(readWrite, path);
            }
        }

        return new ChildProcessSandboxRequest
        {
            ReadWriteRoots = readWrite,

            ReadExecuteRoots = readExecute,

            AllowUnsandboxed = allowUnsandboxed,

            WindowsPathBoundaryRequired = windowsPathBoundaryRequired,

            ToolName = toolName ?? HostProcessToolPolicy.RunSpellScriptToolName,

            CampaignIdForLog = campaignId,

            WorkspaceRootForLog = workspaceRoot,
        };
    }

    private static string CanonicalRequiredDirectory(
        string path,
        string description)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException(
                $"The workspace-check {description} is missing.");
        }

        try
        {
            string full = Path.GetFullPath(path.Trim());
            DirectoryInfo directory = new(full);

            if (!directory.Exists)
            {
                throw new InvalidOperationException(
                    $"The workspace-check {description} does not exist.");
            }

            string canonical = Path.GetFullPath(
                directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                ?? directory.FullName);

            if (canonical is "/" or "\\")
            {
                throw new InvalidOperationException(
                    $"The workspace-check {description} cannot be a whole-volume root.");
            }

            return Path.TrimEndingDirectorySeparator(canonical);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex) when (
            ex is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException
                or PathTooLongException)
        {
            throw new InvalidOperationException(
                $"The workspace-check {description} could not be canonicalized.",
                ex);
        }
    }

    private static bool PathsOverlap(string left, string right) =>
        WorkspaceRootPath.IsWithinOrEqual(left, right)
        || WorkspaceRootPath.IsWithinOrEqual(right, left);

    private static List<string> SystemRuntimeRoots() =>
        SystemRuntimeRoots(CurrentPlatform());

    private static OSPlatform CurrentPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return OSPlatform.Windows;
        }

        if (OperatingSystem.IsMacOS())
        {
            return OSPlatform.OSX;
        }

        return OperatingSystem.IsLinux()
            ? OSPlatform.Linux
            : OSPlatform.Create("UNKNOWN");
    }

    /// <summary>
    /// Read+execute runtime roots for <paramref name="os"/>, each kept only when it exists on this
    /// host. Windows gets none: every AppContainer already has default read access to the Windows
    /// directory and Program Files, and a POSIX path such as <c>/opt/homebrew</c> would resolve to a
    /// nonexistent <c>C:\opt\homebrew</c> that the broker refuses to grant, failing every run.
    /// </summary>
    internal static List<string> SystemRuntimeRoots(OSPlatform os)
    {
        List<string> roots = [];

        if (os == OSPlatform.OSX)
        {
            AddRoot(roots, "/usr");

            AddRoot(roots, "/bin");

            AddRoot(roots, "/sbin");

            AddRoot(roots, "/System");

            AddRoot(roots, "/Library");

            AddRoot(roots, "/private/preboot");

            // Homebrew interpreter prefixes (Apple Silicon and Intel), when installed.
            AddRoot(roots, "/opt/homebrew");

            AddRoot(roots, "/usr/local");
        }
        else if (os == OSPlatform.Linux)
        {
            AddRoot(roots, "/usr");

            AddRoot(roots, "/bin");

            AddRoot(roots, "/sbin");

            AddRoot(roots, "/lib");

            AddRoot(roots, "/lib64");

            AddRoot(roots, "/etc");
        }

        return roots;
    }

    private static void AddRoot(List<string> roots, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        foreach (char c in path)
        {
            if (char.IsControl(c))
            {
                return;
            }
        }

        try
        {
            string full = Path.GetFullPath(path.Trim());

            if (full is "/" or "\\")
            {
                return;
            }

            // A root that is neither a directory nor a file grants nothing on macOS and fails the
            // Windows broker's grant outright, so it is dropped on every platform.
            if (!Directory.Exists(full) && !File.Exists(full))
            {
                return;
            }

            try
            {
                if (Directory.Exists(full))
                {
                    string? resolved = Directory.ResolveLinkTarget(full, returnFinalTarget: true)?.FullName;

                    if (!string.IsNullOrEmpty(resolved))
                    {
                        full = Path.GetFullPath(resolved);
                    }
                    else
                    {
                        full = new DirectoryInfo(full).FullName;
                    }
                }
                else if (File.Exists(full))
                {
                    string? resolved = File.ResolveLinkTarget(full, returnFinalTarget: true)?.FullName;

                    if (!string.IsNullOrEmpty(resolved))
                    {
                        full = Path.GetFullPath(resolved);
                    }
                }
            }
            catch (Exception)
            {
                // Symlink resolution failed — keep the unresolved path.
                System.Diagnostics.Debug.WriteLine("ChildProcessSandboxRoots: symlink resolution failed; keeping path as-is.");
            }

            if (full is "/" or "\\")
            {
                return;
            }

            if (roots.Exists(r => string.Equals(r, full, StringComparison.Ordinal)))
            {
                return;
            }

            roots.Add(full);
        }
        catch (Exception)
        {
            // Invalid/unresolvable path — skip this root candidate.
            System.Diagnostics.Debug.WriteLine("ChildProcessSandboxRoots: skipped unresolvable sandbox root path.");
        }
    }
}
