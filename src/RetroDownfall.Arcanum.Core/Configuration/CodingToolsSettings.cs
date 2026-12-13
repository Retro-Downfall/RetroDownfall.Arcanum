using System.Collections.Frozen;
using System.Text.Json.Serialization;
using RetroDownfall.Arcanum.Core.Serialization;

namespace RetroDownfall.Arcanum.Core.Configuration;

/// <summary>
/// Code-owned search and patch limits plus the workspace-check runtime projection. This is not a
/// public configuration root.
/// </summary>
public sealed record CodingToolsSettings
{
    public WorkspaceSearchSettings Search { get; set; } = new();

    public WorkspacePatchSettings Patch { get; set; } = new();

    public WorkspaceCheckSettings WorkspaceCheck { get; set; } = new();

    /// <summary>
    /// Runtime projection of <c>Arcanum:Workspaces:AllowProtectedPathWrites</c>: when <c>true</c>, the
    /// in-process write tools and <c>apply_patch</c> may touch <c>.git</c> and <c>.arcanum</c>. Default
    /// <c>false</c>.
    /// </summary>
    public bool AllowProtectedPathWrites { get; set; }
}

/// <summary>
/// Resource limits for exact line-scoped workspace search.
/// </summary>
public sealed record WorkspaceSearchSettings
{
    public int MaxPatternChars { get; set; } = 4_096;

    public int RegexTimeoutMilliseconds { get; set; } = 250;

    public int MaxPreviewChars { get; set; } = 512;
}

/// <summary>
/// Per-allocation resource and recovery protections for one unified-diff invocation.
/// </summary>
public sealed record WorkspacePatchSettings
{
    public long MaxPatchBytes { get; set; } = 4L * 1024L * 1024L;

    public long MaxInputBytesPerFile { get; set; } = 16L * 1024L * 1024L;

    public long MaxOutputBytesPerFile { get; set; } = 16L * 1024L * 1024L;

    public long MaxTotalOutputBytes { get; set; } = 64L * 1024L * 1024L;

    public long MaxStagingBytesPerFile { get; set; } = 32L * 1024L * 1024L;

    public long MaxTotalStagingBytes { get; set; } = 128L * 1024L * 1024L;

    public int RecoveryTimeoutMilliseconds { get; set; } = 5_000;

    public int FuzzyMatchWindowLines { get; set; } = 100;
}

/// <summary>
/// Workspace-check runtime projection. Activation comes from
/// <c>Arcanum:Features:WorkspaceChecks</c>; executable and custom-profile facts come from
/// <c>Arcanum:Integrations:WorkspaceChecks</c>; physical limits and built-in profiles are code-owned.
/// </summary>
public sealed record WorkspaceCheckSettings
{
    public bool Enabled { get; set; } = true;

    public int MaxCustomProfiles { get; set; } = 32;

    public int MaxFixedArgumentsPerProfile { get; set; } = 32;

    public int MaxArgumentTokenChars { get; set; } = 256;

    public int MaxOptionsPerProfile { get; set; } = 16;

    public int MaxAllowedValuesPerOption { get; set; } = 16;

    public int MaxDiagnostics { get; set; } = 500;

    public long MaxOutputBytes { get; set; } = 1L * 1024L * 1024L;

    public WorkspaceCheckExecutableCatalogSettings ExecutableCatalog { get; set; } = new();

    public Dictionary<string, WorkspaceCheckOperatorSettings> OperatorChecks { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public WorkspaceCheckPortableDotNetSettings? PortableDotNet { get; set; }

    /// <summary>
    /// Opaque operator-authored profile collection. Compendium preserves this dictionary but does
    /// not expose child-field editing for its security-sensitive internals.
    /// </summary>
    public Dictionary<string, WorkspaceCheckProfileSettings> CustomProfiles { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Operator-approved, digest-pinned .NET toolchains and an offline NuGet package feed.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WorkspaceCheckPortableDotNetSettings
{
    public WorkspaceCheckPortableImageSettings[] Images { get; set; } = [];

    public string InitImageReference { get; set; } = string.Empty;

    public string OfflinePackageFeed { get; set; } = string.Empty;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WorkspaceCheckPortableImageSettings
{
    public string SdkVersion { get; set; } = string.Empty;

    public string ImageReference { get; set; } = string.Empty;
}

/// <summary>
/// Closed executable catalog. The catalog contains only the trusted native
/// <c>dotnet</c> host; an empty path delegates canonical resolution to the runtime policy.
/// </summary>
public sealed record WorkspaceCheckExecutableCatalogSettings
{
    public WorkspaceCheckExecutableSettings DotNet { get; set; } = new();
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WorkspaceCheckOperatorSettings
{
    public string ExecutablePath { get; set; } = string.Empty;

    public string TrustedRoot { get; set; } = string.Empty;

    public string Sha256 { get; set; } = string.Empty;

    public string WorkingDirectory { get; set; } = string.Empty;

    public string[] FixedArguments { get; set; } = [];

    public int ExpectedExitCode { get; set; }
}

public sealed record WorkspaceCheckExecutableSettings
{
    public string Path { get; set; } = string.Empty;
}

/// <summary>
/// An operator-defined profile. The model selects the profile and an allowlisted option value;
/// it never supplies executable names, raw argument tokens, templates, or commands.
/// </summary>
public sealed record WorkspaceCheckProfileSettings
{
    public string ExecutableId { get; set; } = WorkspaceCheckCatalogDefaults.DotNetExecutableId;

    public WorkspaceCheckKind Kind { get; set; } = WorkspaceCheckKind.Build;

    public WorkspaceCheckDiagnosticParserKind Parser { get; set; } =
        WorkspaceCheckDiagnosticParserKind.MsBuild;

    public string Target { get; set; } = string.Empty;

    public string[] FixedArguments { get; set; } = [];

    public Dictionary<string, WorkspaceCheckProfileOptionSettings> Options { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Exact, operator-owned argument token renderings keyed by the bounded value exposed to a model.
/// </summary>
public sealed record WorkspaceCheckProfileOptionSettings
{
    public Dictionary<string, string[]> AllowedValues { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

[JsonConverter(typeof(StringOnlyJsonStringEnumConverter<WorkspaceCheckKind>))]
public enum WorkspaceCheckKind
{
    [JsonStringEnumMemberName("build")]
    Build,

    [JsonStringEnumMemberName("test")]
    Test,

    [JsonStringEnumMemberName("lint")]
    Lint,
}

[JsonConverter(typeof(StringOnlyJsonStringEnumConverter<WorkspaceCheckDiagnosticParserKind>))]
public enum WorkspaceCheckDiagnosticParserKind
{
    [JsonStringEnumMemberName("msBuild")]
    MsBuild,

    [JsonStringEnumMemberName("vsTest")]
    VsTest,

    [JsonStringEnumMemberName("dotNetFormat")]
    DotNetFormat,
}

/// <summary>
/// Stable IDs shared by configuration validation and the runtime catalog.
/// </summary>
public static class WorkspaceCheckCatalogDefaults
{
    public const string DotNetExecutableId = "dotnet";

    public const string DotNetBuildProfileId = "dotnet-build";

    public const string DotNetTestProfileId = "dotnet-test";

    public const string DotNetLintProfileId = "dotnet-lint";

    public static IReadOnlySet<string> ReservedProfileIds { get; } =
        new[]
        {
            DotNetBuildProfileId,
            DotNetTestProfileId,
            DotNetLintProfileId,
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
}
