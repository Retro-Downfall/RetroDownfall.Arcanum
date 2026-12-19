using System.Diagnostics;
using System.Runtime.Versioning;

namespace RetroDownfall.Arcanum.Tests.Support;

/// <summary>Exercise a real directory reparse point without requiring Windows symlink privileges.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsTestJunction
{
    internal static void Create(string link, string target)
    {
        string parent = Path.GetDirectoryName(link)!;

        string name = Path.GetFileName(link);

        string sibling = Path.GetFileName(target);

        Assert.Equal(Path.GetDirectoryName(parent), Path.GetDirectoryName(target));

        Assert.Matches("^[a-zA-Z0-9-]+$", name);

        Assert.Matches("^[a-zA-Z0-9-]+$", sibling);

        using System.Diagnostics.Process junction = System.Diagnostics.Process.Start(new ProcessStartInfo(
            Path.Combine(System.Environment.SystemDirectory, "cmd.exe"), $@"/d /c mklink /J {name} ..\{sibling}")
        {
            WorkingDirectory = parent,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        })!;

        if (!junction.WaitForExit(30000))
        {
            junction.Kill(entireProcessTree: true);

            Assert.Fail("The junction setup timed out.");
        }

        Assert.True(junction.ExitCode == 0, junction.StandardError.ReadToEnd());

        Assert.Equal(Path.GetFullPath(target), Directory.ResolveLinkTarget(link, returnFinalTarget: true)?.FullName);
    }
}
