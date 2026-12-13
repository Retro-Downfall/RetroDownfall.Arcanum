using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Api.Security;
using RetroDownfall.Arcanum.Api.Tower;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Tower;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>
/// Builds the one <see cref="ArcanumInvocationContext"/> an authenticated request carries.
/// </summary>
/// <remarks>
/// Only reachable from an endpoint holding a live <see cref="HttpContext"/>, because that is the only
/// place the master API key has actually been presented. Everything downstream receives the finished
/// value; nothing downstream can build one with authority (§10.12).
///
/// <para>The read epoch comes from <see cref="IOperatorAuthorityContextIssuer"/>, which reads the
/// published authority snapshot and refuses a tainted or unestablished installation. A refusal is not
/// an error here: it produces a context with no epoch, which reads as "this turn carries no Covenant
/// authority" and lets ordinary inference continue exactly as it does today.</para>
///
/// <para>Attendance and tool policy are read from the request rather than assumed. Attendance decides
/// whether genuine human-input tools can be offered and whether a Covenant proposal may be staged;
/// it does not gate Covenant retirement or turn Ward records into approval prompts.</para>
/// </remarks>
internal static class ArcanumInvocationContexts
{
    internal static Result<ArcanumInvocationContext> ForMemoryEvaluation(
        HttpContext httpContext,
        CanonicalCampaignContext campaign,
        IOperatorAuthorityContextIssuer issuer)
    {
        CovenantAuthorityFeature? original = CovenantRequestFeatures.Authority(httpContext);
        if (original is null || original.Requirement != CovenantAuthorityRequirement.ProtectedRead
            || !original.Context.Satisfies(CovenantAuthorityRequirement.ProtectedRead)
            || original.AuthorityEpoch != original.Context.AuthorityEpoch
            || ResolveContextPolicy(httpContext) != CovenantContextPolicy.Default || issuer.Revalidate(original.Context).IsFailure)
            return new Error(ErrorCodes.MemoryEvaluation.StaleAuthority, "Evaluation requires the original protected read authority.");
        Result<CovenantReadAuthorityEpoch> epoch = issuer.IssueReadEpoch();
        if (epoch.IsFailure) return epoch.Error;
        if (epoch.Value.InstallationIdentity != original.Context.InstallationIdentity
            || epoch.Value.RuntimeAuthorityGeneration != original.Context.RuntimeAuthorityGeneration
            || epoch.Value.AuthorityEpoch != original.Context.AuthorityEpoch || issuer.Revalidate(original.Context).IsFailure)
            return new Error(ErrorCodes.MemoryEvaluation.StaleAuthority, "Authority changed during evaluation admission.");
        return ArcanumInvocationContext.Create(ArcanumExecutionSurface.StatelessOperatorTurn, campaign,
            InvocationAttendance.Attended, CovenantContextPolicy.Default, ToolPolicy.NoTools, epoch.Value);
    }

    /// <summary>
    /// The context for a session-backed operator turn: the only surface that may stage a mutation.
    /// </summary>
    internal static ArcanumInvocationContext ForSessionTurn(
        HttpContext httpContext,
        PingRequest request,
        CanonicalCampaignContext? campaign = null) =>
        Build(httpContext, ArcanumExecutionSurface.SessionBackedOperatorTurn, request, campaign);

    /// <summary>
    /// The context for a stateless operator turn. It may consume eligible context and exposes no
    /// mutation tool, because it has no durable assistant entry to publish one against.
    /// </summary>
    internal static ArcanumInvocationContext ForStatelessTurn(
        HttpContext httpContext,
        PingRequest request,
        CanonicalCampaignContext? campaign = null) =>
        Build(httpContext, ArcanumExecutionSurface.StatelessOperatorTurn, request, campaign);

    /// <summary>
    /// The context for an authenticated preview or inspection. It builds a plan and dispatches nothing.
    /// </summary>
    internal static ArcanumInvocationContext ForInspection(
        HttpContext httpContext,
        bool unattended = true,
        CanonicalCampaignContext? campaign = null) =>
        Create(
            httpContext,
            ArcanumExecutionSurface.ContextInspection,
            unattended ? InvocationAttendance.Unattended : InvocationAttendance.Attended,
            ToolPolicy.NoTools,
            campaign);

