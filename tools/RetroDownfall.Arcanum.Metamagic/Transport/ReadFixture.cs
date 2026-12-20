using System.Text;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Transport;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Transport
{
    internal static bool FixtureUnchanged(string workspace, Dictionary<string, string> files)
    {
        try
        {
            var expected = new HashSet<string>(files.Keys, StringComparer.Ordinal) { "docs" };

            var directories = new Stack<DirectoryInfo>();

            directories.Push(new DirectoryInfo(workspace));

            while (directories.TryPop(out var parent))
            {
                if (parent.LinkTarget is not null) return false;

                foreach (var entry in parent.EnumerateFileSystemInfos())
                {
                    var path = Path.GetRelativePath(workspace, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');

                    if (entry.LinkTarget is not null || !expected.Remove(path)) return false;

                    if (entry is DirectoryInfo directory && path == "docs") directories.Push(directory);
                    else if (!files.TryGetValue(path, out var value) ||
                        !File.ReadAllBytes(entry.FullName).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(value + "\n"))) return false;
                }
            }

            return expected.Count == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

internal sealed class ReadFixture : IDisposable
{
    private readonly Dictionary<string, string> _files;

    internal string Root { get; }

    internal string Workspace { get; }

    internal string Profile { get; }

    internal ReadFixture(string mode, Dictionary<string, string> files)
    {
        _files = files;

        Root = CanonicalPath(Directory.CreateTempSubdirectory("metamagic-read-").FullName);

        Workspace = Path.Combine(Root, "workspace");

        Profile = Path.Combine(Root, "arcanum-tests", mode, "profile", ".config", "arcanum");

        try
        {
            Directory.CreateDirectory(Path.Combine(Workspace, "docs"));

            foreach (var (path, value) in files)
            {
                Require(!Path.IsPathRooted(path) && !path.Split('/', '\\').Contains(".."), "fixturePath");

                string file = Path.Combine(Workspace, path);

                File.WriteAllText(file, value + "\n");

                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead);
            }
        }
        catch
        {
            Dispose();

            throw;
        }
    }

    internal bool Unchanged() => FixtureUnchanged(Workspace, _files);

    internal async Task<string> CreateSessionAsync(InstalledHost host, string title, CancellationToken token)
    {
        var session = await PayloadAsync(host.Port, "/api/sessions", host.Key, token, new JsonObject { ["title"] = title }, 10);

        return session["id"].Text();
    }

    internal JsonObject Turn(string prompt, string model, string session, bool parallel, int seed, int budget, string? effort)
    {
        var reasoning = new JsonObject { ["output"] = "none" };

        if (effort is not null) reasoning["effort"] = effort;

        return new JsonObject
        {
            ["prompt"] = prompt, ["model"] = model, ["sessionId"] = session, ["workingDirectory"] = Workspace,
            ["skipSpellRouting"] = true, ["unattendedMode"] = true, ["parallelToolCalls"] = parallel,
            ["temperature"] = 0, ["seed"] = seed, ["maxOutputTokens"] = budget, ["reasoning"] = reasoning
        };
    }

    internal static bool CaptureFailure(Exception error) => ProbeEvidence.Missing(error) ||
        error is TimeoutException or OperationCanceledException or UnauthorizedAccessException or System.ComponentModel.Win32Exception;

    internal static string SafeError(Exception error) => error switch
    {
        InvalidDataException when error.Message.Length is > 0 and <= 96 &&
            error.Message.All(c => char.IsAsciiLetterOrDigit(c) || c == '.') => error.Message,
        TimeoutException or OperationCanceledException => "timeout",
        _ => "observationUnavailable"
    };

    public void Dispose() => Directory.Delete(Root, true);
}
