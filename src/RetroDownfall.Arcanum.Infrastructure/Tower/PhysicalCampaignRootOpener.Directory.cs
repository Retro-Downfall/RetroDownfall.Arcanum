using Microsoft.Win32.SafeHandles;
using RetroDownfall.Arcanum.Infrastructure.Security;

namespace RetroDownfall.Arcanum.Infrastructure.Tower;

internal sealed partial class PhysicalCampaignRootOpener
{
    private const int MaxDirectoryDepth = 256;

    /// <summary>Proves that the conventional marker is absent relative to the retained root.</summary>
    internal bool IsMarkerAbsent(SafeFileHandle root)
    {
        bool opened = FileHandleIdentityInterop.TryOpenDirectoryMetadataRelative(
            root, MarkerDirectoryLeaf, requestReadControl: false, out SafeFileHandle markerDirectory,
            out FileHandleMetadata original);

        using (markerDirectory)
        {
            if (!opened)
            {
                return IsEntryAbsent(root, MarkerDirectoryLeaf);
            }

            BeforeMarkerChildOpenForTests?.Invoke();

            if (!IsEntryAbsent(markerDirectory, MarkerFileLeaf))
            {
                return false;
            }

            // Proving absence in an open directory is insufficient if its name now belongs to a
            // replacement. Reopen from the same root and require the same directory and absent leaf.
            bool reopened = FileHandleIdentityInterop.TryOpenDirectoryMetadataRelative(
                root, MarkerDirectoryLeaf, requestReadControl: false, out SafeFileHandle currentDirectory,
                out FileHandleMetadata current);

            using (currentDirectory)
            {
                return reopened && current.Identity == original.Identity
                    && IsEntryAbsent(currentDirectory, MarkerFileLeaf);
            }
        }
    }

    private static bool IsEntryAbsent(SafeFileHandle directory, string leaf)
    {
        SecureFileOpenStatus status = FileHandleIdentityInterop.TryOpenReadOnlyNoFollowRelative(
            directory, leaf, out SafeFileHandle? handle);

        handle?.Dispose();

        return status is SecureFileOpenStatus.NotFound;
    }

    internal Action? BeforeReopenAliasedDirectoryForTests { get; set; }

    /// <summary>
    /// Proves the physical ancestry of a directory reached through an alias. Only Campaign lookup
    /// uses this path; registration and exact identity keep the component-by-component no-follow rule.
    /// </summary>
    private SafeFileHandle? ReopenAliasedDirectory(string path, List<FileHandleIdentity> ancestors)
    {
        // The absolute open follows ancestor aliases but refuses a terminal link. Remove every
        // trailing separator so it cannot cause the OS to treat the terminal link as an ancestor.
        string terminalPath = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (terminalPath.Length > MaximumDisplayPathLength || !Path.IsPathFullyQualified(terminalPath))
        {
            return null;
        }

        bool observed = FileHandleIdentityInterop.TryOpenDirectoryMetadata(
            terminalPath, out SafeFileHandle original, out FileHandleMetadata metadata);

        using (original)
        {
            if (!observed || !FileHandleIdentityInterop.TryGetHandleKernelPath(original, out string? physicalPath))
            {
                return null;
            }

            BeforeReopenAliasedDirectoryForTests?.Invoke();

            // Discard any partial lexical walk. The candidates come only from the proven physical chain.
            ancestors.Clear();

            SafeFileHandle? reopened = OpenDirectory(physicalPath, out _, ancestors);

            if (reopened is not null && ancestors[^1] == metadata.Identity)
            {
                return reopened;
            }

            reopened?.Dispose();

            return null;
        }
    }

    /// <summary>Opens a retained directory through ordinary path components, from the filesystem root down.</summary>
    internal static SafeFileHandle? OpenDirectory(
        string path,
        out int depth,
        List<FileHandleIdentity>? ancestors = null)
    {
        depth = 0;

        if (string.IsNullOrEmpty(path) || path.Length > MaximumDisplayPathLength || !Path.IsPathFullyQualified(path))
        {
            return null;
        }

        string fullPath = NoFollowPathTopology.NormalizeMacOsSystemAlias(path);

        string? volumeRoot = Path.GetPathRoot(fullPath);

        if (volumeRoot is null)
        {
            return null;
        }

        string[] segments = fullPath[volumeRoot.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length > MaxDirectoryDepth)
        {
            return null;
        }

        if (!FileHandleIdentityInterop.TryOpenDirectoryMetadata(volumeRoot, out SafeFileHandle volume, out FileHandleMetadata metadata))
        {
            volume.Dispose();

            return null;
        }

        SafeFileHandle? directory = volume;

        ancestors?.Add(metadata.Identity);

        try
        {
            foreach (string segment in segments)
            {
                if (!FileHandleIdentityInterop.TryOpenDirectoryMetadataRelative(
                        directory, segment, requestReadControl: false, out SafeFileHandle child, out metadata))
                {
                    child.Dispose();

                    return null;
                }

                directory.Dispose();

                directory = child;

                ancestors?.Add(metadata.Identity);
            }

            depth = Math.Max(1, segments.Length);

            SafeFileHandle opened = directory;

            directory = null;

            return opened;
        }
        finally
        {
            directory?.Dispose();
        }
    }
}
