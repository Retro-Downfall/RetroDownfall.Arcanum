namespace RetroDownfall.Arcanum.Cli.CommandCenter;

/// <summary>
/// Compact square-block ASCII brand mark for the Command Center header.
/// Pure ASCII / box-drawing so it survives typical terminals and AOT.
/// </summary>
internal static class CommandCenterBrandBanner
{
    /// <summary>3-row square letterforms for ARCANUM (~35 cols).</summary>
    public static readonly string[] Lines =
    [
        "▄▀█ █▀█ █▀▀ ▄▀█ █▄ █ █ █ █▀▄▀█",
        "█▀█ █▀▄ █   █▀█ █ ▀█ █ █ █ ▀ █",
        "▀ █ ▀ ▀ ▀▀▀ ▀ █ ▀  ▀ ▀▀▀ ▀   ▀",
    ];

    public static string RightsBlurb =>
        $"All rights reserved by Retro Downfall, {DateTime.UtcNow.Year}.";
}
