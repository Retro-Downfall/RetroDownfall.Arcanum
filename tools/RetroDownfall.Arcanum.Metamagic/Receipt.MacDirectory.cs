using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Receipt
{
    // Darwin keeps the leased directory open across the entire paid run, including atomic publication.
    private sealed partial class MacDirectory(SafeFileHandle handle) : IDisposable
    {
        private const int NoFollow = 0x100, DirectoryOnly = 0x100000, CloseOnExec = 0x1000000;

        private const int NonBlocking = 4, WriteOnly = 1, Create = 0x200, Exclusive = 0x800;

        private const int FileModeMask = 0xf000, RegularFile = 0x8000, GroupAndOther = 0x3f;

        private int Descriptor => handle.DangerousGetHandle().ToInt32();

        [StructLayout(LayoutKind.Explicit, Size = 144)]
        private struct DarwinStat
        {
            [FieldOffset(0)] internal uint Device;

            [FieldOffset(4)] internal ushort Mode;

            [FieldOffset(8)] internal ulong Inode;

            [FieldOffset(16)] internal uint User;
        }

        internal static MacDirectory? Acquire(string path)
        {
            if (!OperatingSystem.IsMacOS()) return null;

            int fd = Open(path, DirectoryOnly | NoFollow | CloseOnExec);

            if (fd < 0) throw new IOException("openDirectory");

            var lease = new MacDirectory(new SafeFileHandle(fd, ownsHandle: true));

            try
            {
                const int exclusiveNonblocking = 2 | 4;

                if (Flock(fd, exclusiveNonblocking) != 0 || !lease.Matches(path)) throw new IOException("ownerBusy");

                return lease;
            }
            catch
            {
                lease.Dispose();

                throw;
            }
        }

        internal bool Matches(string path) => FStat(Descriptor, out var opened) == 0 && LStat(path, out var current) == 0
            && opened.Device == current.Device && opened.Inode == current.Inode && opened.User == GetEffectiveUser()
            && (opened.Mode & GroupAndOther) == 0;

        internal FileStream OpenResult()
        {
            int fd = OpenAt(Descriptor, "result", NonBlocking | NoFollow | CloseOnExec);

            if (fd < 0) throw new IOException("readResult");

            if (FStat(fd, out var status) != 0 || (status.Mode & FileModeMask) != RegularFile || status.User != GetEffectiveUser())
            {
                Close(fd);

                throw new InvalidDataException("invalidReceipt");
            }

            return new FileStream(new SafeFileHandle(fd, ownsHandle: true), FileAccess.Read);
        }

        internal void WritePending(byte[] bytes)
        {
            // Apple's arm64 variadic openat ABI places the creation mode in the first stack slot.
            const int flags = WriteOnly | Create | Exclusive | NoFollow | CloseOnExec;

            const int ownerReadWrite = 0x180;

            int fd = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? CreateAtArm64(Descriptor, "pending", flags, 0, 0, 0, 0, 0, ownerReadWrite)
                : CreateAt(Descriptor, "pending", flags, ownerReadWrite);

            if (fd < 0) throw new IOException("createPending");

            using var target = new FileStream(new SafeFileHandle(fd, ownsHandle: true), FileAccess.Write);

            target.Write(bytes);

            target.Flush(true);
        }

        internal void Publish()
        {
            const int renameExclusive = 4;

            if (Rename(Descriptor, "pending", Descriptor, "result", renameExclusive) != 0 || Sync(Descriptor) != 0)
                throw new IOException("publishResult");
        }

        internal void Erase()
        {
            foreach (string file in new[] { "pending", "result" })
            {
                if (Unlink(Descriptor, file, 0) != 0 && Marshal.GetLastPInvokeError() != 2) throw new IOException("erase");
            }

            if (Sync(Descriptor) != 0) throw new IOException("eraseSync");
        }

        public void Dispose() => handle.Dispose();

        [LibraryImport("libc", EntryPoint = "flock")]
        private static partial int Flock(int fd, int flags);

        [LibraryImport("libc", EntryPoint = "geteuid")]
        private static partial uint GetEffectiveUser();

        [LibraryImport("libc", EntryPoint = "fstat")]
        private static partial int FStat(int fd, out DarwinStat stats);

        [LibraryImport("libc", EntryPoint = "lstat", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int LStat(string path, out DarwinStat stats);

        [LibraryImport("libc", EntryPoint = "openat", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int OpenAt(int fd, string name, int flags);

        [LibraryImport("libc", EntryPoint = "openat", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int CreateAt(int fd, string name, int flags, int mode);

        [LibraryImport("libc", EntryPoint = "openat", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int CreateAtArm64(int fd, string name, int flags, int x3, int x4, int x5, int x6, int x7, int mode);

        [LibraryImport("libc", EntryPoint = "renameatx_np", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int Rename(int fd, string source, int destination, string target, int flags);

        [LibraryImport("libc", EntryPoint = "unlinkat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        private static partial int Unlink(int fd, string name, int flags);
    }
}
