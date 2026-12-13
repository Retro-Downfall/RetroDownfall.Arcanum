namespace RetroDownfall.Arcanum.Infrastructure.ProcessExecution;

/// <summary>
/// Named child-process environment policies used across Arcanum subprocess spawns.
/// </summary>
public enum ChildProcessEnvironmentProfile
{
    /// <summary>
    /// MCP workspace servers: full scrub via <see cref="Mcp.McpSecurityLimits"/> (explicit env block).
    /// </summary>
    McpChild,

    /// <summary>
    /// <c>execute_command</c>: strip every <c>ARCANUM_*</c> variable, the operator-declared secret
    /// variable names (<c>FamiliarSecretEnvironmentNames</c>, which the prefix scrub cannot see), and the
    /// loader/runtime hijack denylist (<c>LD_PRELOAD</c>, <c>DYLD_*</c> and the like); preserve PATH, HOME, and
    /// every other host var. See <c>ChildProcessEnvironmentScrubber.ApplyProfile</c>.
    /// </summary>
    ToolExec,

    /// <summary>
    /// <c>run_script</c>: same scrub as <see cref="ToolExec"/> — strip <c>ARCANUM_*</c>
    /// secrets and loader/runtime hijack variables; preserve PATH/HOME and other host vars.
    /// </summary>
    SpellScript,

    /// <summary>
    /// <c>workspace_check</c>: the caller clears and reconstructs the complete environment from
    /// a small OS/runtime allowlist before invoking the runner.
    /// </summary>
    WorkspaceCheck,

    /// <summary>
    /// A Familiar (the operator's installed <c>claude</c> / <c>codex</c> CLI): same scrub as
    /// <see cref="ToolExec"/> — strip <c>ARCANUM_*</c> secrets and loader/runtime hijack variables —
    /// keeping PATH and HOME, because the CLI resolves its own runtime and reads its own auth store
    /// exactly the way the operator's shell does. The caller additionally names any configured
    /// provider credential variables to strip.
    /// </summary>
    Familiar,

    /// <summary>
    /// An Arcanum-authored document worker (the PDF text extractor): the child environment is cleared
    /// entirely, with nothing on the start inherited, because the worker parses untrusted bytes and needs
    /// no host variable to do it. On Windows alone, <c>SystemRoot</c> and <c>windir</c> are read back from
    /// the host, because Windows cannot start the process without its system directory. The filesystem
    /// jail, applied after this profile, still points <c>TMPDIR</c>, <c>TMP</c> and <c>TEMP</c> at the
    /// run's private temp directory, which the document worker's jail leaves only readable.
    /// </summary>
    DocumentWorker,

    /// <summary>Read-only commands get a fresh environment and a system-only executable search path.</summary>
    ReadOnlyToolExec,
}
