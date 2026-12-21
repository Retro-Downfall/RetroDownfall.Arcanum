using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

using Microsoft.Win32.SafeHandles;

namespace RetroDownfall.Arcanum.Infrastructure.Security;

/// <summary>
/// Stable volume + file identity for post-open sandbox revalidation
/// (dev/ino on Unix, volume serial + file index on Windows).
/// </summary>
internal readonly record struct FileHandleIdentity(ulong VolumeId, ulong FileId)
{
    internal static bool IdentitiesMatch(FileHandleIdentity expected, FileHandleIdentity actual) =>
        expected == actual;
}

internal enum FileSystemObjectKind
{
    RegularFile,
    Directory,
    Other,
}

/// <summary>
/// Stable identity plus the hard-link count observed by the same metadata query.
/// Mutation callers fail closed when this metadata is unavailable and reject regular
/// files with more than one link. Traversal de-duplication cannot protect aliases
/// outside the enumerated workspace.
/// </summary>
internal readonly record struct FileHandleMetadata(
    FileHandleIdentity Identity,
    ulong HardLinkCount,
    FileSystemObjectKind Kind = FileSystemObjectKind.RegularFile);

internal readonly record struct WindowsFileIdInfoLayout(
    int Size,
    int VolumeSerialNumberOffset,
    int FileIdLowOffset,
    int FileIdHighOffset);

internal readonly record struct WindowsFileInformationLayout(
    int Size,
    int CreationTimeOffset,
    int LastAccessTimeOffset,
    int LastWriteTimeOffset,
    int VolumeSerialNumberOffset,
    int NumberOfLinksOffset,
    int FileIndexHighOffset,
    int FileIndexLowOffset);

/// <summary>
/// Platform interop for resolving file identities and hard-link counts from paths and handles.
/// </summary>
internal static partial class FileHandleIdentityInterop
{
    /// <summary>
    /// Test seam for path identity resolution branches.
    /// </summary>
    internal static Func<string, FileHandleIdentity?>? TryGetPathIdentityForTests { get; set; }

    /// <summary>
    /// Test seam for handle identity resolution branches.
    /// </summary>
    internal static Func<SafeFileHandle, FileHandleIdentity?>? TryGetHandleIdentityForTests { get; set; }

    /// <summary>
    /// Test seam for path identity and hard-link metadata branches.
    /// </summary>
    internal static Func<string, FileHandleMetadata?>? TryGetPathMetadataForTests { get; set; }

    /// <summary>
    /// Test seam for no-follow path metadata branches.
    /// </summary>
    internal static Func<string, FileHandleMetadata?>?
        TryGetPathMetadataNoFollowForTests
    { get; set; }

    /// <summary>
    /// Test seam for handle identity and hard-link metadata branches.
    /// </summary>
    internal static Func<SafeFileHandle, FileHandleMetadata?>? TryGetHandleMetadataForTests { get; set; }

    internal static WindowsFileInformationLayout GetWindowsFileInformationLayoutForTests() =>
        new(
            Marshal.SizeOf<BY_HANDLE_FILE_INFORMATION>(),
            Marshal.OffsetOf<BY_HANDLE_FILE_INFORMATION>(
                nameof(BY_HANDLE_FILE_INFORMATION.ftCreationTime)).ToInt32(),
            Marshal.OffsetOf<BY_HANDLE_FILE_INFORMATION>(
                nameof(BY_HANDLE_FILE_INFORMATION.ftLastAccessTime)).ToInt32(),
            Marshal.OffsetOf<BY_HANDLE_FILE_INFORMATION>(
                nameof(BY_HANDLE_FILE_INFORMATION.ftLastWriteTime)).ToInt32(),
            Marshal.OffsetOf<BY_HANDLE_FILE_INFORMATION>(
                nameof(BY_HANDLE_FILE_INFORMATION.dwVolumeSerialNumber)).ToInt32(),
            Marshal.OffsetOf<BY_HANDLE_FILE_INFORMATION>(
                nameof(BY_HANDLE_FILE_INFORMATION.nNumberOfLinks)).ToInt32(),
            Marshal.OffsetOf<BY_HANDLE_FILE_INFORMATION>(
                nameof(BY_HANDLE_FILE_INFORMATION.nFileIndexHigh)).ToInt32(),
            Marshal.OffsetOf<BY_HANDLE_FILE_INFORMATION>(
                nameof(BY_HANDLE_FILE_INFORMATION.nFileIndexLow)).ToInt32());

    internal static WindowsFileIdInfoLayout GetWindowsFileIdInfoLayoutForTests() =>
        new(
            Marshal.SizeOf<FILE_ID_INFO>(),
            Marshal.OffsetOf<FILE_ID_INFO>(nameof(FILE_ID_INFO.VolumeSerialNumber)).ToInt32(),
            Marshal.OffsetOf<FILE_ID_INFO>(nameof(FILE_ID_INFO.FileIdLow)).ToInt32(),
            Marshal.OffsetOf<FILE_ID_INFO>(nameof(FILE_ID_INFO.FileIdHigh)).ToInt32());

    /// <summary>
    /// Reads the raw <c>FileIdInfo</c> of an open handle, for the Windows-lane test that compares it with
    /// the identity the handle reports.
    /// </summary>
    internal static bool TryReadWindowsFileIdInfoForTests(
        SafeFileHandle handle,
        out ulong volumeSerialNumber,
        out ulong fileIdLow,
        out ulong fileIdHigh)
    {
        volumeSerialNumber = 0;

        fileIdLow = 0;

        fileIdHigh = 0;

        if (!OperatingSystem.IsWindows() || !TryGetWindowsFileIdInfo(handle, out FILE_ID_INFO info))
        {
            return false;
        }

        volumeSerialNumber = info.VolumeSerialNumber;

        fileIdLow = info.FileIdLow;

        fileIdHigh = info.FileIdHigh;

        return true;
    }

