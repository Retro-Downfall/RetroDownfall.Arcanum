namespace RetroDownfall.Arcanum.Cli.CommandCenter;

/// <summary>Braille spinner frames for synthetic Thinking indicator.</summary>
internal static class ThinkingSpinner
{
    public static readonly string[] Frames =
    [
        "⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏",
    ];

    public const string Prefix = "Thinking";

    public static string Frame(int tick)
    {
        int i = tick % Frames.Length;
        if (i < 0)
        {
            i += Frames.Length;
        }

        return Frames[i];
    }

    public static string Format(int tick) => $"{Prefix} {Frame(tick)}";
}