    /// <summary>
    /// Chooses the surface from whether the request is session-backed, then builds it.
    /// </summary>
    internal static ArcanumInvocationContext ForTurn(
        HttpContext httpContext,
        PingRequest request,
        CanonicalCampaignContext? campaign = null)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        ArgumentNullException.ThrowIfNull(request);

        ArcanumSettings? settings = httpContext.RequestServices?.GetService<IOptionsMonitor<ArcanumSettings>>()?.CurrentValue;

        bool campaignTurn = IsCampaignTurn(settings, request, campaign, ResolveContextPolicy(httpContext));

        bool recallTurn = !HostProcessToolPolicy.AllowsUnrestrictedForegroundExecution
            && settings?.Features.AgentMemoryRecall is true
            && !request.UnattendedMode && !request.DisableAllTools && !request.ForwardClientTools
            && request.ToolPolicy is null or ToolPolicy.AllTools or ToolPolicy.ReadOnlyTools or ToolPolicy.NoForbiddenArts
            && campaign is { } recallCampaign && recallCampaign != default
            && ResolveContextPolicy(httpContext) is CovenantContextPolicy.Default;

        if (campaignTurn || recallTurn)
        {
            // Maintenance turns use their durable claim and authoritative native answer for replay.
            // Mark before preparation can await: even an idle stream's first heartbeat seals headers.
            CovenantRequestFeatures.MarkProtectedResponse(httpContext);
        }

        ArcanumInvocationContext invocation = request.SessionId is not null || campaignTurn
            ? ForSessionTurn(httpContext, request, campaign)
            : ForStatelessTurn(httpContext, request, campaign);

        if (!InferenceContextBuilder.HasStatelessMessages(request) && ApiKeyAuthenticator.HasAuthenticatedOperator(httpContext))
        {
            invocation.MarkAuthenticatedWorkspaceTurn(CanonicalPingResolution.HasGlobalWorkspaceSelection(httpContext, request));
        }

        if (recallTurn)
        {
            httpContext.RequestServices?.GetService<MemoryRecall.MemoryRecallResponseLifetime>()?.Bind(invocation);
        }