    /// <summary>
    /// Widens the legacy identity (32-bit volume serial, 64-bit file index) with the handle's 128-bit
    /// <c>FileIdInfo</c> without changing the identity of anything the legacy form already told apart.
    /// </summary>
    /// <remarks>
    /// An NTFS file id is a 64-bit file reference with a zero upper half, so for every NTFS file the legacy
    /// identity is already the whole id and is returned unchanged. That is the compatibility rule: the pair
    /// is persisted (marker bytes, journal entries, receipts) and keyed into every registered Campaign root
    /// digest, so an NTFS identity that moved would orphan its registration.
    ///
    /// <para>A ReFS or Dev Drive id can use the upper half, and the legacy index drops it, so two files
    /// whose ids differ only there shared an identity. Those ids cannot fit the persisted 64-bit file field
    /// unchanged, so they are folded into it through a domain-separated SHA-256 of the whole 128-bit id and
    /// the 64-bit volume serial. The volume half stays the legacy serial: it is compared across different
    /// files on the same volume (the mount-point and same-volume checks), so it must depend on the volume
    /// alone. A root registered on such a volume by an earlier build re-derives a different digest and must
    /// be registered again; an identity that collided before could not safely be honoured anyway.</para>
    /// </remarks>
    internal static FileHandleIdentity ResolveWindowsFileIdInfoIdentity(
        FileHandleIdentity legacy,
        ulong volumeSerialNumber,
        ulong fileIdLow,
        ulong fileIdHigh)
    {
        if (fileIdHigh == 0)
        {
            return legacy;
        }

        ReadOnlySpan<byte> label = "Arcanum.FileIdInfo.v1\0"u8;

        Span<byte> preimage = stackalloc byte[label.Length + 24];

        label.CopyTo(preimage);

        BinaryPrimitives.WriteUInt64LittleEndian(preimage[label.Length..], volumeSerialNumber);

        BinaryPrimitives.WriteUInt64LittleEndian(preimage[(label.Length + 8)..], fileIdLow);

        BinaryPrimitives.WriteUInt64LittleEndian(preimage[(label.Length + 16)..], fileIdHigh);

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];

        _ = SHA256.HashData(preimage, digest);

