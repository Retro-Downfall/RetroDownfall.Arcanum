using System.Diagnostics.CodeAnalysis;
using System.Text;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Core.Storage.Entities;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Infrastructure.Data;

namespace RetroDownfall.Arcanum.Infrastructure.Hosting;

/// <summary>
/// Periodically enqueues sessions that need campaign-log processing and runs headless inference to
/// update <c>Session.Summary</c> and <c>Session.LastSummarizedMessageAt</c> when each id is consumed.
/// </summary>
[ExcludeFromCodeCoverage] // Reason: BackgroundService campaign logging
internal sealed class Loremaster(
    IServiceScopeFactory scopeFactory,
    CampaignLoggerQueue queue,
    IOptionsMonitor<ArcanumSettings> options,
    IGrimoireConnectionAdmissionGate admission,
    ILogger<Loremaster> hostLogger)
    : BackgroundService
{
    private int _sweepRunning;

    // Sweep ownership serializes these content-free discovery cursors. A rejected admission
    // never advances one; exhausting a lane wraps it for the following sweep.
    private Guid? _rollupAfterSessionId;

    private Guid? _legacyAfterSessionId;

    private bool _rollupsFirst;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();

        Task sweepTask = Task.Run(
            () => RunSweepLoopAsync(stoppingToken),
            CancellationToken.None);

        Task consumeTask = ConsumeQueueAsync(stoppingToken);

        await Task.WhenAll(sweepTask, consumeTask).ConfigureAwait(false);
    }

    private async Task RunSweepLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            int sweepMinutes = ArcanumSettingClamps.CampaignLogSweepIntervalMinutes(
                options.CurrentValue.ResolveIntelligence().CampaignLogSweepIntervalMinutes);

            using PeriodicTimer timer = new(TimeSpan.FromMinutes(sweepMinutes));

            try
            {
                int threshold = ArcanumSettingClamps.CampaignLogThreshold(
                    options.CurrentValue.ResolveIntelligence().CampaignLogThreshold);

                await RunSweepAsync(threshold, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                hostLogger.LogError(ex, "Campaign Logger initial sweep failed; will retry on next interval.");
            }

            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    int threshold = ArcanumSettingClamps.CampaignLogThreshold(
                        options.CurrentValue.ResolveIntelligence().CampaignLogThreshold);

                    await RunSweepAsync(threshold, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    hostLogger.LogError(ex, "Campaign Logger sweep iteration failed; will retry on next interval.");
                }

                sweepMinutes = ArcanumSettingClamps.CampaignLogSweepIntervalMinutes(
                    options.CurrentValue.ResolveIntelligence().CampaignLogSweepIntervalMinutes);

                timer.Period = TimeSpan.FromMinutes(sweepMinutes);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task RunSweepAsync(int threshold, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _sweepRunning, 1, 0) != 0)
        {
            hostLogger.LogDebug("Campaign Logger sweep skipped: previous sweep still running.");

            return;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!admission.TryAcquireWorkLease(
                    GrimoireWorkKind.LoremasterSummarization,
                    out IGrimoireWorkLease? admitted))
            {
                return;
            }

            await using IGrimoireWorkLease lease = admitted!;

            int idleMinutes = ArcanumSettingClamps.CampaignLogIdleTimeoutMinutes(
                options.CurrentValue.ResolveIntelligence().CampaignLogIdleTimeoutMinutes);

            DateTime idleCutoff = DateTime.UtcNow.AddMinutes(-idleMinutes);

            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();

            IGrimoireRepository repository = scope.ServiceProvider.GetRequiredService<IGrimoireRepository>();

            List<Guid> ids = await repository
                .GetSessionsNeedingSummarizationAsync(threshold, idleCutoff, cancellationToken)
                .ConfigureAwait(false);

            bool rollupsFirst = _rollupsFirst;

            _rollupsFirst = !rollupsFirst;

            if (!rollupsFirst)
            {
                QueueLegacySessions(ids, cancellationToken);
            }

            if (options.CurrentValue.ResolveIntelligence().EnableCampaignRollups)
            {
                ICampaignRollupStore rollups = scope.ServiceProvider.GetRequiredService<ICampaignRollupStore>();

                await QueueContributionsAsync(rollups, new DateTimeOffset(idleCutoff, TimeSpan.Zero), cancellationToken).ConfigureAwait(false);
            }

            if (rollupsFirst)
            {
                QueueLegacySessions(ids, cancellationToken);
            }

            hostLogger.LogInformation(
                "Campaign Logger sweep executed. Found {Count} legacy sessions to consolidate.",
                ids.Count);
        }
        finally
        {
            Interlocked.Exchange(ref _sweepRunning, 0);
        }
    }

    private void QueueLegacySessions(List<Guid> ids, CancellationToken cancellationToken)
    {
        foreach (Guid id in ids.Distinct().Order())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_legacyAfterSessionId is { } after && id.CompareTo(after) <= 0)
            {
                continue;
            }

            if (!queue.TryQueue(id))
            {
                return;
            }

            _legacyAfterSessionId = id;
        }

        _legacyAfterSessionId = null;
    }

    private async Task QueueContributionsAsync(ICampaignRollupStore rollups, DateTimeOffset idleCutoff,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            IReadOnlyList<Guid> contributionIds = await rollups.FindPendingContributionsAsync(
                idleCutoff, 128, cancellationToken, _rollupAfterSessionId).ConfigureAwait(false);

            if (contributionIds.Count == 0)
            {
                _rollupAfterSessionId = null;

                return;
            }

            foreach (Guid id in contributionIds)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!queue.TryQueue(id))
                {
                    return;
                }

                _rollupAfterSessionId = id;
            }
        }
    }

    private async Task ConsumeQueueAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (
                Guid sessionId in queue.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                long observedGeneration = admission.CurrentGeneration;

                if (!admission.TryAcquireWorkLease(
                        GrimoireWorkKind.LoremasterSummarization,
                        out IGrimoireWorkLease? admitted))
                {
                    await WaitForReopenAndResignalAsync(
                        sessionId,
                        observedGeneration,
                        stoppingToken).ConfigureAwait(false);

                    continue;
                }

                LoremasterSessionDisposition disposition;

                try
                {
                    await using (IGrimoireWorkLease lease = admitted!)
                    {
                        disposition = await ProcessSessionAsync(
                            sessionId,
                            lease,
                            stoppingToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    hostLogger.LogError(
                        ex,
                        "Campaign Logger: Failed processing session {SessionId}",
                        sessionId);

                    disposition = LoremasterSessionDisposition.Concluded;
                }

                if (disposition == LoremasterSessionDisposition.DeferredForMaintenance)
                {
                    await WaitForReopenAndResignalAsync(
                        sessionId,
                        observedGeneration,
                        stoppingToken).ConfigureAwait(false);

                    continue;
                }

                _ = queue.Conclude(sessionId);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task<LoremasterSessionDisposition> ProcessSessionAsync(
        Guid sessionId,
        IGrimoireWorkLease lease,
        CancellationToken stoppingToken)
    {
        await using AsyncServiceScope iterationScope = scopeFactory.CreateAsyncScope();

        IGrimoireRepository grimoire =
            iterationScope.ServiceProvider.GetRequiredService<IGrimoireRepository>();

        bool cleanSummaryLane = options.CurrentValue.ResolveIntelligence().EnableCampaignRollups;

        if (cleanSummaryLane)
        {
            ISessionCampaignBindingReader bindings = iterationScope.ServiceProvider.GetRequiredService<ISessionCampaignBindingReader>();

            Result<SessionCampaignBindingRecord?> binding = await bindings.FindAsync(sessionId, stoppingToken).ConfigureAwait(false);

            if (binding.IsFailure)
            {
                hostLogger.LogWarning("Campaign Logger: Session binding could not be read ({Code}).", binding.Error.Code);

                return LoremasterSessionDisposition.Concluded;
            }

            if (binding.Value?.Binding.CampaignId is { } campaignId)
            {
                if (!lease.TryBeginExternalEffectGroup(out IGrimoireExternalEffectGroup? maintenanceGroup))
                {
                    return LoremasterSessionDisposition.DeferredForMaintenance;
                }

                await using (IGrimoireExternalEffectGroup held = maintenanceGroup!)
                {
                    using IDisposable providerWait = ProviderWorkWaitAmbient.Push(lease.ProviderAdmissionRevocation);

                    try
                    {
                        ICampaignRollupMaintenance maintenance = iterationScope.ServiceProvider.GetRequiredService<ICampaignRollupMaintenance>();

                        Result<CampaignRollupMaintenanceResult> contribution = await maintenance.ProcessSessionAsync(
                            sessionId, null, null, stoppingToken).ConfigureAwait(false);

                        if (contribution.IsFailure)
                        {
                            hostLogger.LogWarning("Campaign Logger: Contribution maintenance failed for Campaign {CampaignId}, Session {SessionId} ({Code}).",
                                campaignId, sessionId, contribution.Error.Code);

                            return LoremasterSessionDisposition.Concluded;
                        }

                        Result<CampaignRollupMaintenanceResult> folded = await maintenance.ProcessCampaignAsync(
                            campaignId, null, stoppingToken).ConfigureAwait(false);

                        if (folded.IsFailure)
                        {
                            hostLogger.LogWarning("Campaign Logger: Campaign continuity failed for Campaign {CampaignId} ({Code}).", campaignId, folded.Error.Code);

                            return LoremasterSessionDisposition.Concluded;
                        }

                        if (contribution.Value.Deferred || folded.Value.Deferred)
                        {
                            hostLogger.LogDebug("Campaign Logger: Summary maintenance remains pending for Campaign {CampaignId}, Session {SessionId}.", campaignId, sessionId);

                            // A deferred source must never fall through into ordinary Summary/Entry reads.
                            return LoremasterSessionDisposition.Concluded;
                        }
                    }
                    catch (ProviderWorkDeferredException)
                    {
                        return LoremasterSessionDisposition.DeferredForMaintenance;
                    }
                }
            }
        }

        IArcanumIntelligenceProvider intelligence =
            iterationScope.ServiceProvider.GetRequiredService<IArcanumIntelligenceProvider>();

        IAttachmentMemoryProvenanceStore attachmentProvenance =
            iterationScope.ServiceProvider.GetRequiredService<IAttachmentMemoryProvenanceStore>();

        int batchSize = ArcanumSettingClamps.MaxMessagesPerConversationLoad(
            ArcanumRuntimeDefaults.Grimoire.MaxMessagesPerConversationLoad);

        ISessionSummaryMaintenanceStore? cleanSummaries = null;

        SessionSummaryMaintenanceInput? cleanInput = null;

        Session? session;

        List<Entry> batch;

        if (cleanSummaryLane)
        {
            cleanSummaries = iterationScope.ServiceProvider.GetRequiredService<ISessionSummaryMaintenanceStore>();

            Result<SessionSummaryMaintenanceInput?> prepared = await cleanSummaries.PrepareAsync(
                sessionId, batchSize, stoppingToken).ConfigureAwait(false);

            if (prepared.IsFailure || prepared.Value is not { } input)
            {
                hostLogger.LogDebug("Campaign Logger: Clean Session compression remains pending or has no input for Session {SessionId}.", sessionId);

                return LoremasterSessionDisposition.Concluded;
            }

            cleanInput = input;

            session = new Session
            {
                Id = sessionId,
                Summary = input.PreviousSummary,
                LastSummarizedMessageAt = input.PreviousWatermark?.UtcDateTime,
            };

            batch = input.Entries.Select(entry => new Entry
            {
                Id = entry.EntryId,
                SessionId = sessionId,
                Sequence = entry.Sequence,
                Role = (MessageRole)entry.Role,
                Content = entry.Content,
                CreatedAt = entry.CreatedAt,
            }).ToList();
        }
        else
        {
            session = await grimoire.GetSessionHeaderAsync(sessionId, stoppingToken).ConfigureAwait(false);

            DateTime watermark = session?.LastSummarizedMessageAt ?? DateTime.MinValue;

            batch = session is null ? [] : await grimoire.GetUnsummarizedEntriesAsync(
                sessionId, watermark, batchSize, stoppingToken).ConfigureAwait(false);
        }

        if (session is null)
        {
            hostLogger.LogWarning(
                "Campaign Logger: Session {SessionId} no longer exists; skipping.",
                sessionId);

            return LoremasterSessionDisposition.Concluded;
        }

        if (batch.Count == 0)
        {
            hostLogger.LogInformation(
                "Campaign Logger: No entries to summarize for session {SessionId}; skipping.",
                sessionId);

            return LoremasterSessionDisposition.Concluded;
        }

        DateTime batchEndUtc = batch[^1].CreatedAt.UtcDateTime;

        StringBuilder userPayload = new();

        DateTimeOffset provenanceWatermark = session.LastSummarizedMessageAt is { } summarizedAt
            ? new DateTimeOffset(
                DateTime.SpecifyKind(summarizedAt, DateTimeKind.Utc),
                TimeSpan.Zero)
            : DateTimeOffset.MinValue;

        IReadOnlyList<AttachmentMemoryProvenance> consultations =
            await attachmentProvenance
                .ListConsultationsAsync(
                    sessionId,
                    provenanceWatermark,
                    new DateTimeOffset(batchEndUtc, TimeSpan.Zero),
                    stoppingToken)
                .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(session.Summary))
        {
            _ = userPayload.AppendLine("## Previous Summary");

            _ = userPayload.AppendLine(session.Summary.Trim());

            _ = userPayload.AppendLine();
        }

        string consultedReferences =
            CampaignSummaryAttachmentPolicy.BuildConsultedReferences(consultations);

        if (consultedReferences.Length > 0)
        {
            _ = userPayload.AppendLine(consultedReferences);

            _ = userPayload.AppendLine();
        }

        foreach (Entry m in batch)
        {
            stoppingToken.ThrowIfCancellationRequested();

            _ = userPayload.Append('[');

            _ = userPayload.Append(m.Role.ToString());

            _ = userPayload.Append("]: ");

            _ = userPayload.AppendLine(m.Content);
        }

        const string systemPersona =
            "You are an AI tasked with maintaining a rolling campaign summary of a technical workspace conversation. Combine the previous summary (if any) with the new messages into a single, cohesive, highly condensed summary. Preserve decisions and consulted attachment references by logical key and version, but never reproduce attachment excerpts or turn the summary into a document archive. Discard conversational filler.";

        List<CoreChatMessage> statelessMessages =
        [
            new CoreChatMessage("system", systemPersona),
            new CoreChatMessage("user", userPayload.ToString().TrimEnd()),
        ];

        ArcanumSettings arc = options.CurrentValue;

        string? model = null;

        if (!string.IsNullOrWhiteSpace(arc.FastModel))
        {
            model = arc.FastModel.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(arc.DefaultModel))
        {
            model = arc.DefaultModel.Trim();
        }

        // The transcript being summarized can carry hostile text (a fetched page, a tool result), and this
        // call runs unattended, so the model has nothing it could be talked into calling: with web
        // browsing on, a hub-native read_url would carry the transcript out of the installation.
        // DisableMcpTools stops only the MCP block of the tool set; DisableAllTools advertises none.
        PingRequest ping = new(
            Prompt: string.Empty,
            Model: model,
            WorkingDirectory: string.Empty,
            UnattendedMode: true,
            DisableMcpTools: true,
            StatelessMessages: statelessMessages,
            SkipSpellRouting: true,
            DisableAllTools: true);

        if (!lease.TryBeginExternalEffectGroup(out IGrimoireExternalEffectGroup? admittedGroup))
        {
            return LoremasterSessionDisposition.DeferredForMaintenance;
        }

        await using IGrimoireExternalEffectGroup group = admittedGroup!;

        using IDisposable summaryProviderWait = ProviderWorkWaitAmbient.Push(lease.ProviderAdmissionRevocation);

        try
        {
            Result<PromptTurnResult> result = await intelligence
                .ExecutePromptAsync(ping, ArcanumInvocationContext.None, stoppingToken)
                .ConfigureAwait(false);

            if (result.IsFailure)
            {
                hostLogger.LogWarning(
                    "Campaign Logger: Summarization failed for session {SessionId}: {Code} {Message}",
                    sessionId,
                    result.Error.Code,
                    result.Error.Message);

                return LoremasterSessionDisposition.Concluded;
            }

            string summaryText = result.Value.Text.Trim();

            if (summaryText.Length == 0
                || (result.Value.FinishReason is { } reason && !string.Equals(reason, "stop", StringComparison.OrdinalIgnoreCase)))
            {
                hostLogger.LogWarning(
                    "Campaign Logger kept the previous summary for session {SessionId} because the provider returned no complete summary ({FinishReason}).",
                    sessionId,
                    result.Value.FinishReason);

                return LoremasterSessionDisposition.Concluded;
            }

            // The provider call is billed once it returns, so the write that keeps its result runs on a
            // token the host cannot cancel: a shutdown arriving here would otherwise discard the summary
            // and leave the watermark behind, and the next sweep would pay for the same batch again.
            if (cleanSummaries is not null)
            {
                Result saved = await cleanSummaries.PublishAsync(cleanInput!, summaryText, CancellationToken.None).ConfigureAwait(false);

                if (saved.IsFailure)
                {
                    hostLogger.LogWarning("Campaign Logger: Clean Session compression could not be published ({Code}).", saved.Error.Code);

                    return LoremasterSessionDisposition.Concluded;
                }
            }
            else
            {
                await grimoire.UpdateSessionCampaignRollupAsync(
                    sessionId, summaryText, batchEndUtc, CancellationToken.None).ConfigureAwait(false);
            }

            hostLogger.LogInformation(
                "Campaign Logger: Updated campaign summary for session {SessionId} through {BatchEndUtc:o}.",
                sessionId,
                batchEndUtc);
        }
        catch (ProviderWorkDeferredException)
        {
            return LoremasterSessionDisposition.DeferredForMaintenance;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception inferEx)
        {
            hostLogger.LogWarning(
                inferEx,
                "Campaign Logger: Summarization threw for session {SessionId}.",
                sessionId);
        }

        return LoremasterSessionDisposition.Concluded;
    }

    private async Task WaitForReopenAndResignalAsync(
        Guid sessionId,
        long observedGeneration,
        CancellationToken cancellationToken)
    {
        long waitAfterGeneration = observedGeneration > 0
            ? observedGeneration - 1
            : 0;

        _ = await admission.WaitForNextOpenGenerationAsync(
            waitAfterGeneration,
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        if (!queue.TryResignalHeld(sessionId))
        {
            throw new InvalidOperationException(
                $"Campaign Logger could not re-signal held session {sessionId} after maintenance reopened.");
        }
    }

    private enum LoremasterSessionDisposition : byte
    {
        Concluded = 1,
        DeferredForMaintenance = 2,
    }
}
