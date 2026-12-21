using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using RetroDownfall.Arcanum.Infrastructure.ProcessExecution;
using RetroDownfall.Arcanum.Infrastructure.Mcp;

namespace RetroDownfall.Arcanum.Infrastructure.Workspaces.CodingTools;

[SupportedOSPlatform("windows")]
internal static class WorkspaceCheckWindows
{
    // Only the isolated qualification owner can provide a pinned, sealed workspace.
    internal static bool Eligible(string? workspace)
    {
        if (workspace is null || Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") != "Testing"
            || Environment.GetEnvironmentVariable("ARCANUM_TEST_IN_MEMORY_CREDENTIALS") != "1"
            || Environment.GetEnvironmentVariable("ARCANUM_METAMAGIC_QUALIFICATION") is not ("build-verify" or "build-test" or "build-serial")
            || Environment.GetEnvironmentVariable("ARCANUM_METAMAGIC_QUALIFICATION_WORKSPACE") != workspace
            || Environment.GetEnvironmentVariable("ARCANUM_METAMAGIC_FIXTURE_SNAPSHOT") is not { Length: 64 } pin
            || workspace.Length < 3 || !WindowsAppContainerPolicy.IsSafeRoot(workspace) || Path.GetFileName(workspace) != "workspace"
            || ChildProcessFilesystemJail.WindowsBrokerPath is null || !WindowsAppContainerPolicy.IsSupported()) return false;

        return NativeCheckObservation.Snapshot(workspace) == pin
            && WorkspaceCheckPackageRootPolicy.Resolve(workspace, isolated: true).Success;
    }

    private const FileSystemRights Mutation = FileSystemRights.Write | FileSystemRights.Delete
        | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    // SYSTEM, built-in Administrators and the Windows Modules Installer service.
    private static bool Administrator(string? sid) => sid is "S-1-5-18" or "S-1-5-32-544"
        or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    internal static bool TrustedInstallation(string path)
    {
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        string root = Path.Combine(programs, "dotnet");

        if (string.IsNullOrEmpty(programs) || !WorkspaceRootPath.IsWithinOrEqual(path, root)) return false;

        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if (!Protected(current, installation: true)) return false;

            if (string.Equals(current, root, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    internal static bool Protected(string path, bool installation)
    {
        if (path.Length < 3 || !WindowsAppContainerPolicy.IsSafeRoot(path)) return false;

        try
        {
            FileAttributes attributes = File.GetAttributes(path);

            if ((attributes & FileAttributes.ReparsePoint) != 0) return false;

            const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;

            FileSystemSecurity acl = (attributes & FileAttributes.Directory) != 0
                ? new DirectoryInfo(path).GetAccessControl(sections)
                : new FileInfo(path).GetAccessControl(sections);

            if (installation && !Administrator(acl.GetOwner(typeof(SecurityIdentifier))?.Value)) return false;

            bool readable = false;

            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow || (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0)
                    continue;

                if ((rule.FileSystemRights & Mutation) != 0 && (!installation || !Administrator(rule.IdentityReference.Value)))
                    return false;

                readable |= (rule.FileSystemRights & FileSystemRights.ReadData) != 0;
            }

            return readable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }
}
