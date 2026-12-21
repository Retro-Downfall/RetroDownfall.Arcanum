using System.Security;
using RetroDownfall.Arcanum.Infrastructure.Security;

namespace RetroDownfall.Arcanum.Infrastructure.Mcp;

/// <summary>In-process identity of an observed input in the isolated qualification workspace.</summary>
internal sealed record NativeReadFileInput(
    string WorkspaceRoot,
    string RelativePath,
    FileHandleIdentity RootIdentity,
    FileHandleIdentity FileIdentity,
    long Length,
    long LastWriteUtcTicks)
{
    internal static NativeReadFileInput? TryCapture(string workspaceRoot, string relativePath)
    {
        if (!Path.IsPathFullyQualified(workspaceRoot) || Path.IsPathRooted(relativePath) || string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        try
        {
            string absolutePath = Path.GetFullPath(relativePath.Trim(), workspaceRoot);

            if (!SandboxedFileIo.TryOpenForRead(workspaceRoot, absolutePath, out FileStream? opened, out _))
            {
                return null;
            }

            using (opened)
            {
                // Metadata only. The successor's bytes become input only after native admission.
                return CaptureOpened(workspaceRoot, relativePath, absolutePath, opened);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            return null;
        }
    }

    internal static NativeReadFileInput? CaptureOpened(
        string workspaceRoot,
        string relativePath,
        string absolutePath,
        FileStream opened)
    {
        try
        {
            if (!WorkspacePathPolicy.TryCanonicalize(workspaceRoot, out string? canonicalRoot, out bool rootExists)
                || !rootExists
                || !FileHandleIdentityInterop.TryOpenDirectoryMetadata(canonicalRoot, out var rootHandle, out FileHandleMetadata root))
            {
                return null;
            }

            using (rootHandle)
            {
                var handle = opened.SafeFileHandle;

                if (!FileHandleIdentityInterop.TryGetHandleKernelPath(rootHandle, out string? kernelRoot)
                    || !FileHandleIdentityInterop.TryGetHandleKernelPath(handle, out string? openedPath)
                    || !WorkspacePathPolicy.IsPathUnderWorkspace(kernelRoot, openedPath)
                    || !WorkspacePathPolicy.IsPathUnderWorkspaceWithSymlinkCheck(workspaceRoot, absolutePath, out string? resolved)
                    || resolved is null
                    || !FileHandleIdentityInterop.TryGetPathMetadata(resolved, out FileHandleMetadata named)
                    || named.Kind != FileSystemObjectKind.RegularFile
                    || named.HardLinkCount != 1
                    || !SecureFileReader.TryValidateRegularFileHandle(handle, named.Identity, out _))
                {
                    return null;
                }

                return new(
                    canonicalRoot,
                    relativePath,
                    root.Identity,
                    named.Identity,
                    RandomAccess.GetLength(handle),
                    File.GetLastWriteTimeUtc(handle).Ticks);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            return null;
        }
    }

    internal bool IsCurrent() => Equals(TryCapture(WorkspaceRoot, RelativePath));
}

internal sealed record NativeReadFileEvidence(NativeReadFileInput Input, int StartLine, int EndLine)
{
    // Only a terminal sequence callback may settle on a shorter, intact suffix.
    internal int? VerifiedLastLine { get; init; }
}

/// <summary>
/// Single-call evidence passed through the host's private invocation binding. It never appears in MCP
/// arguments, tool output or the model transcript. The caller still owns durable invocation settlement.
/// </summary>
internal sealed class NativeReadFileObservation(
    NativeReadFileInput? expectedInput,
    NativeReadFileInput? prerequisiteInput)
{
    internal NativeReadFileObservation(NativeReadFileInput? expectedInput = null)
        : this(expectedInput, null)
    {
    }

    private NativeReadFileEvidence? _completed;

    private int _inputRejected;

    private int _dispatched;

    internal bool Dispatched => Volatile.Read(ref _dispatched) != 0;

    internal void MarkDispatched() => Volatile.Write(ref _dispatched, 1);

    // The host supplies this check only for a qualified successor, never as tool arguments.
    internal Func<CancellationToken, Task<bool>>? CheckAuthority { get; init; }

    internal NativeReadFileInput? ExpectedInput { get; } = expectedInput;

    internal bool AllowTerminalEof { get; init; }

    internal NativeReadFileInput? PrerequisiteInput { get; } = prerequisiteInput;

    internal IReadOnlyList<NativeReadFileInput> Ancestors { get; init; } = [];

    internal NativeReadFileEvidence? Completed => Volatile.Read(ref _completed);

    internal bool InputRejected => Volatile.Read(ref _inputRejected) != 0;

    internal void RecordCompleted(NativeReadFileEvidence evidence) =>
        _ = Interlocked.CompareExchange(ref _completed, evidence, null);

    internal void RejectInput() => Volatile.Write(ref _inputRejected, 1);
}
