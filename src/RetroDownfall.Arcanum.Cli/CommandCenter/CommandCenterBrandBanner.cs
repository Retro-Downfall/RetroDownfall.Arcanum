using RetroDownfall.Arcanum.Core;

namespace RetroDownfall.Arcanum.Cli.CommandCenter;

/// <summary>
/// Original three-row Command Center artwork and local build identity.
/// </summary>
internal static class CommandCenterBrandBanner
{
    public static readonly string[] Lines =
    [
        "▄▀█ █▀█ █▀▀ ▄▀█ █▄ █ █ █ █▀▄▀█",
        "█▀█ █▀▄ █   █▀█ █ ▀█ █ █ █ ▀ █",
        "▀ █ ▀ ▀ ▀▀▀ ▀ █ ▀  ▀ ▀▀▀ ▀   ▀",
    ];

    public const string Version = "v" + ArcanumBuildInfo.InformationalVersion;

    public static string RightsBlurb =>
        $"All rights reserved by Retro Downfall, {DateTime.UtcNow.Year}.";
}