        return new FileHandleIdentity(
            legacy.VolumeId,
            BinaryPrimitives.ReadUInt64LittleEndian(digest));
    }

    internal static uint GetWindowsDirectoryDesiredAccessForTests(
        bool requestReadControl,
        bool requestEnumeration) =>
        ResolveWindowsDirectoryDesiredAccess(
            requestReadControl,
            requestEnumeration);

    internal static bool TryParseUnixFileMetadataForTests(
        ReadOnlySpan<byte> buffer,
        bool isMacOS,
        Architecture architecture,
        out FileHandleMetadata metadata) =>
        TryReadUnixFileMetadata(buffer, isMacOS, architecture, out metadata);

    internal static bool TryGetUnixOwnerUserId(
        string path,
        out uint ownerUserId)
    {
        ownerUserId = default;

        if (OperatingSystem.IsWindows()
            || !BitConverter.IsLittleEndian)
        {
            return false;
        }

        unsafe
        {
            byte[] buffer = new byte[StatBufferSize];

            fixed (byte* bufferPtr = buffer)
            {
                if (stat(path, bufferPtr) != 0)
                {
                    return false;
                }
            }

            return TryReadUnixAccessMetadata(
                buffer,
                OperatingSystem.IsMacOS(),
                RuntimeInformation.ProcessArchitecture,
                out _,
                out ownerUserId);
        }
    }

    internal static bool TryParseUnixAccessMetadataForTests(
        ReadOnlySpan<byte> buffer,
        bool isMacOS,
        Architecture architecture,
        out UnixFileMode mode,
        out uint ownerUserId) =>
        TryReadUnixAccessMetadata(buffer, isMacOS, architecture, out mode, out ownerUserId);

    internal static bool TryGetPathIdentity(string path, out FileHandleIdentity identity)
    {
        identity = default;

        if (TryGetPathIdentityForTests is not null)
        {
            FileHandleIdentity? testIdentity = TryGetPathIdentityForTests(path);

            if (testIdentity is null)
            {
                return false;
            }

            identity = testIdentity.Value;

            return true;
        }

        if (!TryGetPathMetadata(path, out FileHandleMetadata metadata))
        {
            return false;
        }

        identity = metadata.Identity;

        return true;
    }

    internal static bool TryGetHandleIdentity(
        SafeFileHandle handle,
        out FileHandleIdentity identity)
    {
        identity = default;

        if (handle is null || handle.IsInvalid)
        {
            return false;
        }

        if (TryGetHandleIdentityForTests is not null)
        {
            FileHandleIdentity? testIdentity = TryGetHandleIdentityForTests(handle);

            if (testIdentity is null)
            {
                return false;
            }

            identity = testIdentity.Value;

            return true;
        }

        if (!TryGetHandleMetadata(handle, out FileHandleMetadata metadata))
        {
            return false;
        }

        identity = metadata.Identity;

        return true;
    }

    internal static bool TryGetPathMetadata(string path, out FileHandleMetadata metadata)
    {
        metadata = default;

        if (TryGetPathMetadataForTests is not null)
        {
            FileHandleMetadata? testMetadata = TryGetPathMetadataForTests(path);

            if (testMetadata is null)
            {
                return false;
            }

            metadata = testMetadata.Value;

            return true;
        }

        return TryGetPathMetadataIgnoringTestSeam(path, out metadata);
    }

    /// <summary>
    /// The real platform lookup that follows a final symbolic link, bypassing <see cref="TryGetPathMetadataForTests"/> for the same reason
    /// <see cref="TryGetPathMetadataNoFollowIgnoringTestSeam"/> bypasses its own seam. One query names the directory a path reaches,
    /// through every link along the way, which is what an answer that must not depend on the spelling of the path needs.
    /// </summary>
    internal static bool TryGetPathMetadataIgnoringTestSeam(string path, out FileHandleMetadata metadata)
    {
        metadata = default;

        if (OperatingSystem.IsWindows())
        {
            return TryGetWindowsPathMetadata(path, out metadata);
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return TryGetUnixPathMetadata(path, out metadata);
        }

        return false;
    }

    internal static bool TryGetPathMetadataNoFollow(
        string path,
        out FileHandleMetadata metadata)
    {
        metadata = default;

        if (TryGetPathMetadataNoFollowForTests is not null)
        {
            FileHandleMetadata? testMetadata =
                TryGetPathMetadataNoFollowForTests(path);

            if (testMetadata is null)
            {
                return false;
            }

            metadata = testMetadata.Value;

            return true;
        }

        return TryGetPathMetadataNoFollowIgnoringTestSeam(
            path,
            out metadata);
    }

    /// <summary>
    /// The real platform lookup, bypassing <see cref="TryGetPathMetadataNoFollowForTests"/>.
    ///
    /// A test seam that fakes one path still has to answer honestly for every other path, and the
    /// only way to do that used to be to null the seam, call back in, and restore it. That is a
    /// write to process-global state performed on whichever thread happened to ask — so a
    /// concurrently running test could observe the seam missing, and two such calls could interleave
    /// their save/restore and clear it permanently. Both showed up as an unrelated test failing
    /// intermittently. Seam implementations call this instead and never touch the global.
    /// </summary>
    internal static bool TryGetPathMetadataNoFollowIgnoringTestSeam(
        string path,
        out FileHandleMetadata metadata)
    {
        metadata = default;

        if (OperatingSystem.IsWindows())
        {
            return TryGetWindowsPathMetadataNoFollow(
                path,
                out metadata);
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return TryGetUnixPathMetadataNoFollow(
                path,
                out metadata);
        }

        return false;
    }

    internal static bool TryGetHandleMetadata(
        SafeFileHandle handle,
        out FileHandleMetadata metadata)
    {
        metadata = default;

        if (handle is null || handle.IsInvalid)
        {
            return false;
        }

        if (TryGetHandleMetadataForTests is not null)
        {
            FileHandleMetadata? testMetadata = TryGetHandleMetadataForTests(handle);

            if (testMetadata is null)
            {
                return false;
            }

            metadata = testMetadata.Value;

            return true;
        }

        return TryGetHandleMetadataIgnoringTestSeam(handle, out metadata);
    }

    private static bool TryGetHandleMetadataIgnoringTestSeam(
        SafeFileHandle handle,
        out FileHandleMetadata metadata)
    {
        metadata = default;

        if (handle is null || handle.IsInvalid || handle.IsClosed)
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return TryGetWindowsHandleMetadata(handle, out metadata);
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return TryGetUnixHandleMetadata(handle, out metadata);
        }

        return false;
    }

    internal static bool TryGetUnixHandleAccessMetadata(
        SafeFileHandle handle,
        out UnixFileMode mode,
        out uint ownerUserId)
    {
        mode = default;

        ownerUserId = default;

        if ((!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            || !BitConverter.IsLittleEndian
            || handle is null
            || handle.IsInvalid)
        {
            return false;
        }

        int fd = handle.DangerousGetHandle().ToInt32();

        if (fd < 0)
        {
            return false;
        }

        unsafe
        {
            Span<byte> buffer = stackalloc byte[StatBufferSize];

            fixed (byte* bufferPtr = buffer)
            {
                if (fstat(fd, bufferPtr) != 0)
                {
                    return false;
                }

                return TryReadUnixAccessMetadata(
                    buffer,
                    OperatingSystem.IsMacOS(),
                    RuntimeInformation.ProcessArchitecture,
                    out mode,
                    out ownerUserId);
            }
        }
    }

    /// <summary>
    /// Reads the permission bits and owner from one <c>stat</c> buffer laid out for the given platform.
    /// </summary>
    private static bool TryReadUnixAccessMetadata(
        ReadOnlySpan<byte> buffer,
        bool isMacOS,
        Architecture architecture,
        out UnixFileMode mode,
        out uint ownerUserId)
    {
        mode = default;

        ownerUserId = default;

        uint rawMode;

        if (isMacOS)
        {
            // The arm64 (64-bit-inode) layout only, for the reason TryReadUnixFileMetadata gives: the legacy
            // x64 struct keeps the owner at offset 12, so these offsets would read another field as the owner.
            if (architecture is not Architecture.Arm64
                || buffer.Length < MacOsAccessMetadataMinimumSize)
            {
                return false;
            }

            rawMode = BinaryPrimitives.ReadUInt16LittleEndian(buffer[4..]);

            ownerUserId = BinaryPrimitives.ReadUInt32LittleEndian(buffer[16..]);
        }
        else
        {
            switch (architecture)
            {
                case Architecture.X64
                    when buffer.Length >= LinuxX64AccessMetadataMinimumSize:

                    rawMode = BinaryPrimitives.ReadUInt32LittleEndian(buffer[24..]);

                    ownerUserId = BinaryPrimitives.ReadUInt32LittleEndian(buffer[28..]);

                    break;

                case Architecture.Arm64
                    when buffer.Length >= LinuxArm64AccessMetadataMinimumSize:

                    rawMode = BinaryPrimitives.ReadUInt32LittleEndian(buffer[16..]);

                    ownerUserId = BinaryPrimitives.ReadUInt32LittleEndian(buffer[24..]);

                    break;

                default:

                    return false;
            }
        }

        mode = (UnixFileMode)(rawMode & UnixPermissionBits);

        return true;
    }

    internal static bool TryOpenDirectoryMetadata(
        string path,
        out SafeFileHandle handle,
        out FileHandleMetadata metadata) =>
        TryOpenDirectoryMetadata(
            path,
            requestEnumeration: false,
            out handle,
            out metadata);

    internal static bool TryOpenDirectoryMetadata(
        string path,
        bool requestEnumeration,
        out SafeFileHandle handle,
        out FileHandleMetadata metadata)
    {
        handle = new SafeFileHandle(new IntPtr(-1), ownsHandle: true);
        metadata = default;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                handle = CreateFile(
                    path,
                    FileReadAttributes | (requestEnumeration ? FileReadData : 0),
                    FileShare.Read | FileShare.Write | FileShare.Delete,
                    IntPtr.Zero,
                    OpenExisting,
                    FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                    IntPtr.Zero);
            }
            else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                int flags = OperatingSystem.IsMacOS()
                    ? MacOsOpenDirectory | MacOsOpenNoFollow | MacOsOpenCloseOnExec
                    : LinuxOpenDirectory | LinuxOpenNoFollow | LinuxOpenCloseOnExec;
                int fileDescriptor = OpenUnix(path, flags, mode: 0);
                if (fileDescriptor < 0)
                {
                    return false;
                }

                handle.Dispose();
                handle = new SafeFileHandle(
                    new IntPtr(fileDescriptor),
                    ownsHandle: true);
            }
            else
            {
                return false;
            }

            if (handle.IsInvalid
                || !TryGetHandleMetadataIgnoringTestSeam(handle, out metadata)
                || metadata.Kind != FileSystemObjectKind.Directory)
            {
                handle.Dispose();
                handle = new SafeFileHandle(new IntPtr(-1), ownsHandle: true);
                metadata = default;
                return false;
            }

            return true;
        }
        catch (Exception ex) when (
            ex is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException)
        {
            handle.Dispose();
            handle = new SafeFileHandle(new IntPtr(-1), ownsHandle: true);
            metadata = default;
            return false;
        }
    }

    internal static bool TryOpenDirectoryMetadataRelative(
        SafeFileHandle parentDirectory,
        string leaf,
        bool requestReadControl,
        out SafeFileHandle handle,
        out FileHandleMetadata metadata) =>
        TryOpenDirectoryMetadataRelative(
            parentDirectory,
            leaf,
            requestReadControl,
            requestEnumeration: false,
            out handle,
            out metadata);

    internal static bool TryOpenDirectoryMetadataRelative(
        SafeFileHandle parentDirectory,
        string leaf,
        bool requestReadControl,
        bool requestEnumeration,
        out SafeFileHandle handle,
        out FileHandleMetadata metadata)
    {
        handle = new SafeFileHandle(new IntPtr(-1), ownsHandle: true);

        metadata = default;

        if (parentDirectory is null
            || parentDirectory.IsInvalid
            || parentDirectory.IsClosed
            || string.IsNullOrEmpty(leaf)
            || leaf is "." or ".."
            || leaf.IndexOfAny('/', '\\', '\0') >= 0)
        {
            return false;
        }

        bool parentReferenceAdded = false;

        try
        {
            parentDirectory.DangerousAddRef(ref parentReferenceAdded);

            if (OperatingSystem.IsWindows())
            {
                if (!TryOpenWindowsDirectoryRelative(
                        parentDirectory,
                        leaf,
                        requestReadControl,
                        requestEnumeration,
                        out handle))
                {
                    return false;
                }
            }
            else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                int parentDescriptor = parentDirectory.DangerousGetHandle().ToInt32();

                if (parentDescriptor < 0)
                {
                    return false;
                }

                int flags = OperatingSystem.IsMacOS()
                    ? MacOsOpenDirectory | MacOsOpenNoFollow | MacOsOpenCloseOnExec
                    : LinuxOpenDirectory | LinuxOpenNoFollow | LinuxOpenCloseOnExec;

                int fileDescriptor = OpenAtUnix(
                    parentDescriptor,
                    leaf,
                    flags,
                    mode: 0);

                if (fileDescriptor < 0)
                {
                    return false;
                }

                handle.Dispose();

                handle = new SafeFileHandle(
                    new IntPtr(fileDescriptor),
                    ownsHandle: true);
            }
            else
            {
                return false;
            }

            if (handle.IsInvalid
                || !TryGetHandleMetadata(handle, out metadata)
                || metadata.Kind is not FileSystemObjectKind.Directory)
            {
                handle.Dispose();

                handle = new SafeFileHandle(new IntPtr(-1), ownsHandle: true);

                metadata = default;

                return false;
            }

            return true;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or ObjectDisposedException
                or NotSupportedException)
        {
            handle.Dispose();

            handle = new SafeFileHandle(new IntPtr(-1), ownsHandle: true);

            metadata = default;

            return false;
        }
        finally
        {
            if (parentReferenceAdded)
            {
                parentDirectory.DangerousRelease();
            }
        }
    }

    private static unsafe bool TryOpenWindowsDirectoryRelative(
        SafeFileHandle parentDirectory,
        string leaf,
        bool requestReadControl,
        bool requestEnumeration,
        out SafeFileHandle handle)
    {
        handle = new SafeFileHandle(new IntPtr(-1), ownsHandle: true);

        fixed (char* leafBuffer = leaf)
        {
            UNICODE_STRING objectName = new()
            {
                Length = checked((ushort)(leaf.Length * sizeof(char))),
                MaximumLength = checked((ushort)(leaf.Length * sizeof(char))),
                Buffer = leafBuffer,
            };

            OBJECT_ATTRIBUTES objectAttributes = new()
            {
                Length = (uint)sizeof(OBJECT_ATTRIBUTES),
                RootDirectory = parentDirectory.DangerousGetHandle(),
                ObjectName = &objectName,
                Attributes = ObjectAttributeCaseInsensitive,
            };

            IO_STATUS_BLOCK statusBlock = default;

            uint desiredAccess = ResolveWindowsDirectoryDesiredAccess(
                requestReadControl,
                requestEnumeration);

            int status = NtOpenFile(
                out IntPtr opened,
                desiredAccess,
                &objectAttributes,
                &statusBlock,
                (uint)(FileShare.Read | FileShare.Write | FileShare.Delete),
                FileDirectoryFile
                    | FileOpenReparsePoint
                    | (requestEnumeration ? FileSynchronousIoNonAlert : 0));

            if (status < 0 || opened == IntPtr.Zero || opened == new IntPtr(-1))
            {
                if (opened != IntPtr.Zero && opened != new IntPtr(-1))
                {
                    new SafeFileHandle(opened, ownsHandle: true).Dispose();
                }

                return false;
            }

            handle.Dispose();

            handle = new SafeFileHandle(opened, ownsHandle: true);

            return true;
        }
    }

    private static uint ResolveWindowsDirectoryDesiredAccess(
        bool requestReadControl,
        bool requestEnumeration) =>
        FileReadAttributes
        | FileTraverse
        | (requestReadControl ? ReadControl : 0)
        | (requestEnumeration ? FileReadData | Synchronize : 0);

    internal static SecureFileOpenStatus TryOpenReadOnlyNoFollow(
        string path,
        out SafeFileHandle? handle)
    {
        if (OperatingSystem.IsWindows())
        {
            handle = CreateFile(
                path,
                GenericRead,
                // Delete alongside Read so a caller holding this handle can still rename or unlink the
                // entry it opened. Windows refuses both to everyone while any handle omits
                // FILE_SHARE_DELETE, so without it the marker quarantine rename and the compare-delete
                // both fail against a marker this function opened. Write sharing stays denied, which is
                // the exclusion that matters: nobody may change the bytes this handle proved.
                FileShare.Read | FileShare.Delete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagOpenReparsePoint
                    | FileFlagOverlapped
                    | FileFlagSequentialScan
                    | FileFlagBackupSemantics,
                IntPtr.Zero);

            if (!handle.IsInvalid)
            {
                return SecureFileOpenStatus.Success;
            }

            int error = Marshal.GetLastPInvokeError();

            handle.Dispose();

            handle = null;

            return error switch
            {
                ErrorFileNotFound or ErrorPathNotFound =>
                    SecureFileOpenStatus.NotFound,
                ErrorAccessDenied =>
                    SecureFileOpenStatus.AccessDenied,
                _ => SecureFileOpenStatus.IoError,
            };
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            bool isMacOS = OperatingSystem.IsMacOS();

            int flags = isMacOS
                ? MacOsOpenNoFollow
                    | MacOsOpenNonBlocking
                    | MacOsOpenCloseOnExec
                : LinuxOpenNoFollow
                    | LinuxOpenNonBlocking
                    | LinuxOpenCloseOnExec;

            int fileDescriptor = OpenUnix(
                path,
                flags,
                mode: 0);

            if (fileDescriptor >= 0)
            {
                handle = new SafeFileHandle(
                    new IntPtr(fileDescriptor),
                    ownsHandle: true);

                return SecureFileOpenStatus.Success;
            }

            handle = null;

            int error = Marshal.GetLastPInvokeError();

            return error switch
            {
                UnixErrorNoEntry or UnixErrorNotDirectory =>
                    SecureFileOpenStatus.NotFound,
                UnixErrorPermissionDenied
                    or UnixErrorOperationNotPermitted =>
                    SecureFileOpenStatus.AccessDenied,
                LinuxErrorTooManySymbolicLinks
                    when !isMacOS =>
                    SecureFileOpenStatus.Rejected,
                MacOsErrorTooManySymbolicLinks
                    when isMacOS =>
                    SecureFileOpenStatus.Rejected,
                _ => SecureFileOpenStatus.IoError,
            };
        }

        handle = null;

        return SecureFileOpenStatus.Rejected;
    }

    internal static SecureFileOpenStatus TryOpenReadOnlyNoFollowRelative(
        SafeFileHandle parentDirectory,
        string leaf,
        out SafeFileHandle? handle)
    {
        handle = null;

        if (parentDirectory is null
            || parentDirectory.IsInvalid
            || parentDirectory.IsClosed
            || string.IsNullOrEmpty(leaf)
            || leaf is "." or ".."
            || leaf.IndexOfAny('/', '\\', '\0') >= 0)
        {
            return SecureFileOpenStatus.Rejected;
        }

        bool parentReferenceAdded = false;

        SafeFileHandle? opened = null;

        try
        {
            parentDirectory.DangerousAddRef(ref parentReferenceAdded);

            SecureFileOpenStatus status;

            if (OperatingSystem.IsWindows())
            {
                status = TryOpenWindowsReadOnlyRelative(
                    parentDirectory,
                    leaf,
                    out opened);
            }
            else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                int parentDescriptor = parentDirectory.DangerousGetHandle().ToInt32();

                if (parentDescriptor < 0)
                {
                    return SecureFileOpenStatus.Rejected;
                }

                bool isMacOS = OperatingSystem.IsMacOS();

                int flags = isMacOS
                    ? MacOsOpenNoFollow
                        | MacOsOpenNonBlocking
                        | MacOsOpenCloseOnExec
                    : LinuxOpenNoFollow
                        | LinuxOpenNonBlocking
                        | LinuxOpenCloseOnExec;

                int fileDescriptor = OpenAtUnix(
                    parentDescriptor,
                    leaf,
                    flags,
                    mode: 0);

                if (fileDescriptor < 0)
                {
                    int error = Marshal.GetLastPInvokeError();

                    return MapUnixOpenError(error, isMacOS);
                }

                opened = new SafeFileHandle(
                    new IntPtr(fileDescriptor),
                    ownsHandle: true);

                status = SecureFileOpenStatus.Success;
            }
            else
            {
                return SecureFileOpenStatus.Rejected;
            }

            if (status is not SecureFileOpenStatus.Success || opened is null)
            {
                opened?.Dispose();

                return status;
            }

            if (opened.IsInvalid
                || !TryGetHandleMetadataIgnoringTestSeam(
                    opened,
                    out FileHandleMetadata metadata))
            {
                opened.Dispose();

                return SecureFileOpenStatus.IoError;
            }

            if (metadata.Kind is not FileSystemObjectKind.RegularFile)
            {
                opened.Dispose();

                return SecureFileOpenStatus.Rejected;
            }

            handle = opened;

            opened = null;

            return SecureFileOpenStatus.Success;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or ObjectDisposedException
                or NotSupportedException)
        {
            return SecureFileOpenStatus.IoError;
        }
        finally
        {
            opened?.Dispose();

            if (parentReferenceAdded)
            {
                parentDirectory.DangerousRelease();
            }
        }
    }

    private static SecureFileOpenStatus MapUnixOpenError(
        int error,
        bool isMacOS) =>
        error switch
        {
            UnixErrorNoEntry or UnixErrorNotDirectory =>
                SecureFileOpenStatus.NotFound,
            UnixErrorPermissionDenied
                or UnixErrorOperationNotPermitted =>
                SecureFileOpenStatus.AccessDenied,
            LinuxErrorTooManySymbolicLinks
                when !isMacOS =>
                SecureFileOpenStatus.Rejected,
            MacOsErrorTooManySymbolicLinks
                when isMacOS =>
                SecureFileOpenStatus.Rejected,
            _ => SecureFileOpenStatus.IoError,
        };

    private static unsafe SecureFileOpenStatus TryOpenWindowsReadOnlyRelative(
        SafeFileHandle parentDirectory,
        string leaf,
        out SafeFileHandle? handle)
    {
        handle = null;

        fixed (char* leafBuffer = leaf)
        {
            UNICODE_STRING objectName = new()
            {
                Length = checked((ushort)(leaf.Length * sizeof(char))),
                MaximumLength = checked((ushort)(leaf.Length * sizeof(char))),
                Buffer = leafBuffer,
            };

            OBJECT_ATTRIBUTES objectAttributes = new()
            {
                Length = (uint)sizeof(OBJECT_ATTRIBUTES),
                RootDirectory = parentDirectory.DangerousGetHandle(),
                ObjectName = &objectName,
                Attributes = ObjectAttributeCaseInsensitive,
            };

            IO_STATUS_BLOCK statusBlock = default;

            IntPtr opened = IntPtr.Zero;

            int status = NtOpenFile(
                out opened,
                FileReadData | FileReadAttributes | Synchronize,
                &objectAttributes,
                &statusBlock,
                (uint)(FileShare.Read | FileShare.Write | FileShare.Delete),
                FileNonDirectoryFile | FileOpenReparsePoint);

            if (status < 0 || opened == IntPtr.Zero || opened == new IntPtr(-1))
            {
                if (opened != IntPtr.Zero && opened != new IntPtr(-1))
                {
                    new SafeFileHandle(opened, ownsHandle: true).Dispose();
                }

                // The DOS conversion collapses this into access denied, losing the distinction the
                // caller needs to reopen the same retained entry as a directory.
                if (status == StatusFileIsADirectory)
                {
                    return SecureFileOpenStatus.Rejected;
                }

                uint error = RtlNtStatusToDosError(status);

                return error switch
                {
                    ErrorFileNotFound or ErrorPathNotFound =>
                        SecureFileOpenStatus.NotFound,
                    ErrorAccessDenied =>
                        SecureFileOpenStatus.AccessDenied,
                    ErrorStoppedOnSymlink
                        or ErrorCantAccessFile
                        or ErrorDirectory =>
                        SecureFileOpenStatus.Rejected,
                    _ => SecureFileOpenStatus.IoError,
                };
            }

            handle = new SafeFileHandle(opened, ownsHandle: true);

            return SecureFileOpenStatus.Success;
        }
    }

    private static bool TryGetWindowsPathMetadata(
        string path,
        out FileHandleMetadata metadata)
    {
        metadata = default;

        try
        {
            using SafeFileHandle handle = CreateFile(
                path,
                FileReadAttributes,
                FileShare.Read | FileShare.Write | FileShare.Delete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero);

            return !handle.IsInvalid
                && TryGetWindowsHandleMetadata(handle, out metadata);
        }
        catch (Exception ex) when (
            ex is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryGetWindowsPathMetadataNoFollow(
        string path,
        out FileHandleMetadata metadata)
    {
        metadata = default;

        try
        {
            // The managed move into a private quarantine can succeed even when the raw Win32
            // metadata call needs an extended path to open the relocated file. Preserve the
            // no-follow flags and use the normalized DOS or UNC spelling for that native call.
            string fullPath = Path.GetFullPath(path);

            if (fullPath.Length >= 260
                && !fullPath.StartsWith(WindowsExtendedPathPrefix, StringComparison.Ordinal)
                && !fullPath.StartsWith(@"\\.\", StringComparison.Ordinal)
                && !fullPath.StartsWith(@"\??\", StringComparison.Ordinal))
            {
                path = fullPath.StartsWith(@"\\", StringComparison.Ordinal)
                    ? WindowsExtendedUncPrefix + fullPath[2..]
                    : WindowsExtendedPathPrefix + fullPath;
            }

            using SafeFileHandle handle = CreateFile(
                path,
                FileReadAttributes,
                FileShare.Read | FileShare.Write | FileShare.Delete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);

            return !handle.IsInvalid
                && TryGetWindowsHandleMetadata(
                    handle,
                    out metadata);
        }
        catch (Exception ex) when (
            ex is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryGetWindowsHandleMetadata(
        SafeFileHandle handle,
        out FileHandleMetadata metadata)
    {
        metadata = default;

        if (!GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION info))
        {
            return false;
        }

        ulong fileId = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;

        FileHandleIdentity identity = new(info.dwVolumeSerialNumber, fileId);

        // The 64-bit file index above is the low half of the file's real id, and on ReFS and Dev Drive
        // volumes (128-bit ids) two different files can share it. FileIdInfo carries the whole id; a
        // filesystem that does not answer it keeps the legacy identity, as every handle did before.
        if (TryGetWindowsFileIdInfo(handle, out FILE_ID_INFO wide))
        {
            identity = ResolveWindowsFileIdInfoIdentity(
                identity,
                wide.VolumeSerialNumber,
                wide.FileIdLow,
                wide.FileIdHigh);
        }

        metadata = new FileHandleMetadata(
            identity,
            info.nNumberOfLinks,
            ClassifyWindowsAttributes(info.dwFileAttributes));

        return true;
    }

    private static bool TryGetWindowsFileIdInfo(
        SafeFileHandle handle,
        out FILE_ID_INFO info) =>
        GetFileInformationByHandleEx(
            handle,
            FileIdInfoClass,
            out info,
            FileIdInfoSize);

    private static bool TryGetUnixPathMetadata(
        string path,
        out FileHandleMetadata metadata)
    {
        metadata = default;

        unsafe
        {
            Span<byte> buffer = stackalloc byte[StatBufferSize];

            fixed (byte* bufferPtr = buffer)
            {
                if (stat(path, bufferPtr) != 0)
                {
                    return false;
                }

                return TryReadUnixFileMetadata(
                    buffer,
                    OperatingSystem.IsMacOS(),
                    RuntimeInformation.ProcessArchitecture,
                    out metadata);
            }
        }
    }

    // Darwin arm64 struct stat.st_flags (UF_IMMUTABLE). Other layouts cannot
    // certify a sealed Metamagic fixture.
    internal static unsafe bool IsUserImmutable(string path)
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64) return false;

        Span<byte> buffer = stackalloc byte[StatBufferSize];

        fixed (byte* bytes = buffer)
        {
            return lstat(path, bytes) == 0 && (BinaryPrimitives.ReadUInt32LittleEndian(buffer[116..]) & 2) != 0;
        }
    }

    private static bool TryGetUnixPathMetadataNoFollow(
        string path,
        out FileHandleMetadata metadata)
    {
        metadata = default;

        unsafe
        {
            Span<byte> buffer = stackalloc byte[StatBufferSize];

            fixed (byte* bufferPtr = buffer)
            {
                if (lstat(path, bufferPtr) != 0)
                {
                    return false;
                }

                return TryReadUnixFileMetadata(
                    buffer,
                    OperatingSystem.IsMacOS(),
                    RuntimeInformation.ProcessArchitecture,
                    out metadata);
            }
        }
    }

    private static bool TryGetUnixHandleMetadata(
        SafeFileHandle handle,
        out FileHandleMetadata metadata)
    {
        metadata = default;

        int fd = handle.DangerousGetHandle().ToInt32();

        if (fd < 0)
        {
            return false;
        }

        unsafe
        {
            Span<byte> buffer = stackalloc byte[StatBufferSize];

            fixed (byte* bufferPtr = buffer)
            {
                if (fstat(fd, bufferPtr) != 0)
                {
                    return false;
                }

                return TryReadUnixFileMetadata(
                    buffer,
                    OperatingSystem.IsMacOS(),
                    RuntimeInformation.ProcessArchitecture,
                    out metadata);
            }
        }
    }

    private static bool TryReadUnixFileMetadata(
        ReadOnlySpan<byte> buffer,
        bool isMacOS,
        Architecture architecture,
        out FileHandleMetadata metadata)
    {
        metadata = default;

        if (!BitConverter.IsLittleEndian)
        {
            return false;
        }

        if (isMacOS)
        {
            // Only the arm64 layout is read. The plain `stat` symbol on macOS x64 is the legacy struct with
            // a 32-bit inode, whose fields sit at different offsets than the 64-bit-inode layout parsed
            // below; reading it this way would fabricate an identity from the wrong bytes. x64 is not a
            // shipping RID, so it fails closed rather than carrying a second layout nobody can verify.
            if (architecture is not Architecture.Arm64
                || buffer.Length < MacOsStatMinimumSize)
            {
                return false;
            }

            metadata = new FileHandleMetadata(
                new FileHandleIdentity(
                    BinaryPrimitives.ReadUInt32LittleEndian(buffer),
                    BinaryPrimitives.ReadUInt64LittleEndian(buffer[8..])),
                BinaryPrimitives.ReadUInt16LittleEndian(buffer[6..]),
                ClassifyUnixMode(
                    BinaryPrimitives.ReadUInt16LittleEndian(buffer[4..])));

            return true;
        }

        switch (architecture)
        {
            case Architecture.X64 when buffer.Length >= LinuxX64StatMinimumSize:
                metadata = new FileHandleMetadata(
                    new FileHandleIdentity(
                        BinaryPrimitives.ReadUInt64LittleEndian(buffer),
                        BinaryPrimitives.ReadUInt64LittleEndian(buffer[8..])),
                    BinaryPrimitives.ReadUInt64LittleEndian(buffer[16..]),
                    ClassifyUnixMode(
                        BinaryPrimitives.ReadUInt32LittleEndian(buffer[24..])));
                return true;
            case Architecture.Arm64 when buffer.Length >= LinuxArm64StatMinimumSize:
                metadata = new FileHandleMetadata(
                    new FileHandleIdentity(
                        BinaryPrimitives.ReadUInt64LittleEndian(buffer),
                        BinaryPrimitives.ReadUInt64LittleEndian(buffer[8..])),
                    BinaryPrimitives.ReadUInt32LittleEndian(buffer[20..]),
                    ClassifyUnixMode(
                        BinaryPrimitives.ReadUInt32LittleEndian(buffer[16..])));
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// The kind a Windows file-attribute word stands for. The reparse-point attribute decides before the
    /// directory one, so every entry that carries it is <see cref="FileSystemObjectKind.Other"/>: a
    /// symbolic link, a junction, and the reparse points that name no other location alike. The reparse
    /// tag is never read, so telling those apart is left to the caller. An entry whose attribute a file
    /// system filter hides (a file compressed in place, as <c>compact.exe /exe</c> does) never reaches
    /// that branch and reads as an ordinary file.
    /// </summary>
    internal static FileSystemObjectKind ClassifyWindowsAttributes(
        uint attributes)
    {
        const uint directory = 0x10;

        const uint device = 0x40;

        const uint reparsePoint = 0x400;

        if ((attributes & reparsePoint) != 0)
        {
            return FileSystemObjectKind.Other;
        }

        if ((attributes & directory) != 0)
        {
            return FileSystemObjectKind.Directory;
        }

        return (attributes & device) != 0
            ? FileSystemObjectKind.Other
            : FileSystemObjectKind.RegularFile;
    }

    private static FileSystemObjectKind ClassifyUnixMode(uint mode) =>
        (mode & 0xF000U) switch
        {
            0x8000U => FileSystemObjectKind.RegularFile,
            0x4000U => FileSystemObjectKind.Directory,
            _ => FileSystemObjectKind.Other,
        };

    private const int StatBufferSize = 256;

    private const int MacOsStatMinimumSize = 16;

    private const int MacOsAccessMetadataMinimumSize = 20;

    private const int LinuxX64StatMinimumSize = 28;

    private const int LinuxX64AccessMetadataMinimumSize = 32;

    private const int LinuxArm64StatMinimumSize = 24;

    private const int LinuxArm64AccessMetadataMinimumSize = 28;

    private const uint UnixPermissionBits = 0x0FFF;

    private const uint FileReadAttributes = 0x0080;

    private const uint FileReadData = 0x0001;

    private const uint FileTraverse = 0x0020;

    private const uint ReadControl = 0x00020000;

    private const uint GenericRead = 0x80000000;

    private const uint Synchronize = 0x00100000;

    private const uint OpenExisting = 3;

    private const uint FileFlagBackupSemantics = 0x02000000;

    private const uint FileFlagOpenReparsePoint = 0x00200000;

    private const uint FileFlagSequentialScan = 0x08000000;

    private const uint FileFlagOverlapped = 0x40000000;

    /// <summary><c>FILE_INFO_BY_HANDLE_CLASS.FileIdInfo</c>.</summary>
    private const int FileIdInfoClass = 18;

    /// <summary>The native <c>FILE_ID_INFO</c> size; <c>Windows_file_id_info_layout_matches_native_FILE_ID_INFO</c> pins it.</summary>
    private const uint FileIdInfoSize = 24;

    private const uint FileDirectoryFile = 0x00000001;

    private const uint FileNonDirectoryFile = 0x00000040;

    private const uint FileSynchronousIoNonAlert = 0x00000020;

    private const uint FileOpenReparsePoint = 0x00200000;

    private const uint ObjectAttributeCaseInsensitive = 0x00000040;

    private const int ErrorFileNotFound = 2;

    private const int ErrorPathNotFound = 3;

    private const int ErrorAccessDenied = 5;

    private const int StatusFileIsADirectory = unchecked((int)0xC00000BA);

    private const uint ErrorDirectory = 267;

    private const uint ErrorStoppedOnSymlink = 681;

    private const uint ErrorCantAccessFile = 1920;

    private const int LinuxOpenDirectory = 0x00010000;

    private const int LinuxOpenNonBlocking = 0x00000800;

    private const int LinuxOpenCloseOnExec = 0x00080000;

    private const int LinuxOpenNoFollow = 0x00020000;

    private const int MacOsOpenDirectory = 0x00100000;

    private const int MacOsOpenNonBlocking = 0x00000004;

    private const int MacOsOpenCloseOnExec = 0x01000000;

    private const int MacOsOpenNoFollow = 0x00000100;

    private const int UnixErrorOperationNotPermitted = 1;

    private const int UnixErrorNoEntry = 2;

    private const int UnixErrorPermissionDenied = 13;

    private const int UnixErrorNotDirectory = 20;

    private const int LinuxErrorTooManySymbolicLinks = 40;

    private const int MacOsErrorTooManySymbolicLinks = 62;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime
    {
        public uint dwLowDateTime;

        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint dwFileAttributes;

        public NativeFileTime ftCreationTime;

        public NativeFileTime ftLastAccessTime;

        public NativeFileTime ftLastWriteTime;

        public uint dwVolumeSerialNumber;

        public uint nFileSizeHigh;

        public uint nFileSizeLow;

        public uint nNumberOfLinks;

        public uint nFileIndexHigh;

        public uint nFileIndexLow;
    }

    /// <summary>
    /// <c>FILE_ID_INFO</c>: the 64-bit volume serial and the 128-bit <c>FILE_ID_128</c>, which Windows
    /// defines as a little-endian 128-bit integer, so its low half is the first eight bytes.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ID_INFO
    {
        public ulong VolumeSerialNumber;

        public ulong FileIdLow;

        public ulong FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct UNICODE_STRING
    {
        public ushort Length;

        public ushort MaximumLength;

        public char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct OBJECT_ATTRIBUTES
    {
        public uint Length;

        public IntPtr RootDirectory;

        public UNICODE_STRING* ObjectName;

        public uint Attributes;

        public IntPtr SecurityDescriptor;

        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_STATUS_BLOCK
    {
        public IntPtr Status;

        public nuint Information;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(
        SafeFileHandle hFile,
        int fileInformationClass,
        out FILE_ID_INFO lpFileInformation,
        uint dwBufferSize);

    [LibraryImport(
        "kernel32.dll",
        EntryPoint = "CreateFileW",
        SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        FileShare dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtOpenFile(
        out IntPtr fileHandle,
        uint desiredAccess,
        OBJECT_ATTRIBUTES* objectAttributes,
        IO_STATUS_BLOCK* ioStatusBlock,
        uint shareAccess,
        uint openOptions);

    [LibraryImport("ntdll.dll")]
    private static partial uint RtlNtStatusToDosError(int status);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int stat(string path, byte* buf);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int lstat(string path, byte* buf);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int fstat(int fd, byte* buf);

    [LibraryImport(
        "libc",
        EntryPoint = "open",
        SetLastError = true,
        StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenUnix(
        string path,
        int flags,
        uint mode);

    [LibraryImport(
        "libc",
        EntryPoint = "openat",
        SetLastError = true,
        StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenAtUnix(
        int directoryFileDescriptor,
        string path,
        int flags,
        uint mode);
}
