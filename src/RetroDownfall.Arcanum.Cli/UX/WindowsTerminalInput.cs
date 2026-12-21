using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RetroDownfall.Arcanum.Cli.UX;

/// <summary>ConPTY consumes bracketed paste markers in its default console key mode.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsTerminalInput : IDisposable
{
    private const uint EnableVirtualTerminalInput = 0x0200;

    private const uint EnableVirtualTerminalProcessing = 0x0004;

    private readonly nint _input = GetStdHandle(-10);

    private readonly nint _output = GetStdHandle(-11);

    private readonly uint _previousInput;

    private readonly uint _previousOutput;

    private WindowsTerminalInput()
    {
        // Monochrome disables Spectre's ANSI writer, but the inline composer still
        // needs cursor motion. Restore the console's original modes on every exit.
        if (GetConsoleMode(_input, out _previousInput) == 0
            || GetConsoleMode(_output, out _previousOutput) == 0
            || SetConsoleMode(_output, _previousOutput | EnableVirtualTerminalProcessing) == 0)
        {
            throw new IOException("The Windows console does not support ANSI cursor movement.");
        }

        if (SetConsoleMode(_input, _previousInput | EnableVirtualTerminalInput) == 0)
        {
            _ = SetConsoleMode(_output, _previousOutput);

            throw new IOException("The Windows console does not support virtual terminal input.");
        }
    }

    public static WindowsTerminalInput Begin() => new();

    public void Dispose()
    {
        _ = SetConsoleMode(_input, _previousInput);

        _ = SetConsoleMode(_output, _previousOutput);
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int handle);

    [DllImport("kernel32.dll")]
    private static extern int GetConsoleMode(nint input, out uint mode);

    [DllImport("kernel32.dll")]
    private static extern int SetConsoleMode(nint input, uint mode);
}
