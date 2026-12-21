using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RetroDownfall.Arcanum.Cli.UX;

/// <summary>ConPTY consumes bracketed paste markers in its default console key mode.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsTerminalInput : IDisposable
{
    private const uint EnableVirtualTerminalInput = 0x0200;

    private readonly nint _input;

    private readonly uint _previous;

    private WindowsTerminalInput(nint input, uint previous)
    {
        _input = input;

        _previous = previous;
    }

    public static WindowsTerminalInput? Begin()
    {
        nint input = GetStdHandle(-10);

        if (GetConsoleMode(input, out uint mode) == 0 || (mode & EnableVirtualTerminalInput) != 0)
        {
            return null;
        }

        return SetConsoleMode(input, mode | EnableVirtualTerminalInput) != 0
            ? new WindowsTerminalInput(input, mode)
            : null;
    }

    public void Dispose() => _ = SetConsoleMode(_input, _previous);

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int handle);

    [DllImport("kernel32.dll")]
    private static extern int GetConsoleMode(nint input, out uint mode);

    [DllImport("kernel32.dll")]
    private static extern int SetConsoleMode(nint input, uint mode);
}
