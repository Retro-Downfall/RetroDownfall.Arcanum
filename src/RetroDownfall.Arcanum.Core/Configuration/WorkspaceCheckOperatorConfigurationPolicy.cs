namespace RetroDownfall.Arcanum.Core.Configuration;

internal static class WorkspaceCheckOperatorConfigurationPolicy
{
    internal static HashSet<string> InvalidProfileIds(WorkspaceCheckSettings settings)
    {
        var declarations = settings.OperatorChecks ?? [];

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        HashSet<string> invalid = new(StringComparer.OrdinalIgnoreCase);

        int maxProfiles = ArcanumSettingClamps.WorkspaceCheckMaxCustomProfiles(settings.MaxCustomProfiles);

        int maxArguments = ArcanumSettingClamps.WorkspaceCheckMaxFixedArgumentsPerProfile(settings.MaxFixedArgumentsPerProfile);

        int maxTokenChars = ArcanumSettingClamps.WorkspaceCheckMaxArgumentTokenChars(settings.MaxArgumentTokenChars);

        foreach ((string id, WorkspaceCheckOperatorSettings declaration) in declarations)
        {
            if (declarations.Count > maxProfiles
                || !seen.Add(id)
                || !ConfigurationValidator.IsValidProfileId(id)
                || WorkspaceCheckCatalogDefaults.ReservedProfileIds.Contains(id)
                || settings.CustomProfiles?.Keys.Contains(id, StringComparer.OrdinalIgnoreCase) == true
                || !IsValidDeclaration(declaration, maxArguments, maxTokenChars))
            {
                invalid.Add(id);
            }
        }

        return invalid;
    }

    private static bool IsValidDeclaration(WorkspaceCheckOperatorSettings? declaration, int maxArguments, int maxTokenChars) =>
        declaration is not null
        && IsAbsolutePath(declaration.ExecutablePath)
        && IsAbsolutePath(declaration.TrustedRoot)
        && declaration.Sha256 is { Length: 64 }
        && declaration.Sha256.All(char.IsAsciiHexDigit)
        && declaration.WorkingDirectory is not null
        && (declaration.WorkingDirectory.Length == 0 || IsWorkspaceSubdirectory(declaration.WorkingDirectory))
        && declaration.FixedArguments is not null
        && declaration.FixedArguments.Length <= maxArguments
        && declaration.FixedArguments.All(token => token is not null && token.Length <= maxTokenChars && !token.Contains('\0'))
        && declaration.ExpectedExitCode is >= 0 and <= 255;

    private static bool IsAbsolutePath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && !path.Contains('\0') && Path.IsPathFullyQualified(path);

    private static bool IsWorkspaceSubdirectory(string path) =>
        !Path.IsPathRooted(path)
        && !path.Contains(':')
        && path.Split(['/', '\\']).All(static segment => segment.Length > 0 && segment is not (".." or ".") && !segment.Contains('\0'));
}
