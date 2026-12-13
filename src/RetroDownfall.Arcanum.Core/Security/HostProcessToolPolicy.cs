using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Environment;
using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Core.Security;

/// <summary>
/// Admission for the supported read-only command and the legacy host-process escape hatch.
/// </summary>
/// <remarks>
/// Both lanes require Development and an explicit environment opt-in. The legacy escape hatch
/// also requires durable authorization and degrades health. The supported lane requires a
/// mandatory OS-enforced read-only sandbox and preserves Covenant authority.
/// </remarks>
public static class HostProcessToolPolicy
{
    public const string ExecuteCommandToolName = "execute_command";

    public const string RunSpellScriptToolName =
        ArcanumBuiltInToolNames.RunSpellScript;

    public const string AllowHostProcessToolsEnvVar = "ARCANUM_ALLOW_HOST_PROCESS_TOOLS";

    /// <summary>What an operator sees when a host process tool refuses to advertise or run.</summary>
    public const string DeniedMessage =
        "This host has not enabled unrestricted mode or the legacy host-tools escape hatch. "
        + "Unrestricted mode requires Development and ARCANUM_ALLOW_HOST_PROCESS_TOOLS=1. "
        + "The legacy escape hatch requires a completed offline host-process-tools transition.";

    public const string CommandDeniedMessage =
        "Read-only execute_command requires a classified macOS or Windows host in Development "
        + "with ARCANUM_ALLOW_HOST_PROCESS_TOOLS=1 and an applied OS sandbox.";

    /// <summary>The decision the startup gate published for this process, once it has one.</summary>
    /// <remarks>
    /// Every advertise and invoke site asks <see cref="AreAllowed"/>, and a static predicate cannot
    /// be handed a service. Binding the published policy here is what makes the gate's decision the
    /// one those sites read, instead of each of them re-deriving an answer from the same two inputs
    /// the gate has already refused (§10.12).
    /// </remarks>
    private static IHostProcessToolsRuntimePolicy? _startupDecision;