        return invocation;
    }

    /// <summary>
    /// Whether a ping-shaped request is a Campaign turn: a default-context request with no stateless transcript, whose canonical context is
    /// not the empty one, and for which Long Rest is on or Campaign rollups are on for a bound Campaign. This is the one rule
    /// <see cref="ForTurn"/> uses to choose the Session surface and mark the response private, and the one rule
    /// <see cref="IsLongRestTurn"/> narrows.
    /// </summary>
    internal static bool IsCampaignTurn(
        ArcanumSettings? settings,
        PingRequest request,
        CanonicalCampaignContext? campaign,
        CovenantContextPolicy contextPolicy) =>
        !HostProcessToolPolicy.AllowsUnrestrictedForegroundExecution
        && !InferenceContextBuilder.HasStatelessMessages(request)
        && campaign is { } canonical && canonical != default
        && contextPolicy is CovenantContextPolicy.Default
        && (settings?.Features.LongRest is true
            || (settings?.Features.CampaignRollups is true && canonical.IsCampaignBound));

    /// <summary>
    /// Whether a request is a Campaign turn that Long Rest prepares maintenance for (Long Rest-Scoped Enrichment). It is the rule
    /// <see cref="CampaignRollupTurnPreparer.IsLiveEligible"/> applies to the invocation <see cref="ForTurn"/> builds for the same request, so
    /// the turn boundary enriches the Campaign with its registered root exactly for the requests that will need it. Inspection, previews, stateless
    /// transcripts and no-context requests are not Long Rest turns, and Long Rest being off makes none of them one.
    /// </summary>
    internal static bool IsLongRestTurn(
        ArcanumSettings? settings,
        PingRequest request,
        CanonicalCampaignContext? campaign,
        CovenantContextPolicy contextPolicy) =>
        settings?.Features.LongRest is true && IsCampaignTurn(settings, request, campaign, contextPolicy);

    private static ArcanumInvocationContext Build(
        HttpContext httpContext,
        ArcanumExecutionSurface surface,
        PingRequest request,
        CanonicalCampaignContext? campaign)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Create(
            httpContext,
            surface,
            request.UnattendedMode ? InvocationAttendance.Unattended : InvocationAttendance.Attended,
            ResolveToolPolicy(request),
            campaign);
    }

    private static ArcanumInvocationContext Create(
        HttpContext httpContext,
        ArcanumExecutionSurface surface,
        InvocationAttendance attendance,
        ToolPolicy toolPolicy,
        CanonicalCampaignContext? campaign)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        Result<ArcanumInvocationContext> created = ArcanumInvocationContext.Create(
            surface,
            campaign,
            attendance,
            ResolveContextPolicy(httpContext),
            toolPolicy,
            ResolveReadAuthorityEpoch(httpContext));

        // Construction only fails when a surface was handed authority it may never carry, and every
        // surface here is an operator surface. Falling back to the authority-free context rather than
        // throwing keeps a composition mistake from becoming a 500 on the inference path.
        return created.IsSuccess
            ? created.Value
            : ArcanumInvocationContext.None;
    }

    /// <summary>The request's context policy: the irrevocable no-context marker, when the pre-binding middleware set it, otherwise the default.</summary>
    internal static CovenantContextPolicy ResolveContextPolicy(HttpContext httpContext) =>
        httpContext.Items.TryGetValue(NoContextRequestFeatureKey, out object? value) && value is true
            ? CovenantContextPolicy.None
            : CovenantContextPolicy.Default;

    private static CovenantReadAuthorityEpoch? ResolveReadAuthorityEpoch(HttpContext httpContext)
    {
        if (HostProcessToolPolicy.AllowsUnrestrictedForegroundExecution)
        {
            return null;
        }

        // Tolerate a partially composed context: unit tests drive these writers with a bare
        // DefaultHttpContext, and an absent issuer simply means this turn carries no Covenant
        // authority — the same answer a tainted installation gives.
        IOperatorAuthorityContextIssuer? issuer = httpContext.RequestServices
            ?.GetService<IOperatorAuthorityContextIssuer>();

        if (issuer is null)
        {
            return null;
        }

        Result<CovenantReadAuthorityEpoch> epoch = issuer.IssueReadEpoch();

        return epoch.IsSuccess
            ? epoch.Value
            : null;
    }

    /// <summary>
    /// The covenant-authority view of what this turn advertises. It errs closed on purpose: the only
    /// eligibility question downstream is <c>ToolPolicy is not NoTools</c>, so an unrecognized value
    /// would otherwise pass that gate. The wire converter refuses undefined values, which leaves
    /// in-process construction as the only way one can arrive — and an unknown restriction must never
    /// be read as permission.
    /// </summary>
    private static ToolPolicy ResolveToolPolicy(PingRequest request) =>
        request.DisableAllTools || request.DisableMcpTools
            ? ToolPolicy.NoTools
            : request.ToolPolicy switch
            {
                null => ToolPolicy.AllTools,
                ToolPolicy.AllTools
                    or ToolPolicy.NoTools
                    or ToolPolicy.ReadOnlyTools
                    or ToolPolicy.NoForbiddenArts => request.ToolPolicy.Value,
                _ => ToolPolicy.NoTools,
            };

    /// <summary>
    /// The irrevocable request marker set by the pre-binding no-context middleware.
    /// </summary>
    /// <remarks>
    /// Read here rather than re-derived from the body, because the wire signal is evaluated before body
    /// binding on purpose: no handler, retry, Prompt, Spell, preview, or provider adapter may re-enable
    /// Covenant for a request that arrived with <c>X-Arcanum-Context-Policy: none</c>. The middleware
    /// that sets it belongs to the public-surface slice; until then the marker is simply absent and
    /// every route takes its typed default.
    /// </remarks>
    internal const string NoContextRequestFeatureKey = "Arcanum.Covenant.NoContext";
}
