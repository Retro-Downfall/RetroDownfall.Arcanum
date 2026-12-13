using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Sockets;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Platform;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Core.Sanctum;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Infrastructure.Repositories;

namespace RetroDownfall.Arcanum.Infrastructure.Security;

/// <summary>
/// Enforces per-campaign Sanctum boundaries for path, network, and tool restrictions.
/// </summary>
/// <remarks>
/// On macOS, network enforcement is advisory only (no kernel-level firewall): breaches are always
/// logged; in <see cref="SanctumMode.Strict"/> mode the application blocks the tool call.
/// <see cref="ResourceLimits.MaxFileWriteMb"/> is enforced on in-process file-write tools. The
/// child-process ceilings this guard resolves (<see cref="GetEffectiveResourceLimitsForWorkspaceAsync"/>)
/// are enforced by <c>ProcessResourceLimiter</c> and <c>CappedChildProcessRunner</c>, which fail closed
/// when a limit cannot be applied; memory is one effective ceiling (the smaller non-zero of
/// <see cref="ResourceLimits.MaxMemoryMb"/> and <see cref="ResourceLimits.MaxProcessMemoryMb"/>), and on
/// macOS it is a sampled physical-footprint monitor because the kernel rejects RLIMIT_AS (DESIGN §11.15).
/// Breaches are recorded inline to <see cref="ISanctumBreachRepository"/> (Grimoire-backed):
/// both this guard and the repository are scoped and share the same <c>ArcanumDbContext</c>, so no
/// fire-and-forget is needed. Breaches raised for an unparseable/unknown campaign id are logged only
/// (not persisted), since the table's foreign key requires an existing campaign row.
/// </remarks>
public sealed class SanctumGuard(
    ICampaignRepository campaignRepository,
    ISanctumBreachRepository breachRepository,
    ILogger<SanctumGuard> logger,
    ICampaignPathIdentityReader pathIdentities,
    IDnsResolver? dnsResolver = null) : ISanctumGuard
{
    /// <summary>
    /// Allow-list evaluation compares resolved addresses, so it needs a resolver. Production keeps
    /// the real one; tests substitute a deterministic fake rather than depending on live DNS.
    /// </summary>
    private readonly IDnsResolver _dnsResolver = dnsResolver ?? new SystemDnsResolver();

    public async Task<SanctumResult> ValidatePathAsync(
        string campaignId,
        string requestedPath,
        string operationType,
        string toolName,
        CancellationToken ct = default)
    {
        SanctumResult? invalidCampaign = DenyIfInvalidCampaignId(campaignId, toolName, "PathEscape");

        if (invalidCampaign is not null)
        {
            return invalidCampaign;
        }

        (CampaignLoadOutcome outcome, Campaign? campaign, SanctumConfig? config) =
            await TryLoadCampaignAndConfigAsync(campaignId, ct).ConfigureAwait(false);

        if (outcome == CampaignLoadOutcome.Unresolvable)
        {
            return DenyUnresolvableCampaign(campaignId, toolName, "PathEscape");
        }

        if (campaign is null || config is null || !config.Enabled || !config.EnforcePathBoundary)
        {
            return AllowedResult();
        }

        string workspaceRoot;

        try
        {
            workspaceRoot = Path.GetFullPath(campaign.Path.Trim());
        }
        catch (Exception)
        {
            return await DenyPathAsync(
                campaignId,
                toolName,
                requestedPath,
                null,
                campaign.Path,
                "The campaign workspace path could not be resolved.",
                config.MaxBreachCount,
                ct).ConfigureAwait(false);
        }

        string candidateFull;

        try
        {
            candidateFull = Path.GetFullPath(requestedPath.Trim());
        }
        catch (Exception)
        {
            return await DenyPathAsync(
                campaignId,
                toolName,
                requestedPath,
                null,
                workspaceRoot,
                $"Invalid path for {operationType}.",
                config.MaxBreachCount,
                ct).ConfigureAwait(false);
        }

        if (IsUnderAllowedRoots(workspaceRoot, candidateFull, config.AllowedPaths))
        {
            return AllowedResult();
        }

        return await DenyPathAsync(
            campaignId,
            toolName,
            requestedPath,
            candidateFull,
            workspaceRoot,
            $"Path for {operationType} would leave the campaign workspace.",
            config.MaxBreachCount,
            ct).ConfigureAwait(false);
    }

    public async Task<SanctumResult> ValidateNetworkAsync(
        string campaignId,
        string url,
        string toolName,
        CancellationToken ct = default)
    {
        SanctumResult? invalidCampaign = DenyIfInvalidCampaignId(campaignId, toolName, "NetworkEgress");

        if (invalidCampaign is not null)
        {
            return invalidCampaign;
        }

        (CampaignLoadOutcome outcome, _, SanctumConfig? config) =
            await TryLoadCampaignAndConfigAsync(campaignId, ct).ConfigureAwait(false);

        if (outcome == CampaignLoadOutcome.Unresolvable)
        {
            return DenyUnresolvableCampaign(campaignId, toolName, "NetworkEgress");
        }

        if (config is null || !config.Enabled)
        {
            return AllowedResult();
        }

        if (config.NetworkPolicy == NetworkPolicy.AllowAll)
        {
            return AllowedResult();
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            return AllowedResult();
        }

        if (config.NetworkPolicy == NetworkPolicy.DenyAll)
        {
            return await DenyNetworkAsync(
                campaignId,
                toolName,
                url,
                "Network egress is denied by this Sanctum.",
                config.MaxBreachCount,
                ct).ConfigureAwait(false);
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return await DenyNetworkAsync(
                campaignId,
                toolName,
                url,
                "The outbound URL is not a valid HTTP or HTTPS address.",
                config.MaxBreachCount,
                ct).ConfigureAwait(false);
        }

        string host = uri.Host;

        if (await IsHostAllowedAsync(host, config.AllowedDomains, ct).ConfigureAwait(false))
        {
            return AllowedResult();
        }

        return await DenyNetworkAsync(
            campaignId,
            toolName,
            url,
            $"Host '{host}' is not in the Sanctum allowed domain list.",
            config.MaxBreachCount,
            ct).ConfigureAwait(false);
    }

    public async Task<SanctumResult> ValidateToolAsync(string campaignId, string toolName, CancellationToken ct = default)
    {
        SanctumResult? invalidCampaign = DenyIfInvalidCampaignId(campaignId, toolName, "DisabledTool");

        if (invalidCampaign is not null)
        {
            return invalidCampaign;
        }

        (CampaignLoadOutcome outcome, _, SanctumConfig? config) =
            await TryLoadCampaignAndConfigAsync(campaignId, ct).ConfigureAwait(false);

        if (outcome == CampaignLoadOutcome.Unresolvable)
        {
            return DenyUnresolvableCampaign(campaignId, toolName, "DisabledTool");
        }

        if (config is null || !config.Enabled)
        {
            return AllowedResult();
        }

        if (config.DisabledTools.Contains(toolName, StringComparer.OrdinalIgnoreCase))
        {
            SanctumBreach breach = CreateBreach(
                campaignId,
                toolName,
                "DisabledTool",
                $"Tool '{toolName}' is disabled in this Sanctum.");

            bool recorded = await RecordBreachAsync(breach, config.MaxBreachCount, ct).ConfigureAwait(false);

            return Denied(breach, breach.Detail, recorded);
        }

        return AllowedResult();
    }

    public async Task<ResourceLimits> GetEffectiveResourceLimitsForWorkspaceAsync(
        string? workspaceRoot,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return ClampResourceLimits(new ResourceLimits());
        }

        Campaign? campaign = await FindWorkspaceCampaignAsync(workspaceRoot, ct).ConfigureAwait(false);

        if (campaign is null)
        {
            return ClampResourceLimits(new ResourceLimits());
        }

        SanctumConfig config = CampaignRepository.GetSanctumConfig(campaign);

        return ClampResourceLimits(config.ResourceLimits);
    }

    public async Task<SanctumChildProcessBoundary?> GetChildProcessBoundaryForWorkspaceAsync(
        string? workspaceRoot,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return null;
        }

        string normalizedRoot;

        try
        {
            normalizedRoot = Path.GetFullPath(workspaceRoot.Trim());
        }
        catch (Exception)
        {
            return null;
        }

        Campaign? campaign = await FindWorkspaceCampaignAsync(normalizedRoot, ct).ConfigureAwait(false);

        if (campaign is null)
        {
            return null;
        }

        SanctumConfig config = CampaignRepository.GetSanctumConfig(campaign);

        string campaignWorkspace;

        try
        {
            campaignWorkspace = Path.GetFullPath(campaign.Path.Trim());
        }
        catch (Exception)
        {
            campaignWorkspace = normalizedRoot;
        }

        return new SanctumChildProcessBoundary(
            campaignWorkspace,
            PathBoundaryRequired: config.Enabled && config.EnforcePathBoundary,
            AllowedPaths: config.AllowedPaths);
    }

    public async Task RecordResourceLimitBreachAsync(
        string? workspaceRoot,
        string toolName,
        ResourceLimitKind resource,
        string limitValue,
        string? actualValue,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return;
        }

        Campaign? campaign = await FindWorkspaceCampaignAsync(workspaceRoot, ct, auditOnly: true)
            .ConfigureAwait(false);

        if (campaign is null)
        {
            // No known campaign for this path: breach persistence requires an existing campaign row
            // (foreign key). Enforcement/denial has already happened by the time this is called;
            // this is audit-trail only, so a log-only fallback is acceptable here.
            logger.LogWarning(
                "Sanctum ResourceLimit breach for tool {ToolName} could not be persisted: workspace path did not resolve to a known campaign.",
                toolName);

            return;
        }

        SanctumConfig config = CampaignRepository.GetSanctumConfig(campaign);

        string resourceName = DescribeResource(resource);

        SanctumBreach breach = CreateBreach(
            campaign.Id.ToString(),
            toolName,
            "ResourceLimit",
            $"Tool '{toolName}' exceeded {resourceName} limit: {actualValue ?? "unknown"} > {limitValue}");

        SanctumBreachRecord record = new(
            Id: string.Empty,
            CampaignId: breach.CampaignId,
            OccurredAt: breach.Timestamp,
            ToolName: breach.ToolName,
            BreachType: breach.BreachType,
            Description: breach.Detail,
            Details: new SanctumBreachDetails(
                RequestedPath: null,
                ResolvedPath: null,
                WorkspaceRoot: workspaceRoot,
                RequestedUrl: null,
                ToolArguments: null,
                LimitValue: limitValue,
                ActualValue: actualValue));

        LogBreach(breach);

        try
        {
            await breachRepository.RecordAsync(record, config.MaxBreachCount, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Persistence failure must not surface to the model: the denial has already been decided
            // by the caller. Only the audit trail write is best-effort here.
            logger.LogError(
                ex,
                "Failed to persist Sanctum ResourceLimit breach for campaign {CampaignId}.",
                breach.CampaignId);
        }
    }

    /// <summary>
    /// The Campaign a workspace directory belongs to, found the way a turn finds it: by the physical identity of the directory and its
    /// ancestors when a root is registered, and by the registered root that contains the directory. A directory below a Campaign's root,
    /// or the root spelled differently, is that Campaign's workspace, so its resource limits and path boundary apply to it.
    /// </summary>
    /// <remarks>
    /// The two answers can name different Campaigns (a Campaign with a registered identity, and a Campaign registered by path only inside
    /// it), and neither is better evidence of where the directory belongs. The stricter Sanctum governs, because applying too much
    /// containment is the safe error; on equal strictness the identity answer wins, since it is the one that does not depend on a spelling.
    /// </remarks>
    private async Task<Campaign?> FindWorkspaceCampaignAsync(
        string workspaceRoot, CancellationToken ct, bool auditOnly = false)
    {
        string trimmed = workspaceRoot.Trim();

        Result<RegisteredCampaignIdentity?> identity = await pathIdentities
            .ResolveMostSpecificAsync(trimmed, ct)
            .ConfigureAwait(false);

        Campaign? byIdentity = null;

        if (identity.IsSuccess && identity.Value is { } registered)
        {
            byIdentity = await campaignRepository
                .GetByIdAsync(registered.CampaignId, ct)
                .ConfigureAwait(false);
        }
        else if (identity.IsFailure)
        {
            if (!auditOnly && identity.Error.Code is
                ErrorCodes.Campaign.RootIdentityKeyLost or ErrorCodes.Campaign.RootIdentityKeyUnavailable)
            {
                throw new InvalidOperationException(identity.Error.Message);
            }

            logger.LogWarning(
                "The registered Campaign root identity of a workspace could not be read ({ErrorCode}); using the registered root that contains it.",
                identity.Error.Code);
        }

        Campaign? byPath = await campaignRepository.GetByContainedPathAsync(trimmed, ct).ConfigureAwait(false);

        if (byIdentity is null || byPath is null || byIdentity.Id == byPath.Id)
        {
            return byIdentity ?? byPath;
        }

        return CampaignRepository.GetSanctumStrictness(byPath) > CampaignRepository.GetSanctumStrictness(byIdentity)
            ? byPath
            : byIdentity;
    }

    private static string DescribeResource(ResourceLimitKind resource) => resource switch
    {
        ResourceLimitKind.Cpu => "CPU time",
        ResourceLimitKind.Memory => "memory",
        ResourceLimitKind.FileDescriptors => "open file descriptor",
        _ => "resource",
    };

    private static ResourceLimits ClampResourceLimits(ResourceLimits limits) =>
        limits with
        {
            MaxProcessMemoryMb = ArcanumSettingClamps.SanctumMaxProcessMemoryMb(limits.MaxProcessMemoryMb),
            MaxProcessCount = ArcanumSettingClamps.SanctumMaxProcessCount(limits.MaxProcessCount),
            MaxFileWriteMb = ArcanumSettingClamps.SanctumMaxFileWriteMb(limits.MaxFileWriteMb),
            ProcessTimeoutSeconds = ArcanumSettingClamps.SanctumProcessTimeoutSeconds(limits.ProcessTimeoutSeconds),
            MaxCpuSeconds = ArcanumSettingClamps.SanctumMaxCpuSeconds(limits.MaxCpuSeconds),
            MaxMemoryMb = ArcanumSettingClamps.SanctumMaxMemoryMb(limits.MaxMemoryMb),
            MaxFileDescriptors = ArcanumSettingClamps.SanctumMaxFileDescriptors(limits.MaxFileDescriptors),
        };

    /// <summary>
    /// Distinguishes "no campaign context was supplied" (full permission — there is nothing to
    /// enforce) from "a campaign id was supplied and did not resolve" (deny — a resolved config's
    /// restrictions can never be checked, so silently granting full permission would be exactly
    /// backwards). See <see cref="TryLoadCampaignAndConfigAsync"/>.
    /// </summary>
    private enum CampaignLoadOutcome
    {
        NotSupplied,
        Unresolvable,
        Resolved,
    }

    private async Task<(CampaignLoadOutcome Outcome, Campaign? Campaign, SanctumConfig? Config)> TryLoadCampaignAndConfigAsync(
        string campaignId,
        CancellationToken ct)
    {
        // Classified before the repository is touched, by the same rule the synchronous gate every
        // public method runs first uses, so this loader stays fail-closed on its own even if a future
        // caller skips that gate.
        CampaignLoadOutcome supplied = ClassifyCampaignId(campaignId, out Guid id);

        if (supplied is not CampaignLoadOutcome.Resolved)
        {
            return (supplied, null, null);
        }

        Campaign? campaign = await campaignRepository.GetByIdAsync(id, ct).ConfigureAwait(false);

        if (campaign is null)
        {
            return (CampaignLoadOutcome.Unresolvable, null, null);
        }

        SanctumConfig config = CampaignRepository.GetSanctumConfig(campaign);

        return (CampaignLoadOutcome.Resolved, campaign, config);
    }

    private static bool IsUnderAllowedRoots(string workspaceRoot, string candidateFull, IReadOnlyList<string> allowedPaths)
    {
        if (IsUnderRoot(workspaceRoot, candidateFull))
        {
            return true;
        }

        foreach (string allowed in allowedPaths)
        {
            if (string.IsNullOrWhiteSpace(allowed))
            {
                continue;
            }

            string allowedFull;

            try
            {
                allowedFull = Path.GetFullPath(allowed.Trim());
            }
            catch (Exception)
            {
                continue;
            }

            if (IsUnderRoot(allowedFull, candidateFull))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a path is inside a root, whatever spelling reaches it. The ordinary containment rule (lexical prefix, then the canonical
    /// candidate under the canonical root, so an in-root link that leads out stays refused) is the verdict; it compares the root and the
    /// path as text first, which is wrong for a path the operating system reports under another spelling than the root was registered
    /// with (<c>/private/var</c> for <c>/var</c>, another case or Unicode normalisation form where the volume folds them, a symbolic link
    /// into the root). Such a path is re-expressed under the root's own spelling by the physical identity of the directories above it
    /// (<see cref="CampaignRootContainment.RebaseOntoRoot"/>) and then judged by that same rule, so a spelling only changes how the path
    /// reaches the root, never what the root contains.
    /// </summary>
    private static bool IsUnderRoot(string rootFull, string candidateFull)
    {
        if (WorkspacePathPolicy.IsPathUnderWorkspaceWithSymlinkCheck(rootFull, candidateFull, out _))
        {
            return true;
        }

        string? rebased = CampaignRootContainment.RebaseOntoRoot(rootFull, candidateFull);

        return rebased is not null
            && WorkspacePathPolicy.IsPathUnderWorkspaceWithSymlinkCheck(rootFull, rebased, out _);
    }

    private SanctumResult? DenyIfInvalidCampaignId(string campaignId, string toolName, string breachType) =>
        ClassifyCampaignId(campaignId, out _) is CampaignLoadOutcome.Unresolvable
            ? DenyWithLogOnlyBreach(campaignId, toolName, breachType, "Invalid campaign identifier.")
            : null;

    /// <summary>
    /// What a supplied campaign id can be, before any row is read: no context at all, an id that can
    /// never name one, or a candidate to look up.
    /// </summary>
    /// <remarks>
    /// One rule, read by both the synchronous gate <see cref="DenyIfInvalidCampaignId"/> runs ahead of
    /// every public method and by <see cref="TryLoadCampaignAndConfigAsync"/> itself. Written out
    /// twice, the loader's own copy could never run - every caller had already denied a malformed id
    /// - so the independence it existed to provide was never once exercised. Shared, every malformed
    /// id any caller supplies exercises it, and the loader keeps the same answer it always gave.
    /// </remarks>
    private static CampaignLoadOutcome ClassifyCampaignId(string campaignId, out Guid id)
    {
        id = Guid.Empty;

        if (string.IsNullOrWhiteSpace(campaignId))
        {
            return CampaignLoadOutcome.NotSupplied;
        }

        return Guid.TryParse(campaignId, out id)
            ? CampaignLoadOutcome.Resolved
            : CampaignLoadOutcome.Unresolvable;
    }

    /// <summary>
    /// Denies a well-formed campaign id that did not resolve to a campaign row (deleted mid-turn, or
    /// supplied by a caller that never resolved <c>TurnContext.Campaign</c> in the first place). There
    /// is no config left to consult, so this can never fall through to full permission.
    /// </summary>
    private SanctumResult DenyUnresolvableCampaign(string campaignId, string toolName, string breachType) =>
        DenyWithLogOnlyBreach(
            campaignId,
            toolName,
            breachType,
            "The campaign identifier does not resolve to a known campaign.");

    private SanctumResult DenyWithLogOnlyBreach(string campaignId, string toolName, string breachType, string detail)
    {
        SanctumBreach breach = CreateBreach(
            campaignId,
            toolName,
            breachType,
            detail);

        // Log-only: the campaign id does not resolve to an existing campaign row, so persisting
        // would violate the SanctumBreaches -> Campaigns foreign key. Enforcement still denies.
        LogBreach(breach);

        return new SanctumResult
        {
            Allowed = false,
            DenyReason = breach.Detail,
            Breach = RedactBreachForApi(breach),
            DenialKind = SanctumDenialKind.PolicyUnavailable,
        };
    }

    /// <summary>
    /// Decides one request host against the campaign's configured allow-list.
    /// </summary>
    /// <remarks>
    /// A named request host is decided by name alone. Resolved-address equality is not evidence of
    /// domain identity: shared hosting and CDN address space put unrelated names on one address, and an
    /// attacker who controls DNS for their own name can simply publish an allowed domain's address in
    /// their own zone. Either way the request still carries its own Host header and lands on its own
    /// virtual host, so admitting on address overlap would silently widen the operator's containment
    /// boundary to "any name sharing an address with an allowed one".
    ///
    /// <para>Resolution therefore serves one direction only — an allowed <em>name</em> covering a request
    /// written as an IP literal, which a purely textual match would miss. An allowed literal covers only
    /// literal requests, for the same reason.</para>
    /// </remarks>
    private async Task<bool> IsHostAllowedAsync(
        string host,
        IReadOnlyList<string> allowedDomains,
        CancellationToken ct)
    {
        if (allowedDomains.Count == 0)
        {
            return false;
        }

        if (IsHostAllowed(host, allowedDomains))
        {
            return true;
        }

        // Uri.Host brackets IPv6 literals; IPAddress.TryParse does not accept the brackets.
        if (!IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? requestAddress))
        {
            return false;
        }

        foreach (string domain in allowedDomains)
        {
            if (string.IsNullOrWhiteSpace(domain))
            {
                continue;
            }

            string normalized = domain.Trim().TrimStart('.');

            if (IPAddress.TryParse(normalized, out IPAddress? allowedIp))
            {
                if (requestAddress.Equals(allowedIp))
                {
                    return true;
                }

                continue;
            }

            IPAddress[] allowedAddresses;

            try
            {
                allowedAddresses = await _dnsResolver
                    .GetHostAddressesAsync(normalized, ct)
                    .ConfigureAwait(false);
            }
            catch (SocketException)
            {
                continue;
            }

            foreach (IPAddress allowedAddress in allowedAddresses)
            {
                if (requestAddress.Equals(allowedAddress))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static SanctumBreach RedactBreachForApi(SanctumBreach breach) =>
        breach with
        {
            RequestedPath = SanctumPathRedactor.Redact(breach.RequestedPath),
            ResolvedPath = SanctumPathRedactor.Redact(breach.ResolvedPath),
            WorkspaceRoot = SanctumPathRedactor.Redact(breach.WorkspaceRoot),
        };

    private static bool IsHostAllowed(string host, IReadOnlyList<string> allowedDomains)
    {
        foreach (string domain in allowedDomains)
        {
            if (string.IsNullOrWhiteSpace(domain))
            {
                continue;
            }

            string normalized = domain.Trim().TrimStart('.').ToLowerInvariant();

            string hostLower = host.ToLowerInvariant();

            if (string.Equals(hostLower, normalized, StringComparison.Ordinal))
            {
                return true;
            }

            if (hostLower.EndsWith('.' + normalized, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<SanctumResult> DenyPathAsync(
        string campaignId,
        string toolName,
        string requestedPath,
        string? resolvedPath,
        string workspaceRoot,
        string detail,
        int maxBreachCount,
        CancellationToken ct)
    {
        SanctumBreach breach = CreateBreach(
            campaignId,
            toolName,
            "PathEscape",
            detail,
            requestedPath,
            resolvedPath,
            workspaceRoot);

        bool recorded = await RecordBreachAsync(breach, maxBreachCount, ct).ConfigureAwait(false);

        return Denied(breach, detail, recorded);
    }

    private async Task<SanctumResult> DenyNetworkAsync(
        string campaignId,
        string toolName,
        string url,
        string detail,
        int maxBreachCount,
        CancellationToken ct)
    {
        SanctumBreach breach = CreateBreach(
            campaignId,
            toolName,
            "NetworkEgress",
            detail,
            requestedUrl: url);

        bool recorded = await RecordBreachAsync(breach, maxBreachCount, ct).ConfigureAwait(false);

        return Denied(breach, detail, recorded);
    }

    /// <summary>
    /// The refusal for a policy breach. The breach row is the audit control an audit-only Sanctum relies on, so a breach that could not be
    /// written is not a breach an audit-only Sanctum may wave through: the verdict says so and every mode refuses it.
    /// </summary>
    private static SanctumResult Denied(SanctumBreach breach, string detail, bool recorded) =>
        new()
        {
            Allowed = false,
            DenyReason = recorded
                ? detail
                : $"{detail} The breach could not be recorded, so the operation is refused in every Sanctum mode.",
            Breach = breach,
            DenialKind = recorded ? SanctumDenialKind.Policy : SanctumDenialKind.AuditRecordFailed,
        };

    /// <summary>
    /// Logs the breach and writes its audit row. Returns whether the row was written; a failed write is logged and reported to the caller,
    /// which fails the operation closed, because for an audit-only Sanctum the row is the only control.
    /// </summary>
    private async Task<bool> RecordBreachAsync(SanctumBreach breach, int maxBreachCount, CancellationToken ct)
    {
        LogBreach(breach);

        SanctumBreachRecord record = new(
            Id: string.Empty,
            CampaignId: breach.CampaignId,
            OccurredAt: breach.Timestamp,
            ToolName: breach.ToolName,
            BreachType: breach.BreachType,
            Description: breach.Detail,
            Details: BuildDetails(breach));

        try
        {
            await breachRepository.RecordAsync(record, maxBreachCount, ct).ConfigureAwait(false);

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A persistence failure must not become an unhandled exception inside tool enforcement, so it is logged and reported to the
            // caller as an unrecorded breach instead of surfacing to the model.
            logger.LogError(
                ex,
                "Failed to persist Sanctum breach {BreachType} for campaign {CampaignId}.",
                breach.BreachType,
                breach.CampaignId);

            return false;
        }
    }

    private static SanctumBreachDetails? BuildDetails(SanctumBreach breach)
    {
        if (breach.RequestedPath is null
            && breach.ResolvedPath is null
            && breach.WorkspaceRoot is null
            && breach.RequestedUrl is null)
        {
            return null;
        }

        return new SanctumBreachDetails(
            RequestedPath: breach.RequestedPath,
            ResolvedPath: breach.ResolvedPath,
            WorkspaceRoot: breach.WorkspaceRoot,
            RequestedUrl: breach.RequestedUrl,
            ToolArguments: null,
            LimitValue: null,
            ActualValue: null);
    }

    private void LogBreach(SanctumBreach breach)
    {
        logger.LogWarning(
            "Sanctum breach {BreachType} for campaign {CampaignId} tool {ToolName}: {Detail}",
            breach.BreachType,
            breach.CampaignId,
            breach.ToolName,
            breach.Detail);
    }

    private static SanctumBreach CreateBreach(
        string campaignId,
        string toolName,
        string breachType,
        string detail,
        string? requestedPath = null,
        string? resolvedPath = null,
        string? workspaceRoot = null,
        string? requestedUrl = null) =>
        new()
        {
            BreachId = Guid.NewGuid().ToString(),
            CampaignId = campaignId,
            ToolName = toolName,
            BreachType = breachType,
            Detail = detail,
            RequestedPath = requestedPath,
            ResolvedPath = resolvedPath,
            WorkspaceRoot = workspaceRoot,
            RequestedUrl = requestedUrl,
            Timestamp = DateTimeOffset.UtcNow,
        };

    private static SanctumResult AllowedResult() => new() { Allowed = true };
}