    public static bool IsHostProcessTool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName)
        && (string.Equals(toolName, ExecuteCommandToolName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, RunSpellScriptToolName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Binds the decision the startup gate published as the one this process admits tools by.
    /// </summary>
    /// <remarks>
    /// Called once, by the host bootstrap, at the point the provisional classification becomes the
    /// process policy. A process that never runs the gate never binds one, and for it the predicate
    /// answers no: the edition and environment are necessary and never sufficient, so with no
    /// published permitting decision there is nothing that has actually allowed the tools (R-087).
    /// </remarks>
    public static void BindStartupDecision(IHostProcessToolsRuntimePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        Volatile.Write(ref _startupDecision, policy);
    }

    /// <summary>Installs or clears the bound decision around a test that publishes one.</summary>
    /// <remarks>
    /// The binding is process-wide, so a test that boots a blocked host has to give it back or every
    /// later test in the run inherits a refusal it never asked for.
    /// </remarks>
    internal static void SetStartupDecisionForTests(IHostProcessToolsRuntimePolicy? policy) =>
        Volatile.Write(ref _startupDecision, policy);

    /// <summary>
    /// Resolves whether host process tools may be advertised or invoked for this process.
    /// </summary>
    public static bool AreAllowed(ArcanumEdition edition) =>
        edition == ArcanumEdition.Development
        && ArcanumEnvironment.IsAllowHostProcessToolsEnabled()
        && PermittedByStartupGate();

    /// <summary>Whether the host may offer the mandatory-sandbox command lane.</summary>
    public static bool AllowsSandboxedExecuteCommand(ArcanumEdition edition) =>
        (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
        && edition == ArcanumEdition.Development
        && ArcanumEnvironment.IsAllowHostProcessToolsEnabled()
        && Volatile.Read(ref _startupDecision) is
        {
            IsPublished: true,
            Blocker: HostProcessToolsStartupBlocker.None,
            Disposition: HostProcessToolsMarkerPairDisposition.Clean or HostProcessToolsMarkerPairDisposition.TaintedMatched,
        };

    /// <summary>Whether this authenticated Development start opted out of primary-tool restrictions.</summary>
    public static bool AllowsUnrestrictedForegroundExecution =>
        ArcanumEnvironment.IsAllowHostProcessToolsEnabled()
        && Volatile.Read(ref _startupDecision) is
        {
            IsPublished: true,
            CovenantPermitted: false,
            Blocker: HostProcessToolsStartupBlocker.None,
            UnrestrictedToolsPermitted: true,
        };

    /// <summary>
    /// Whether the startup gate published a decision that permits host process tools.
    /// </summary>
    /// <remarks>
    /// Fails closed: no bound decision, an unpublished one, a blocked one, and one that simply does
    /// not permit all answer no. A process whose gate never ran has no durable evidence these tools
    /// may be handed out, and the edition plus the environment variable are inputs the gate itself
    /// refuses to start on when the installation has no completed transition (§10.15).
    /// </remarks>
    private static bool PermittedByStartupGate()
    {
        IHostProcessToolsRuntimePolicy? published = Volatile.Read(ref _startupDecision);

        return published is
        {
            IsPublished: true,
            HostProcessToolsPermitted: true,
            Blocker: HostProcessToolsStartupBlocker.None,
        };
    }

    /// <summary>
    /// Snapshot used by health / meta reporting.
    /// </summary>
    public static HostProcessToolPolicyStatus Resolve(ArcanumEdition edition)
    {
        bool envFlag = ArcanumEnvironment.IsAllowHostProcessToolsEnabled();
        bool allowed = edition == ArcanumEdition.Development && envFlag && PermittedByStartupGate();

        bool unrestricted = AllowsUnrestrictedForegroundExecution;

        bool sandboxedCommand = !unrestricted && AllowsSandboxedExecuteCommand(edition);

        string detail = unrestricted
            ? "Unrestricted mode gives the primary model the host account's tool permissions. Covenant stays closed for this run."
            : allowed
            ? "Host process tools enabled (Development edition + ARCANUM_ALLOW_HOST_PROCESS_TOOLS). "
              + "This is an unsafe escape hatch — process is Degraded."
            : sandboxedCommand
                ? "Development: read-only execute_command is enabled with the mandatory OS sandbox."
                : edition == ArcanumEdition.Development && envFlag
                    ? CommandDeniedMessage
                    : edition == ArcanumEdition.Development
                    ? "Development edition: host process tools remain off until ARCANUM_ALLOW_HOST_PROCESS_TOOLS=1."
                    : "Local edition: host process tools disabled (execute_command / run_script).";

        return new HostProcessToolPolicyStatus(
            Edition: edition,
            Allowed: allowed,
            EscapeHatchEnvSet: envFlag,
            IsHealthDegraded: allowed || unrestricted,
            PublicMessage: detail,
            SandboxedExecuteCommandAllowed: sandboxedCommand,
            UnrestrictedMode: unrestricted);
    }
}

/// <param name="Edition">Resolved runtime edition.</param>
/// <param name="Allowed">Whether advertise/invoke of host process tools is permitted.</param>
/// <param name="EscapeHatchEnvSet">Whether <c>ARCANUM_ALLOW_HOST_PROCESS_TOOLS</c> is truthy.</param>
/// <param name="IsHealthDegraded">True when the escape hatch is active.</param>
/// <param name="PublicMessage">Operator-facing status text.</param>
/// <param name="SandboxedExecuteCommandAllowed">Whether the mandatory-sandbox command is eligible.</param>
/// <param name="UnrestrictedMode">Whether the running host opted into unrestricted primary tools.</param>
public sealed record HostProcessToolPolicyStatus(
    ArcanumEdition Edition,
    bool Allowed,
    bool EscapeHatchEnvSet,
    bool IsHealthDegraded,
    string PublicMessage,
    bool SandboxedExecuteCommandAllowed = false,
    bool UnrestrictedMode = false);
