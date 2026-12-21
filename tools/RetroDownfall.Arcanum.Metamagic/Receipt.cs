using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>A new private directory is the durable claim. No recovery path enters the paid delegate.</summary>
internal static partial class Receipt
{
    private const int Limit = 8_388_608;

    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static bool Identity(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private static void VerifyDirectory(string path)
    {
        var info = new DirectoryInfo(path);

        Wire.Require(info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0, "privateDirectoryRequired");

        if (!OperatingSystem.IsWindows()) Wire.Require((info.UnixFileMode & ~Private) == 0, "privateDirectoryRequired");
    }

    internal static JsonObject Inspect(string path) => Read(path, null);

    private static JsonObject Read(string path, string? expected, MacDirectory? held = null)
    {
        VerifyDirectory(path);

        using var acquired = held is null ? MacDirectory.Acquire(path) : null;

        var directory = held ?? acquired;

        var info = new FileInfo(Path.Join(path, "result"));

        if (!info.Exists) return new() { ["outcome"] = "reconciliationRequired" };

        Wire.Require(info.LinkTarget is null && info.Length is > 0 and <= Limit, "invalidReceipt");

        using var stream = directory?.OpenResult() ?? info.OpenRead();

        var data = new byte[info.Length];

        stream.ReadExactly(data);

        Wire.Require(stream.ReadByte() == -1, "receiptSize");

        var saved = Wire.Parse(new UTF8Encoding(false, true).GetString(data));

        var pin = saved["pin"].Text();

        var body = saved["report"]!.AsObject();

        Wire.Require(Identity(pin) && (expected is null || pin == expected)
            && saved["checksum"].Text() == Wire.Digest(new JsonArray(pin, body.DeepClone())), "changedReceipt");

        return body;
    }

    internal static JsonObject Execute(string path, string pin, Func<Func<bool>, JsonObject> work)
    {
        Wire.Require(Identity(pin), "invocation");

        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        if (Directory.Exists(path)) return Read(path, pin);

        string parent = Path.GetDirectoryName(path) ?? throw new InvalidDataException("owner");

        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

        var draft = Path.Join(parent, ".metamagic-" + id);

        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(draft);
        else Directory.CreateDirectory(draft, Private);

        try
        {
            Write(Path.Join(draft, "owner"), Encoding.ASCII.GetBytes(id));

            Flush(draft);

            try
            {
                Directory.Move(draft, path);
            }
            catch (IOException) when (Directory.Exists(path))
            {
                return Read(path, pin);
            }
        }
        finally
        {
            if (Directory.Exists(draft)) Directory.Delete(draft, true);
        }

        Flush(parent);

        VerifyDirectory(path);

        using var directory = MacDirectory.Acquire(path);

        using var lease = directory is null ? Lease(path) : null;

        bool Fence()
        {
            try
            {
                VerifyDirectory(path);

                var owner = new FileInfo(Path.Join(path, "owner"));

                return (directory is null || directory.Matches(path)) && owner.Exists && owner.LinkTarget is null && owner.Length == 64 && File.ReadAllText(owner.FullName) == id;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        if (!Fence()) throw new IOException("lostOwnership");

        var report = work(Fence);

        var saved = new JsonObject
        {
            ["pin"] = pin,
            ["checksum"] = Wire.Digest(new JsonArray(pin, report.DeepClone())),
            ["report"] = report.DeepClone(),
        };

        var bytes = Encoding.UTF8.GetBytes(Wire.Canonical(saved));

        Wire.Require(bytes.Length <= Limit, "receiptSize");

        if (!Fence()) throw new IOException("lostOwnership");

        var pending = Path.Join(path, "pending");

        if (directory is not null) directory.WritePending(bytes);
        else Write(pending, bytes);

        if (!Fence()) throw new IOException("lostOwnership");

        if (directory is not null) directory.Publish();
        else File.Move(pending, Path.Join(path, "result"));

        return report;
    }

    private static FileStream Lease(string directory) => new(Path.Join(directory, "lease"), FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough);

    internal static void Erase(string path)
    {
        VerifyDirectory(path);

        using var directory = MacDirectory.Acquire(path);

        var owner = new FileInfo(Path.Join(path, "owner"));

        if (owner.Exists)
        {
            Wire.Require(owner.LinkTarget is null && owner.Length == 64 && Identity(File.ReadAllText(owner.FullName)), "owner");
        }
        else
        {
            // A historical state has no marker. Only a fully validated legacy result identifies it.
            Wire.Require(File.Exists(Path.Join(path, "result")) && !File.Exists(Path.Join(path, "pending")), "owner");

            Read(path, null, directory);
        }

        if (directory is not null)
        {
            directory.Erase();

            return;
        }

        using var lease = Lease(path);

        File.Delete(Path.Join(path, "pending"));

        File.Delete(Path.Join(path, "result"));
    }

    private static void Write(string path, byte[] data)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.WriteThrough,
        };

        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using var target = new FileStream(path, options);

        target.Write(data);

        target.Flush(true);
    }

    // POSIX directory entries need their own durability barrier after rename.
    private static void Flush(string path)
    {
        if (OperatingSystem.IsWindows()) return;

        int fd = Open(path, 0);

        if (fd < 0) throw new IOException("directoryOpen");

        try
        {
            if (Sync(fd) != 0) throw new IOException("directorySync");
        }
        finally
        {
            Close(fd);
        }
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync")]
    private static partial int Sync(int descriptor);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int descriptor);
}
